using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using Sparkie.Core.Logging;
using Sparkie.Core.Protocol;

namespace Sparkie.Core.Lan;

public sealed class GoveeLanOptions
{
    public int ScanPort { get; init; } = GoveeLan.ScanPort;

    public int ListenPort { get; init; } = GoveeLan.ListenPort;

    public int CommandPort { get; init; } = GoveeLan.CommandPort;

    /// <summary>Send discovery to the multicast group on every network adapter.</summary>
    public bool UseMulticast { get; init; } = true;

    /// <summary>Also send discovery to each adapter's broadcast address (some newer models only answer this).</summary>
    public bool UseBroadcast { get; init; } = true;
}

/// <summary>
/// Shared UDP plumbing for Govee's LAN API: discovery, fire-and-forget commands and request/reply queries.
/// One instance serves every Wi-Fi light.
/// </summary>
public sealed class GoveeLanClient : IDisposable
{
    private const string Source = "LAN";

    private readonly GoveeLanOptions _options;
    private readonly ILog _log;
    private readonly ConcurrentDictionary<string, LanDeviceInfo> _devices = new();
    private readonly ConcurrentDictionary<long, Waiter> _waiters = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly object _startGate = new();
    private Socket? _command;
    private Socket? _listen;
    private long _nextWaiterId;
    private bool _started;

    public GoveeLanClient(ILog log, GoveeLanOptions? options = null)
    {
        _log = log;
        _options = options ?? new GoveeLanOptions();
    }

    public event Action<LanDeviceInfo>? DeviceDiscovered;

    /// <summary>Every parsed message that isn't a scan reply: source address, command, data.</summary>
    public event Action<IPAddress, string, JsonElement>? MessageReceived;

    public IReadOnlyCollection<LanDeviceInfo> KnownDevices => _devices.Values.ToArray();

    /// <summary>False if UDP port 4002 couldn't be opened (another app holds it); discovery then relies on direct replies.</summary>
    public bool ListeningForBroadcasts => _listen is not null;

    public void Start()
    {
        lock (_startGate)
        {
            if (_started)
            {
                return;
            }

            _started = true;
            _command = CreateUdpSocket();
            _command.EnableBroadcast = true;
            _command.Bind(new IPEndPoint(IPAddress.Any, 0));
            _ = ReceiveLoopAsync(_command, _cts.Token);

            try
            {
                var listen = CreateUdpSocket();
                listen.ExclusiveAddressUse = false;
                listen.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                listen.Bind(new IPEndPoint(IPAddress.Any, _options.ListenPort));
                var joined = 0;
                foreach (var (address, _) in LocalInterfaces())
                {
                    try
                    {
                        listen.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(GoveeLan.MulticastGroup, address));
                        joined++;
                    }
                    catch (SocketException)
                    {
                        // Adapter without multicast support (VPNs, some virtual adapters).
                    }
                }

                if (joined == 0)
                {
                    try
                    {
                        listen.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(GoveeLan.MulticastGroup));
                    }
                    catch (SocketException)
                    {
                    }
                }

                _listen = listen;
                _ = ReceiveLoopAsync(listen, _cts.Token);
            }
            catch (SocketException ex)
            {
                _log.Warn(Source, $"Could not listen on UDP {_options.ListenPort}; is Govee Desktop or another Govee tool running? " +
                    "Discovery may miss lights, but lights added by IP still work.", ex);
            }
        }
    }

    /// <summary>Sends a discovery request everywhere it might be heard. Replies arrive via <see cref="DeviceDiscovered"/>.</summary>
    public void Scan(IEnumerable<IPAddress>? directTargets = null)
    {
        Start();
        var scan = GoveeLan.Scan();
        foreach (var (address, broadcast) in LocalInterfaces())
        {
            try
            {
                using var socket = CreateUdpSocket();
                socket.Bind(new IPEndPoint(address, 0));
                if (_options.UseMulticast)
                {
                    socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, address.GetAddressBytes());
                    socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 2);
                    socket.SendTo(scan, new IPEndPoint(GoveeLan.MulticastGroup, _options.ScanPort));
                }

                if (_options.UseBroadcast && broadcast is not null)
                {
                    socket.EnableBroadcast = true;
                    socket.SendTo(scan, new IPEndPoint(broadcast, _options.ScanPort));
                }
            }
            catch (SocketException ex)
            {
                _log.Debug(Source, $"Scan via {address} failed: {ex.Message}");
            }
        }

        foreach (var target in directTargets ?? [])
        {
            TrySend(target, _options.ScanPort, scan);
        }
    }

    /// <summary>Fire-and-forget command to a light's control port.</summary>
    public bool Send(IPAddress address, byte[] payload) => TrySend(address, _options.CommandPort, payload);

    public async Task<LanDeviceStatus?> QueryStatusAsync(IPAddress address, TimeSpan timeout, CancellationToken ct = default)
    {
        var data = await RequestAsync(address, GoveeLan.DevStatus(), "devStatus", timeout, ct).ConfigureAwait(false);
        return data is JsonElement d ? GoveeLan.ParseDevStatus(d) : null;
    }

    /// <summary>Whether razer streaming is armed; null if the light doesn't answer the status query.</summary>
    public async Task<bool?> QueryRazerArmedAsync(IPAddress address, TimeSpan timeout, CancellationToken ct = default)
    {
        var data = await RequestAsync(address, GoveeLan.RazerStatus(), "status", timeout, ct).ConfigureAwait(false);
        if (data is not JsonElement d || d.ValueKind != JsonValueKind.Object || !d.TryGetProperty("pt", out var pt) || pt.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        try
        {
            return GoveeRazer.TryParseStatus(Convert.FromBase64String(pt.GetString()!), out var armed) ? armed : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _command?.Dispose();
        _listen?.Dispose();
        _cts.Dispose();
    }

    /// <summary>IPv4 addresses of every active adapter with their broadcast address.</summary>
    public static IEnumerable<(IPAddress Address, IPAddress? Broadcast)> LocalInterfaces()
    {
        NetworkInterface[] nics;
        try
        {
            nics = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch (NetworkInformationException)
        {
            yield break;
        }

        foreach (var nic in nics)
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            {
                continue;
            }

            IPInterfaceProperties props;
            try
            {
                props = nic.GetIPProperties();
            }
            catch (NetworkInformationException)
            {
                continue;
            }

            foreach (var unicast in props.UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                {
                    continue;
                }

                IPAddress? broadcast = null;
                try
                {
                    var mask = unicast.IPv4Mask;
                    if (mask is not null && !mask.Equals(IPAddress.Any))
                    {
                        var ip = unicast.Address.GetAddressBytes();
                        var m = mask.GetAddressBytes();
                        var b = new byte[4];
                        for (var i = 0; i < 4; i++)
                        {
                            b[i] = (byte)(ip[i] | ~m[i]);
                        }

                        broadcast = new IPAddress(b);
                    }
                }
                catch (PlatformNotSupportedException)
                {
                }

                yield return (unicast.Address, broadcast);
            }
        }
    }

    private async Task<JsonElement?> RequestAsync(IPAddress address, byte[] payload, string replyCommand, TimeSpan timeout, CancellationToken ct)
    {
        Start();
        var id = Interlocked.Increment(ref _nextWaiterId);
        var waiter = new Waiter(address, replyCommand);
        _waiters[id] = waiter;
        try
        {
            if (!Send(address, payload))
            {
                return null;
            }

            return await waiter.Completion.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }
        finally
        {
            _waiters.TryRemove(id, out _);
        }
    }

    private bool TrySend(IPAddress address, int port, byte[] payload)
    {
        Start();
        try
        {
            _command!.SendTo(payload, new IPEndPoint(address, port));
            return true;
        }
        catch (SocketException ex)
        {
            _log.Debug(Source, $"Send to {address}:{port} failed: {ex.SocketErrorCode}");
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    private static Socket CreateUdpSocket()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        if (OperatingSystem.IsWindows())
        {
            try
            {
                // SIO_UDP_CONNRESET off: otherwise an ICMP "port unreachable" from a sleeping light
                // makes the next ReceiveFrom on this socket throw ConnectionReset.
                const int SioUdpConnReset = -1744830452;
                socket.IOControl(SioUdpConnReset, [0, 0, 0, 0], null);
            }
            catch (SocketException)
            {
            }
            catch (PlatformNotSupportedException)
            {
            }
        }

        return socket;
    }

    private async Task ReceiveLoopAsync(Socket socket, CancellationToken ct)
    {
        var buffer = new byte[4096];
        while (!ct.IsCancellationRequested)
        {
            SocketReceiveFromResult result;
            try
            {
                result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.MessageSize)
            {
                continue;
            }
            catch (SocketException ex)
            {
                _log.Debug(Source, $"Receive failed: {ex.SocketErrorCode}");
                await Task.Delay(200, CancellationToken.None).ConfigureAwait(false);
                continue;
            }

            var from = ((IPEndPoint)result.RemoteEndPoint).Address;
            if (!GoveeLan.TryParse(buffer.AsSpan(0, result.ReceivedBytes), out var command, out var data))
            {
                continue;
            }

            try
            {
                Dispatch(from, command, data);
            }
            catch (Exception ex)
            {
                _log.Warn(Source, "Error handling a LAN message", ex);
            }
        }
    }

    private void Dispatch(IPAddress from, string command, JsonElement data)
    {
        if (command == "scan")
        {
            // Our own multicast scan request can loop back; it has no sku.
            var info = GoveeLan.ParseScanReply(data, from);
            if (info is null || string.IsNullOrEmpty(info.Sku))
            {
                return;
            }

            var key = string.IsNullOrEmpty(info.DeviceId) ? info.Address.ToString() : info.DeviceId;
            var isNew = !_devices.TryGetValue(key, out var previous) || !previous.Address.Equals(info.Address);
            _devices[key] = info;
            if (isNew)
            {
                _log.Info(Source, $"Found {info.Sku} at {info.Address}");
            }

            DeviceDiscovered?.Invoke(info);
            return;
        }

        foreach (var waiter in _waiters.Values)
        {
            if (waiter.Command == command && waiter.Address.Equals(from))
            {
                waiter.Completion.TrySetResult(data);
            }
        }

        MessageReceived?.Invoke(from, command, data);
    }

    private sealed class Waiter(IPAddress address, string command)
    {
        public IPAddress Address { get; } = address;

        public string Command { get; } = command;

        public TaskCompletionSource<JsonElement?> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
