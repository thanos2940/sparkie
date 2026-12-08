using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Sparkie.Core.Ble;
using Sparkie.Core.Logging;
using Sparkie.Core.Protocol;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;

namespace Sparkie.Platform.Windows.Bluetooth;

/// <summary>
/// GATT connection to a Govee light through the WinRT Bluetooth APIs. Lights don't need to be paired:
/// Windows connects to any light it has recently heard advertising. The connection sequence follows bleak's
/// WinRT backend: keep the connection alive with a GATT session, use Windows' cached services when it has
/// them, and only report "connected" once the session is active.
/// </summary>
internal sealed class WinRtBleLink : IBleLink
{
    private const string Source = "Bluetooth";
    private static readonly TimeSpan AdvertisementWait = TimeSpan.FromSeconds(5);

    /// <summary>How long Windows may take to bring the connection up once the session asks for it.</summary>
    private static readonly TimeSpan SessionActiveTimeout = TimeSpan.FromSeconds(6);

    /// <summary>A weak link can drop a moment after connecting (homebridge-govee checks after 500 ms); check before streaming.</summary>
    private static readonly TimeSpan SettleTime = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// Lights that get throughput-optimised connection parameters. Microsoft warns those parameters reduce how many
    /// connections the radio can hold at once, so the rest keep the defaults.
    /// </summary>
    private const int MaxFastLinks = 2;

    /// <summary>Lights whose cached GATT services may be stale (a connection or write failed): look them up over the air next time.</summary>
    private static readonly ConcurrentDictionary<ulong, byte> NeedsFreshServices = new();

    private static int s_fastLinks;

    private readonly ILog _log;
    private readonly bool _preferHighThroughput;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private BluetoothLEDevice? _device;
    private GattSession? _session;
    private GattDeviceService? _service;
    private GattCharacteristic? _write;
    private GattCharacteristic? _notify;
    private GattCharacteristic? _version;
    private GattWriteOption _writeOption = GattWriteOption.WriteWithoutResponse;
    private BluetoothLEPreferredConnectionParametersRequest? _connectionRequest;
    private ulong _address;
    private bool _reachedWithCachedServices;
    private bool _holdsFastLink;
    private volatile bool _connected;
    private int _disconnectRaised;
    private bool _disposed;

    public WinRtBleLink(string address, ILog log, bool preferHighThroughput = false)
    {
        Address = address;
        _log = log;
        _preferHighThroughput = preferHighThroughput;
    }

    public string Address { get; }

    public int MaxWriteLength
    {
        get
        {
            var session = _session;
            if (session is null || _disposed)
            {
                return 20;
            }

            try
            {
                return Math.Max(20, session.MaxPduSize - 3);
            }
            catch (Exception ex) when (ex is ObjectDisposedException or COMException or InvalidOperationException)
            {
                return 20;
            }
        }
    }

    public event Action<byte[]>? Notification;

    public event Action? Disconnected;

    public async Task ConnectAsync(CancellationToken ct)
    {
        if (!BleAddress.TryParse(Address, out var address))
        {
            throw new ArgumentException($"'{Address}' is not a Bluetooth address (expected the form A4:C1:38:12:34:56).");
        }

        _address = address;
        try
        {
            await ConnectCoreAsync(address, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (_reachedWithCachedServices && (ex is not OperationCanceledException || !ct.IsCancellationRequested))
        {
            // The light was there but setting up with Windows' cached copy of its services failed; that copy may be
            // out of date (e.g. after a firmware update), so ask the light itself next time.
            NeedsFreshServices[address] = 0;
            throw;
        }
    }

    private async Task ConnectCoreAsync(ulong address, CancellationToken ct)
    {
        _device = await BluetoothLEDevice.FromBluetoothAddressAsync(address).AsTask(ct).ConfigureAwait(false);
        if (_device is null)
        {
            // Windows only knows unpaired lights it has heard advertising recently, so listen for it first.
            var addressType = await WaitForAdvertisementAsync(address, AdvertisementWait, ct).ConfigureAwait(false);
            if (addressType is { } type)
            {
                _device = await BluetoothLEDevice.FromBluetoothAddressAsync(address, type).AsTask(ct).ConfigureAwait(false);
            }
        }

        if (_device is null)
        {
            throw new IOException(
                "Light not found. Check that it is powered, within range of this PC, and not connected to the Govee Home app on a phone.");
        }

        _device.ConnectionStatusChanged += OnConnectionStatusChanged;
        _session = await GattSession.FromDeviceIdAsync(_device.BluetoothDeviceId).AsTask(ct).ConfigureAwait(false);
        _session.SessionStatusChanged += OnSessionStatusChanged;
        var maintained = _session.CanMaintainConnection;
        if (maintained)
        {
            // Makes Windows connect now and stay connected (it otherwise drops idle links after a few seconds).
            _session.MaintainConnection = true;
        }

        // Cached services skip a GATT discovery round trip; fall back to asking the light when there are none.
        // Without a maintained session nothing else makes Windows connect, so then the light is asked directly.
        var fresh = !maintained || NeedsFreshServices.ContainsKey(address);
        BluetoothCacheMode cacheMode;
        (_service, cacheMode) = await FindServiceAsync(_device, fresh, ct).ConfigureAwait(false);
        _reachedWithCachedServices = cacheMode == BluetoothCacheMode.Cached;

        _write = await FindCharacteristicAsync(_service, GoveeBle.WriteCharacteristicUuid, cacheMode, ct).ConfigureAwait(false)
            ?? throw new IOException("The light has no Govee write characteristic.");
        _notify = await FindCharacteristicAsync(_service, GoveeBle.NotifyCharacteristicUuid, cacheMode, ct).ConfigureAwait(false);
        _version = await FindCharacteristicAsync(_service, GoveeBle.VersionCharacteristicUuid, cacheMode, ct).ConfigureAwait(false);

        _writeOption = _write.CharacteristicProperties.HasFlag(GattCharacteristicProperties.WriteWithoutResponse)
            ? GattWriteOption.WriteWithoutResponse
            : GattWriteOption.WriteWithResponse;

        // Services from the cache don't prove the light is reachable; the session going active does.
        if (maintained)
        {
            await WaitForActiveSessionAsync(_session, ct).ConfigureAwait(false);
        }

        if (_notify is not null)
        {
            await SubscribeAsync(_notify, ct).ConfigureAwait(false);
        }

        RequestFastConnection();

        await Task.Delay(SettleTime, ct).ConfigureAwait(false);
        _connected = true;
        if (_device.ConnectionStatus != BluetoothConnectionStatus.Connected || (maintained && _session.SessionStatus != GattSessionStatus.Active))
        {
            _connected = false;
            throw new IOException("The light dropped the connection right after connecting. It may be too far from this PC.");
        }
        if (cacheMode == BluetoothCacheMode.Uncached)
        {
            NeedsFreshServices.TryRemove(address, out _);
        }

        _log.Debug(Source, $"{Address}: connected ({cacheMode} services), ATT MTU {_session.MaxPduSize}, {_writeOption}.");
    }

    public async Task<byte[]?> ReadVersionAsync(CancellationToken ct)
    {
        if (_version is null)
        {
            return null;
        }

        var result = await _version.ReadValueAsync(BluetoothCacheMode.Uncached).AsTask(ct).ConfigureAwait(false);
        return result.Status == GattCommunicationStatus.Success && result.Value is not null ? result.Value.ToArray() : null;
    }

    public async Task WriteAsync(byte[] data, CancellationToken ct)
    {
        var characteristic = _write ?? throw new InvalidOperationException("Not connected.");
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var result = await characteristic.WriteValueWithResultAsync(data.AsBuffer(), _writeOption).AsTask(ct).ConfigureAwait(false);
            if (result.Status != GattCommunicationStatus.Success)
            {
                if (result.Status == GattCommunicationStatus.ProtocolError)
                {
                    // e.g. an invalid handle from stale cached services.
                    NeedsFreshServices[_address] = 0;
                }

                throw new IOException(DescribeFailure("Write", result.Status, result.ProtocolError));
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _connected = false;
        if (_notify is not null)
        {
            _notify.ValueChanged -= OnValueChanged;
            if (_device?.ConnectionStatus == BluetoothConnectionStatus.Connected)
            {
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                    await _notify.WriteClientCharacteristicConfigurationDescriptorAsync(
                        GattClientCharacteristicConfigurationDescriptorValue.None).AsTask(timeout.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or COMException or ObjectDisposedException)
                {
                }
            }
        }

        if (_device is not null)
        {
            _device.ConnectionStatusChanged -= OnConnectionStatusChanged;
        }

        if (_session is not null)
        {
            _session.SessionStatusChanged -= OnSessionStatusChanged;
            TryRun(() => _session.MaintainConnection = false);
            TryRun(_session.Dispose);
        }

        TryRun(() => _connectionRequest?.Dispose());
        ReleaseFastLink();

        TryRun(() => _service?.Dispose());
        TryRun(() => _device?.Dispose());

        // _writeLock is left undisposed: a write abandoned after its timeout may still finish and release it.
    }

    private static async Task<BluetoothAddressType?> WaitForAdvertisementAsync(ulong address, TimeSpan timeout, CancellationToken ct)
    {
        var found = new TaskCompletionSource<BluetoothAddressType?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var watcher = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Active };
        void OnReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
        {
            if (args.BluetoothAddress == address)
            {
                found.TrySetResult(args.BluetoothAddressType);
            }
        }

        void OnStopped(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementWatcherStoppedEventArgs args)
        {
            if (args.Error != BluetoothError.Success)
            {
                found.TrySetException(new IOException($"Bluetooth scan stopped ({args.Error}). Check that Bluetooth is turned on."));
            }
            else
            {
                found.TrySetResult(null);
            }
        }

        watcher.Received += OnReceived;
        watcher.Stopped += OnStopped;
        try
        {
            watcher.Start();
            return await found.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }
        finally
        {
            watcher.Received -= OnReceived;
            watcher.Stopped -= OnStopped;
            TryRun(watcher.Stop);
        }
    }

    private static async Task WaitForActiveSessionAsync(GattSession session, CancellationToken ct)
    {
        var active = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnStatus(GattSession sender, GattSessionStatusChangedEventArgs args)
        {
            if (args.Status == GattSessionStatus.Active)
            {
                active.TrySetResult();
            }
        }

        session.SessionStatusChanged += OnStatus;
        try
        {
            if (session.SessionStatus != GattSessionStatus.Active)
            {
                await active.Task.WaitAsync(SessionActiveTimeout, ct).ConfigureAwait(false);
            }
        }
        catch (TimeoutException)
        {
            throw new IOException(
                "The light didn't accept the connection. Check that it is powered, in range, and not connected to the Govee Home app on a phone.");
        }
        finally
        {
            session.SessionStatusChanged -= OnStatus;
        }
    }

    private static async Task<(GattDeviceService Service, BluetoothCacheMode Mode)> FindServiceAsync(BluetoothLEDevice device, bool fresh, CancellationToken ct)
    {
        GattDeviceServicesResult? last = null;
        BluetoothCacheMode[] modes = fresh
            ? [BluetoothCacheMode.Uncached, BluetoothCacheMode.Cached]
            : [BluetoothCacheMode.Cached, BluetoothCacheMode.Uncached];
        foreach (var mode in modes)
        {
            last = await device.GetGattServicesForUuidAsync(GoveeBle.ServiceUuid, mode).AsTask(ct).ConfigureAwait(false);
            if (last.Status == GattCommunicationStatus.Success && last.Services.Count > 0)
            {
                for (var i = 1; i < last.Services.Count; i++)
                {
                    last.Services[i].Dispose();
                }

                return (last.Services[0], mode);
            }
        }

        if (last is { Status: GattCommunicationStatus.Success })
        {
            throw new IOException("This device doesn't offer the Govee light service. Is it a Govee light?");
        }

        throw new IOException(DescribeFailure("Connect", last!.Status, last.ProtocolError));
    }

    private static async Task<GattCharacteristic?> FindCharacteristicAsync(GattDeviceService service, Guid uuid, BluetoothCacheMode mode, CancellationToken ct)
    {
        // Try the other mode too: a stale cache can lack a characteristic, and a busy light can fail a live lookup.
        foreach (var attempt in new[] { mode, mode == BluetoothCacheMode.Cached ? BluetoothCacheMode.Uncached : BluetoothCacheMode.Cached })
        {
            var result = await service.GetCharacteristicsForUuidAsync(uuid, attempt).AsTask(ct).ConfigureAwait(false);
            if (result.Status == GattCommunicationStatus.Success && result.Characteristics.Count > 0)
            {
                return result.Characteristics[0];
            }
        }

        return null;
    }

    private async Task SubscribeAsync(GattCharacteristic characteristic, CancellationToken ct)
    {
        var properties = characteristic.CharacteristicProperties;
        var value = properties.HasFlag(GattCharacteristicProperties.Notify)
            ? GattClientCharacteristicConfigurationDescriptorValue.Notify
            : properties.HasFlag(GattCharacteristicProperties.Indicate)
                ? GattClientCharacteristicConfigurationDescriptorValue.Indicate
                : GattClientCharacteristicConfigurationDescriptorValue.None;
        if (value == GattClientCharacteristicConfigurationDescriptorValue.None)
        {
            return;
        }

        characteristic.ValueChanged += OnValueChanged;
        var status = await characteristic.WriteClientCharacteristicConfigurationDescriptorAsync(value).AsTask(ct).ConfigureAwait(false);
        if (status != GattCommunicationStatus.Success)
        {
            characteristic.ValueChanged -= OnValueChanged;
            _log.Warn(Source, $"{Address}: couldn't subscribe to notifications ({status}); retrying with fresh GATT services.");
            throw new IOException(DescribeFailure("Notification subscribe", status, null));
        }
    }

    private void RequestFastConnection()
    {
        // Windows 11 lets apps ask for a short connection interval, so more writes get through each second.
        // Reserve the limited high-throughput slots for multi-segment strips rather than single-colour bulbs.
        if (_device is null || !_preferHighThroughput || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            return;
        }

        if (Interlocked.Increment(ref s_fastLinks) > MaxFastLinks)
        {
            Interlocked.Decrement(ref s_fastLinks);
            _log.Debug(Source, $"{Address}: keeping default connection parameters ({MaxFastLinks} lights already use faster ones).");
            return;
        }

        _holdsFastLink = true;
        try
        {
            _connectionRequest = _device.RequestPreferredConnectionParameters(BluetoothLEPreferredConnectionParameters.ThroughputOptimized);
            _log.Debug(Source, $"{Address}: throughput-optimised connection parameters {_connectionRequest.Status}.");
            if (_connectionRequest.Status != BluetoothLEPreferredConnectionParametersRequestStatus.Success)
            {
                TryRun(_connectionRequest.Dispose);
                _connectionRequest = null;
                ReleaseFastLink();
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or TypeLoadException or MissingMethodException)
        {
            _log.Debug(Source, $"{Address}: couldn't request faster connection parameters: {ex.Message}");
            ReleaseFastLink();
        }
    }

    private void ReleaseFastLink()
    {
        if (_holdsFastLink)
        {
            _holdsFastLink = false;
            Interlocked.Decrement(ref s_fastLinks);
        }
    }

    private void OnValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        if (args.CharacteristicValue is IBuffer buffer)
        {
            Notification?.Invoke(buffer.ToArray());
        }
    }

    private void OnConnectionStatusChanged(BluetoothLEDevice sender, object args)
    {
        if (_connected && sender.ConnectionStatus == BluetoothConnectionStatus.Disconnected)
        {
            RaiseDisconnected("connection dropped");
        }
    }

    private void OnSessionStatusChanged(GattSession sender, GattSessionStatusChangedEventArgs args)
    {
        if (_connected && args.Status == GattSessionStatus.Closed)
        {
            RaiseDisconnected($"session closed ({args.Error})");
        }
    }

    private void RaiseDisconnected(string reason)
    {
        if (Interlocked.Exchange(ref _disconnectRaised, 1) == 0)
        {
            _log.Debug(Source, $"{Address}: {reason}.");
            Disconnected?.Invoke();
        }
    }

    private static string DescribeFailure(string action, GattCommunicationStatus status, byte? protocolError) => status switch
    {
        GattCommunicationStatus.Unreachable =>
            $"{action} failed: the light is unreachable. It may be off, out of range, or connected to the Govee Home app on a phone (close the app or turn off the phone's Bluetooth).",
        GattCommunicationStatus.AccessDenied =>
            $"{action} failed: Windows denied access to the light. Check that apps may use Bluetooth in Settings > Privacy & security.",
        GattCommunicationStatus.ProtocolError =>
            $"{action} failed: the light returned GATT error 0x{protocolError.GetValueOrDefault():X2}.",
        _ => $"{action} failed: {status}.",
    };

    private static void TryRun(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }
}
