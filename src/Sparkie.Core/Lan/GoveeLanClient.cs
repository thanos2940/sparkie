using System.Collections.Concurrent;
using System.Diagnostics;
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

    /// <summary>How often to try again for the reply port while another app holds it.</summary>
    public TimeSpan ListenRetryInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Maximum backoff interval between reply-port retry attempts while another app holds it.</summary>
    public TimeSpan MaxListenRetryInterval { get; init; } = TimeSpan.FromSeconds(60);

    public int CommandPort { get; init; } = GoveeLan.CommandPort;

    /// <summary>Send discovery to the multicast group on every network adapter.</summary>
    public bool UseMulticast { get; init; } = true;

    /// <summary>
    /// Also send discovery as a broadcast on every adapter: to the adapter's subnet and to 255.255.255.255.
    /// Some newer models only answer broadcasts, and multicast often doesn't cross mesh Wi-Fi or access points.
    /// </summary>
    public bool UseBroadcast { get; init; } = true;

    /// <summary>
    /// Minimum gap between datagrams to one light. Firmware drops a datagram that arrives right behind
    /// another; 15 ms is the spacing DMXCore's Govee plugin settled on, and still allows about 60 frames a second.
    /// </summary>
    public TimeSpan CommandSpacing { get; init; } = TimeSpan.FromMilliseconds(15);
}

/// <summary>
/// Shared UDP plumbing for Govee's LAN API: discovery, fire-and-forget commands and request/reply queries.
/// One instance serves every Wi-Fi light.
/// </summary>
public sealed class GoveeLanClient : IDisposable
{
    private const string Source = "LAN";
    private static readonly IPEndPoint AnyEndPoint = new(IPAddress.Any, 0);

    private readonly GoveeLanOptions _options;
    private readonly ILog _log;
    private readonly ConcurrentDictionary<string, LanDeviceInfo> _devices = new();
    private readonly ConcurrentDictionary<long, Waiter> _waiters = new();
    private readonly ConcurrentDictionary<long, ScanWaiter> _scanWaiters = new();
    private readonly ConcurrentDictionary<IPAddress, DatagramPacer> _pacers = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Lock _startGate = new();
    private readonly Lock _scanGate = new();
    private readonly Lock _scanSendGate = new();
    private Socket? _command;
    private volatile Socket? _listen;
    private Timer? _listenRetry;
    private TimeSpan _nextRetryDelay;
    private long _nextWaiterId;
    private long _lastCoalescedScan;
    private long _networkChangeGeneration;
    private int _scanCount;
    private int _loggedNoInterfaces;
    private bool _started;
    private bool _networkSubscribed;
    private volatile ListenBindMode _listenBindMode;
    private volatile bool _portContested;
    private volatile string? _listenWarning;
    private volatile bool _disposed;
    private volatile IPAddress[] _extraScanTargets = [];

    public GoveeLanClient(ILog log, GoveeLanOptions? options = null)
    {
        _log = log;
        _options = options ?? new GoveeLanOptions();
    }

    public event Action<LanDeviceInfo>? DeviceDiscovered;

    /// <summary>Raised when <see cref="IsListenPortContested"/> or <see cref="ListenWarning"/> changes.</summary>
    public event Action? ListenStateChanged;

    /// <summary>Raised when the OS reports a network address change (e.g. Wi-Fi roam or sleep/resume).</summary>
    internal event Action? NetworkChanged;

    /// <summary>Monotonically incremented each time a network address change is observed.</summary>
    public long NetworkChangeGeneration => Volatile.Read(ref _networkChangeGeneration);

    public IReadOnlyCollection<LanDeviceInfo> KnownDevices => _devices.Values.ToArray();

    /// <summary>False if UDP port 4002 couldn't be opened exclusively (another app holds it); discovery may miss replies.</summary>
    internal bool ListeningForBroadcasts => _listen is not null && _listenBindMode == ListenBindMode.Exclusive && !_portContested;

    /// <summary>True when UDP port 4002 was already held by another process (e.g. Govee Desktop, SignalRGB, OpenRGB).</summary>
    public bool IsListenPortContested => _portContested;

    /// <summary>Human-readable diagnostic when the discovery listen port could not be opened cleanly; null when healthy.</summary>
    public string? ListenWarning => _listenWarning;

    /// <summary>
    /// Addresses every scan also goes to directly: lights on another subnet or VLAN, or behind access points
    /// that don't pass multicast. Set from the app's settings.
    /// </summary>
    public IReadOnlyList<IPAddress> ExtraScanTargets
    {
        get => _extraScanTargets;
        set => _extraScanTargets = [.. value ?? []];
    }

    internal int ScanCount => Volatile.Read(ref _scanCount);

    internal bool IsListenRetryActive => Volatile.Read(ref _listenRetry) is not null;

    internal bool IsSharedListenFallback => _listenBindMode == ListenBindMode.SharedFallback;

    internal bool IsNetworkChangeSubscribed
    {
        get
        {
            lock (_startGate)
            {
                return _networkSubscribed;
            }
        }
    }

    /// <summary>Optional test seam for observing or customizing created UDP sockets.</summary>
    internal Func<Socket>? SocketFactory { get; set; }

    /// <summary>Optional test seam for observing or customizing multicast membership socket option updates.</summary>
    internal Action<Socket, SocketOptionName, MulticastOption>? MulticastOptionSetter { get; set; }

    /// <summary>Optional test seam for supplying local IPv4 interfaces during discovery scans and multicast joins.</summary>
    internal Func<IEnumerable<(IPAddress Address, IPAddress? Broadcast)>>? InterfaceProvider { get; set; }

    /// <summary>Optional test seam for counting active UDP listeners bound to a local port.</summary>
    internal Func<int, int>? UdpListenerCounter { get; set; }

    /// <summary>Optional test seam invoked with the scheduled delay whenever a listen retry is armed.</summary>
    internal Action<TimeSpan>? ListenRetryScheduled { get; set; }

    public void Start()
    {
        var stateChanged = false;
        Socket? listenToJoin = null;
        lock (_startGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started)
            {
                return;
            }

            Socket? command = null;
            try
            {
                command = CreateUdpSocket();
                command.EnableBroadcast = true;
                command.Bind(new IPEndPoint(IPAddress.Any, 0));
                _command = command;
                command = null;
                _started = true;
                if (!_networkSubscribed)
                {
                    NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
                    _networkSubscribed = true;
                }

                _ = ReceiveLoopAsync(_command, _cts.Token);
            }
            finally
            {
                command?.Dispose();
            }

            var prevContested = _portContested;
            var prevWarning = _listenWarning;
            var (mode, listen) = TryBindListenLocked(logContention: true);
            listenToJoin = listen;
            if (mode != ListenBindMode.Exclusive)
            {
                // Another app holds the reply port (either exclusively or via ReuseAddress). Keep trying:
                // once it closes, Sparkie upgrades to exclusive ownership without a restart.
                ResetBackoffLocked();
                ScheduleListenRetryLocked();
            }
            else
            {
                _listenWarning = null;
                _portContested = false;
            }

            stateChanged = prevContested != _portContested || !string.Equals(prevWarning, _listenWarning, StringComparison.Ordinal);
        }

        if (listenToJoin is not null)
        {
            JoinMulticastGroupsSafe(listenToJoin);
        }

        if (stateChanged)
        {
            ListenStateChanged?.Invoke();
        }
    }

    /// <summary>
    /// Tries again for exclusive ownership of the reply port (called by the retry timer or on demand from the UI).
    /// Returns true when the listen port is held exclusively without contention.
    /// </summary>
    public bool RetryListen() => RetryListenCore(resetBackoff: true);

    private bool RetryListenCore(bool resetBackoff)
    {
        var stateChanged = false;
        var healthy = false;
        Socket? listenToJoin = null;
        lock (_startGate)
        {
            if (_disposed || !_started)
            {
                return false;
            }

            if (_listenBindMode == ListenBindMode.Exclusive)
            {
                return true;
            }

            var prevContested = _portContested;
            var prevWarning = _listenWarning;
            var previousMode = _listenBindMode;

            if (resetBackoff)
            {
                ResetBackoffLocked();
            }

            // When SharedFallback is active, inspect active UDP listeners before tearing down the socket.
            // If another listener still holds the port, keep _listen open and skip disposal + multicast re-join.
            if (previousMode == ListenBindMode.SharedFallback && _listen is not null)
            {
                var listenPort = _options.ListenPort != 0
                    ? _options.ListenPort
                    : (_listen.LocalEndPoint as IPEndPoint)?.Port ?? 0;
                if (TryCountUdpListeners(listenPort, out var listenerCount) && listenerCount > 1)
                {
                    ScheduleListenRetryLocked();
                    goto AfterLock;
                }
            }

            if (_listen is not null)
            {
                // Release the shared fallback socket before probing for an exclusive bind.
                Socket? previousListen;
                lock (_scanSendGate)
                {
                    previousListen = _listen;
                    _listen = null;
                    _listenBindMode = ListenBindMode.Unavailable;
                }

                previousListen?.Dispose();
            }

            var (mode, listen) = TryBindListenLocked(logContention: false);
            listenToJoin = listen;
            if (mode == ListenBindMode.Exclusive)
            {
                StopListenRetryLocked();
                _listenWarning = null;
                _portContested = false;
                _log.Info(Source, $"UDP port {_options.ListenPort} is free again: Sparkie hears Wi-Fi lights' replies now.");
                healthy = true;
            }
            else
            {
                if (mode != previousMode)
                {
                    ResetBackoffLocked();
                    _log.Debug(Source, mode == ListenBindMode.SharedFallback
                        ? $"UDP port {_options.ListenPort} is still shared with another app; listening on shared fallback."
                        : $"UDP port {_options.ListenPort} is unavailable; will keep retrying.");
                }

                ScheduleListenRetryLocked();
            }

            stateChanged = prevContested != _portContested || !string.Equals(prevWarning, _listenWarning, StringComparison.Ordinal);
        }

    AfterLock:
        if (listenToJoin is not null)
        {
            JoinMulticastGroupsSafe(listenToJoin);
        }

        if (stateChanged)
        {
            ListenStateChanged?.Invoke();
        }

        return healthy;
    }

    private TimeSpan InitialRetryInterval() =>
        _options.ListenRetryInterval < TimeSpan.Zero ? TimeSpan.Zero : _options.ListenRetryInterval;

    private TimeSpan MaxRetryInterval()
    {
        var initial = InitialRetryInterval();
        return _options.MaxListenRetryInterval < initial ? initial : _options.MaxListenRetryInterval;
    }

    private TimeSpan NextBackoffInterval(TimeSpan current)
    {
        var max = MaxRetryInterval();
        if (current <= TimeSpan.Zero || current >= max)
        {
            return max;
        }

        var currentTicks = current.Ticks;
        var maxTicks = max.Ticks;
        return currentTicks >= maxTicks / 2
            ? max
            : TimeSpan.FromTicks(currentTicks * 2);
    }

    private void ResetBackoffLocked() => _nextRetryDelay = InitialRetryInterval();

    private void StopListenRetryLocked()
    {
        _listenRetry?.Dispose();
        _listenRetry = null;
        ResetBackoffLocked();
    }

    private void ScheduleListenRetryLocked()
    {
        if (_disposed)
        {
            return;
        }

        var delay = _nextRetryDelay;
        _nextRetryDelay = NextBackoffInterval(delay);
        ListenRetryScheduled?.Invoke(delay);

        if (_listenRetry is null)
        {
            _listenRetry = new Timer(_ => RetryListenCore(resetBackoff: false), null, delay, Timeout.InfiniteTimeSpan);
        }
        else
        {
            _listenRetry.Change(delay, Timeout.InfiniteTimeSpan);
        }
    }

    private bool TryCountUdpListeners(int port, out int count)
    {
        try
        {
            if (UdpListenerCounter is { } counter)
            {
                count = counter(port);
                return true;
            }

            var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveUdpListeners();
            var matches = 0;
            foreach (var endpoint in listeners)
            {
                if (endpoint.Port == port)
                {
                    matches++;
                }
            }

            count = matches;
            return true;
        }
        catch (NetworkInformationException)
        {
            count = 0;
            return false;
        }
        catch (PlatformNotSupportedException)
        {
            count = 0;
            return false;
        }
    }

    /// <summary>
    /// Binds the reply port (exclusively when possible, else shared fallback) and starts receiving on it.
    /// Call with <c>_startGate</c> held; the caller must join multicast groups on the returned socket after releasing <c>_startGate</c>.
    /// </summary>
    private (ListenBindMode Mode, Socket? Listen) TryBindListenLocked(bool logContention)
    {
        Socket? listen = null;
        var mode = ListenBindMode.Unavailable;
        Socket? exclusive = null;
        try
        {
            // Bind exclusively first so another app already holding UDP 4002 (Govee Desktop, SignalRGB,
            // OpenRGB) is detected immediately instead of silently intercepting unicast scan replies.
            exclusive = CreateUdpSocket();
            if (OperatingSystem.IsWindows())
            {
                exclusive.ExclusiveAddressUse = true;
            }

            exclusive.Bind(new IPEndPoint(IPAddress.Any, _options.ListenPort));
            listen = exclusive;
            exclusive = null;
            mode = ListenBindMode.Exclusive;
        }
        catch (SocketException ex)
        {
            _portContested = true;
            _listenWarning = $"UDP port {_options.ListenPort} is already in use by another app (such as Govee Desktop, SignalRGB, or OpenRGB). " +
                "Wi-Fi discovery replies may be intercepted by that app; close it for reliable Wi-Fi discovery, or add lights by IP.";
            if (logContention)
            {
                _log.Warn(Source, _listenWarning, ex);
            }
        }
        finally
        {
            exclusive?.Dispose();
        }

        if (listen is null)
        {
            // Best-effort shared fallback: multicast replies may still arrive, though Windows delivers
            // unicast replies to only one listener.
            Socket? shared = null;
            try
            {
                shared = CreateUdpSocket();
                shared.ExclusiveAddressUse = false;
                shared.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                shared.Bind(new IPEndPoint(IPAddress.Any, _options.ListenPort));
                listen = shared;
                shared = null;
                mode = ListenBindMode.SharedFallback;
            }
            catch (SocketException ex)
            {
                if (logContention)
                {
                    _log.Debug(Source, $"Shared fallback bind on UDP {_options.ListenPort} also failed: {ex.SocketErrorCode}");
                }
            }
            finally
            {
                shared?.Dispose();
            }
        }

        if (listen is null)
        {
            lock (_scanSendGate)
            {
                _listen = null;
                _listenBindMode = ListenBindMode.Unavailable;
            }

            return (ListenBindMode.Unavailable, null);
        }

        try
        {
            listen.EnableBroadcast = true;
        }
        catch (SocketException)
        {
        }

        lock (_scanSendGate)
        {
            _listen = listen;
            _listenBindMode = mode;
        }

        _ = ReceiveLoopAsync(listen, _cts.Token);
        return (mode, listen);
    }

    /// <summary>Re-joins the Govee multicast group on all active adapters (e.g. after Wi-Fi reconnect or sleep/resume).</summary>
    public void RefreshMulticast()
    {
        Socket? listen;
        lock (_startGate)
        {
            if (_disposed || _listen is null)
            {
                return;
            }

            listen = _listen;
        }

        JoinMulticastGroupsSafe(listen);
    }

    /// <summary>
    /// Sends a discovery request everywhere it might be heard: multicast and broadcast on every adapter, plus
    /// <see cref="ExtraScanTargets"/> and <paramref name="directTargets"/>. Replies arrive via <see cref="DeviceDiscovered"/>.
    /// </summary>
    public void Scan(IEnumerable<IPAddress>? directTargets = null)
    {
        Start();
        Interlocked.Increment(ref _scanCount);
        var scan = GoveeLan.ScanPayload;
        var interfaces = (_options.UseMulticast || _options.UseBroadcast)
            ? GetLocalInterfaces().ToArray()
            : [];

        var targets = _extraScanTargets.Concat(directTargets ?? []).Distinct().ToArray();
        if (interfaces.Length == 0 && targets.Length == 0 && (_options.UseMulticast || _options.UseBroadcast) &&
            Interlocked.Exchange(ref _loggedNoInterfaces, 1) == 0)
        {
            _log.Warn(Source, "No active IPv4 network adapter was found for Wi-Fi light discovery.");
        }

        foreach (var (address, broadcast) in interfaces)
        {
            var sentMulticastFromListen = false;
            var sentSubnetFromListen = false;

            // Send multicast and subnet broadcast from the port-4002 listen socket when available:
            // this punches Windows Firewall's stateful UDP filter for replies to port 4002 and also
            // catches firmware that replies to the scan packet's source port instead of hardcoded 4002.
            lock (_scanSendGate)
            {
                var listen = _listen;
                if (listen is not null && !_disposed)
                {
                    if (_options.UseMulticast)
                    {
                        sentMulticastFromListen = TrySendScan(listen, address, GoveeLan.MulticastGroup, scan, s =>
                        {
                            s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, address.GetAddressBytes());
                            s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 2);
                        });
                    }

                    if (_options.UseBroadcast && broadcast is not null)
                    {
                        sentSubnetFromListen = TrySendScan(listen, address, broadcast, scan, s => s.EnableBroadcast = true);
                    }
                }
            }

            var needPerInterface =
                (_options.UseMulticast && !sentMulticastFromListen) ||
                _options.UseBroadcast;
            if (!needPerInterface)
            {
                continue;
            }

            using var socket = CreateUdpSocket();
            try
            {
                socket.Bind(new IPEndPoint(address, 0));
            }
            catch (SocketException ex)
            {
                _log.Debug(Source, $"Scan via {address} failed: {ex.Message}");
                continue;
            }

            // Each way is tried on its own: an adapter that refuses one may still carry the others.
            if (_options.UseMulticast && !sentMulticastFromListen)
            {
                TrySendScan(socket, address, GoveeLan.MulticastGroup, scan, s =>
                {
                    s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, address.GetAddressBytes());
                    s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 2);
                });
            }

            if (_options.UseBroadcast)
            {
                if (broadcast is not null && !sentSubnetFromListen)
                {
                    TrySendScan(socket, address, broadcast, scan, s => s.EnableBroadcast = true);
                }

                // Limited broadcast (255.255.255.255) needs an interface-bound socket so every adapter transmits it.
                TrySendScan(socket, address, IPAddress.Broadcast, scan, s => s.EnableBroadcast = true);
            }
        }

        foreach (var target in targets)
        {
            TrySendScanDirect(target, scan);
        }
    }

    /// <summary>
    /// Fire-and-forget command to a light's control port, sent once the light is ready for another datagram
    /// (see <see cref="GoveeLanOptions.CommandSpacing"/>). Datagrams to one light go out in call order.
    /// </summary>
    public ValueTask<bool> SendAsync(IPAddress address, byte[] payload, CancellationToken ct = default) =>
        SendAsync(address, payload.AsMemory(), ct);

    /// <summary>
    /// Zero-allocation fire-and-forget command to a light's control port, paced by <see cref="GoveeLanOptions.CommandSpacing"/>.
    /// Callers must keep <paramref name="payload"/> valid until the returned <see cref="ValueTask{TResult}"/> completes.
    /// </summary>
    public ValueTask<bool> SendAsync(IPAddress address, ReadOnlyMemory<byte> payload, CancellationToken ct = default)
    {
        var pacer = PacerFor(address);
        return pacer.SendAsync(
            (Client: this, EndPoint: pacer.CommandEndPoint!, SocketAddress: pacer.CommandSocketAddress!, Payload: payload),
            static state => state.Client.TrySend(state.EndPoint, state.SocketAddress, state.Payload),
            ct);
    }

    /// <summary>Asks one light directly for its scan reply: device id, model and firmware versions. Null if it doesn't answer.</summary>
    public Task<LanDeviceInfo?> ProbeAsync(IPAddress address, TimeSpan timeout, CancellationToken ct = default) =>
        WaitForScanReplyAsync(
            info => info.Address.Equals(address),
            async token =>
            {
                var pacer = PacerFor(address);
                await pacer.SendAsync(
                    (Client: this, EndPoint: pacer.ScanEndPoint!, SocketAddress: pacer.ScanSocketAddress!, Payload: GoveeLan.ScanPayload),
                    static state => state.Client.TrySendScanDirect(state.EndPoint, state.SocketAddress, state.Payload),
                    token).ConfigureAwait(false);
            },
            timeout,
            ct);

    /// <summary>
    /// Finds a light by its Govee device id wherever it is now, e.g. after the router gave it a new IP address.
    /// Scans every way <see cref="Scan"/> does, once a second until it answers. Null if it doesn't.
    /// </summary>
    public Task<LanDeviceInfo?> LocateAsync(string deviceId, TimeSpan timeout, CancellationToken ct = default) =>
        string.IsNullOrWhiteSpace(deviceId)
            ? Task.FromResult<LanDeviceInfo?>(null)
            : WaitForScanReplyAsync(
                info => string.Equals(info.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase),
                _ =>
                {
                    ScanCoalesced(TimeSpan.FromMilliseconds(900));
                    return ValueTask.CompletedTask;
                },
                timeout,
                ct);

    public async Task<LanDeviceStatus?> QueryStatusAsync(IPAddress address, TimeSpan timeout, CancellationToken ct = default)
    {
        var data = await RequestAsync(address, GoveeLan.DevStatusPayload, "devStatus", timeout, ct).ConfigureAwait(false);
        return data is JsonElement d ? GoveeLan.ParseDevStatus(d) : null;
    }

    /// <summary>Whether razer streaming is armed; null if the light doesn't answer the status query.</summary>
    public async Task<bool?> QueryRazerArmedAsync(IPAddress address, TimeSpan timeout, CancellationToken ct = default)
    {
        var data = await RequestAsync(address, GoveeLan.RazerStatusPayload, "status", timeout, ct).ConfigureAwait(false);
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
        lock (_startGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_networkSubscribed)
            {
                NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
                _networkSubscribed = false;
            }

            _cts.Cancel();
            _listenRetry?.Dispose();
            _listenRetry = null;
            _command?.Dispose();
            _command = null;
            Socket? listenToDispose;
            lock (_scanSendGate)
            {
                listenToDispose = _listen;
                _listen = null;
                _listenBindMode = ListenBindMode.Unavailable;
            }

            listenToDispose?.Dispose();
        }

        foreach (var (_, waiter) in _waiters)
        {
            waiter.Completion.TrySetCanceled();
        }

        _waiters.Clear();
        foreach (var (_, waiter) in _scanWaiters)
        {
            waiter.Completion.TrySetCanceled();
        }

        _scanWaiters.Clear();
        foreach (var (_, pacer) in _pacers)
        {
            pacer.Dispose();
        }

        _pacers.Clear();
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

    private async Task<JsonElement?> RequestAsync(IPAddress address, ReadOnlyMemory<byte> payload, string replyCommand, TimeSpan timeout, CancellationToken ct)
    {
        Start();
        var id = Interlocked.Increment(ref _nextWaiterId);
        var waiter = new Waiter(address, replyCommand);
        _waiters[id] = waiter;
        try
        {
            var pacer = PacerFor(address);
            if (!await pacer.SendAsync(
                (Client: this, EndPoint: pacer.CommandEndPoint!, SocketAddress: pacer.CommandSocketAddress!, Payload: payload),
                static state => state.Client.TrySend(state.EndPoint, state.SocketAddress, state.Payload),
                ct).ConfigureAwait(false))
            {
                return null;
            }

            return await waiter.Completion.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
        finally
        {
            _waiters.TryRemove(id, out _);
        }
    }

    /// <summary>Sends <paramref name="send"/> once a second until a scan reply matches or the timeout passes (null).</summary>
    private async Task<LanDeviceInfo?> WaitForScanReplyAsync(
        Func<LanDeviceInfo, bool> match, Func<CancellationToken, ValueTask> send, TimeSpan timeout, CancellationToken ct)
    {
        Start();
        var id = Interlocked.Increment(ref _nextWaiterId);
        var waiter = new ScanWaiter(match);
        _scanWaiters[id] = waiter;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        try
        {
            while (true)
            {
                await send(deadline.Token).ConfigureAwait(false);
                var resend = Task.Delay(TimeSpan.FromSeconds(1), deadline.Token);
                if (await Task.WhenAny(waiter.Completion.Task, resend).ConfigureAwait(false) == waiter.Completion.Task)
                {
                    return await waiter.Completion.Task.ConfigureAwait(false);
                }

                await resend.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
        finally
        {
            _scanWaiters.TryRemove(id, out _);
        }
    }

    private bool TrySendScan(Socket socket, IPAddress via, IPAddress destination, ReadOnlyMemory<byte> scan, Action<Socket> prepare)
    {
        try
        {
            prepare(socket);
            socket.SendTo(scan.Span, SocketFlags.None, new IPEndPoint(destination, _options.ScanPort));
            return true;
        }
        catch (SocketException ex)
        {
            _log.Debug(Source, $"Scan to {destination} via {via} failed: {ex.Message}");
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    /// <summary>Sends a direct scan packet from the port-4002 listen socket when available (falling back to the command socket).</summary>
    private bool TrySendScanDirect(IPAddress address, ReadOnlyMemory<byte> payload)
    {
        var pacer = PacerFor(address);
        return TrySendScanDirect(pacer.ScanEndPoint!, pacer.ScanSocketAddress!, payload);
    }

    private bool TrySendScanDirect(IPEndPoint endPoint, SocketAddress socketAddress, ReadOnlyMemory<byte> payload)
    {
        if (_disposed)
        {
            return false;
        }

        Start();
        lock (_scanSendGate)
        {
            if (_disposed)
            {
                return false;
            }

            var socket = _listen ?? _command;
            if (socket is null)
            {
                return false;
            }

            try
            {
                socket.SendTo(payload.Span, SocketFlags.None, socketAddress);
                return true;
            }
            catch (SocketException ex)
            {
                _log.Debug(Source, $"Direct scan to {endPoint.Address}:{endPoint.Port} failed: {ex.SocketErrorCode}");
                return false;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }
    }

    private DatagramPacer PacerFor(IPAddress address) =>
        _pacers.GetOrAdd(
            address,
            static (addr, state) => new DatagramPacer(
                state.Spacing,
                new IPEndPoint(addr, state.CommandPort),
                new IPEndPoint(addr, state.ScanPort)),
            (Spacing: _options.CommandSpacing, CommandPort: _options.CommandPort, ScanPort: _options.ScanPort));

    private bool TrySend(IPEndPoint endPoint, SocketAddress socketAddress, ReadOnlyMemory<byte> payload)
    {
        if (_disposed)
        {
            return false;
        }

        Start();
        var command = _command;
        if (command is null)
        {
            return false;
        }

        try
        {
            command.SendTo(payload.Span, SocketFlags.None, socketAddress);
            return true;
        }
        catch (SocketException ex)
        {
            _log.Debug(Source, $"Send to {endPoint.Address}:{endPoint.Port} failed: {ex.SocketErrorCode}");
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    private void ScanCoalesced(TimeSpan minInterval)
    {
        lock (_scanGate)
        {
            var now = Stopwatch.GetTimestamp();
            if (_lastCoalescedScan != 0 && Stopwatch.GetElapsedTime(_lastCoalescedScan, now) < minInterval)
            {
                return;
            }

            _lastCoalescedScan = now;
        }

        Scan();
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        // Offload interface enumeration and IGMP re-joins off the OS network-change callback thread.
        ThreadPool.UnsafeQueueUserWorkItem(static client => client.HandleNetworkAddressChanged(), this, preferLocal: false);
    }

    internal void HandleNetworkAddressChanged()
    {
        if (_disposed)
        {
            return;
        }

        Interlocked.Increment(ref _networkChangeGeneration);
        lock (_startGate)
        {
            if (!_disposed && _started && _listenBindMode != ListenBindMode.Exclusive && _listenRetry is not null)
            {
                ResetBackoffLocked();
                ScheduleListenRetryLocked();
            }
        }

        RefreshMulticast();
        NetworkChanged?.Invoke();
    }

    private IEnumerable<(IPAddress Address, IPAddress? Broadcast)> GetLocalInterfaces() =>
        InterfaceProvider is { } provider ? provider() : LocalInterfaces();

    private void JoinMulticastGroupsSafe(Socket listen)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            JoinMulticastGroups(listen);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void JoinMulticastGroups(Socket listen)
    {
        var joined = 0;
        foreach (var (address, _) in GetLocalInterfaces())
        {
            var option = new MulticastOption(GoveeLan.MulticastGroup, address);
            try
            {
                // Drop any stale IGMP membership first (e.g. after sleep/resume or Wi-Fi roam)
                // so Winsock doesn't reject AddMembership with WSAEADDRINUSE on a stale group entry.
                ApplyMulticastOption(listen, SocketOptionName.DropMembership, option);
            }
            catch (SocketException)
            {
                // Not currently a member, or adapter does not support multicast.
            }

            try
            {
                ApplyMulticastOption(listen, SocketOptionName.AddMembership, option);
                joined++;
            }
            catch (SocketException)
            {
                // Adapter without multicast support (VPNs, some virtual adapters) or already joined.
            }
        }

        if (joined == 0)
        {
            var fallback = new MulticastOption(GoveeLan.MulticastGroup);
            try
            {
                ApplyMulticastOption(listen, SocketOptionName.DropMembership, fallback);
            }
            catch (SocketException)
            {
            }

            try
            {
                ApplyMulticastOption(listen, SocketOptionName.AddMembership, fallback);
            }
            catch (SocketException)
            {
            }
        }
    }

    private void ApplyMulticastOption(Socket listen, SocketOptionName optionName, MulticastOption option)
    {
        if (MulticastOptionSetter is { } setter)
        {
            setter(listen, optionName, option);
            return;
        }

        listen.SetSocketOption(SocketOptionLevel.IP, optionName, option);
    }

    private Socket CreateUdpSocket()
    {
        if (SocketFactory is { } factory)
        {
            return factory();
        }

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
                result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, AnyEndPoint, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.OperationAborted)
            {
                return;
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.MessageSize)
            {
                continue;
            }
            catch (SocketException ex)
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                _log.Debug(Source, $"Receive failed: {ex.SocketErrorCode}");
                try
                {
                    await Task.Delay(200, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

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

            foreach (var waiter in _scanWaiters.Values)
            {
                if (waiter.Match(info))
                {
                    waiter.Completion.TrySetResult(info);
                }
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
    }

    private enum ListenBindMode
    {
        Unavailable,
        SharedFallback,
        Exclusive,
    }

    private sealed class ScanWaiter(Func<LanDeviceInfo, bool> match)
    {
        public Func<LanDeviceInfo, bool> Match { get; } = match;

        public TaskCompletionSource<LanDeviceInfo?> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Waiter(IPAddress address, string command)
    {
        public IPAddress Address { get; } = address;

        public string Command { get; } = command;

        public TaskCompletionSource<JsonElement?> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
