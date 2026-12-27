using System.Collections.Concurrent;
using System.Diagnostics;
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

    private enum PreferredMode
    {
        None,
        Balanced,
        ThroughputOptimized,
    }

    /// <summary>Lights whose cached GATT services may be stale (a connection or write failed): look them up over the air next time.</summary>
    private static readonly ConcurrentDictionary<ulong, byte> NeedsFreshServices = new();

    /// <summary>
    /// Lights whose last connect attempt failed or timed out: verify they are advertising passively outside the
    /// connect gate before taking the gate again, so offline or phone-held lights never starve healthy ones.
    /// </summary>
    private static readonly ConcurrentDictionary<ulong, byte> NeedsAdvertisementCheck = new();

    private static readonly Lock ActiveLinksGate = new();
    private static readonly HashSet<WinRtBleLink> ActiveLinks = [];
    private static readonly BleLinkSpeedPolicy SpeedPolicy = new();
    private static long s_rebalanceGeneration;
    private static int s_connectingLinks;

    private readonly ILog _log;
    private readonly bool _preferHighThroughput;
    private readonly bool _oneShot;
    private readonly bool _needsNotifications;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly Lock _paramGate = new();
    private BluetoothLEDevice? _device;
    private GattSession? _session;
    private GattDeviceService? _service;
    private GattCharacteristic? _write;
    private GattCharacteristic? _notify;
    private GattCharacteristic? _version;
    private GattWriteOption _writeOption = GattWriteOption.WriteWithoutResponse;
    private BluetoothLEPreferredConnectionParametersRequest? _connectionRequest;
    private PreferredMode _appliedMode;
    private long _appliedGeneration;
    private double _connectionIntervalMs;
    private double _linkTimeoutMs;
    private volatile string? _disconnectReason;
    private ulong _address;
    private bool _prepared;
    private bool _reachedWithCachedServices;
    private volatile bool _connected;
    private volatile bool _intentionalClose;
    private int _disconnectRaised;
    private int _disposed;

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public WinRtBleLink(string address, ILog log, bool preferHighThroughput = false, bool oneShot = false, bool needsNotifications = true)
    {
        Address = address;
        _log = log;
        _preferHighThroughput = preferHighThroughput && !oneShot;
        _oneShot = oneShot;
        _needsNotifications = needsNotifications;
    }

    internal bool IsOneShot => _oneShot;

    internal bool NeedsNotifications => _needsNotifications;

    public string Address { get; }

    public double? ConnectionIntervalMs => Volatile.Read(ref _connectionIntervalMs) is > 0 and var ms ? ms : null;

    public double? LinkTimeoutMs => Volatile.Read(ref _linkTimeoutMs) is > 0 and var ms ? ms : null;

    public string? DisconnectReason => _disconnectReason;

    public bool IsRadioConnecting => Volatile.Read(ref s_connectingLinks) > 0;

    public int MaxWriteLength
    {
        get
        {
            var session = _session;
            if (session is null || IsDisposed)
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

    public async Task PrepareAsync(CancellationToken ct)
    {
        if (!BleAddress.TryParse(Address, out var address))
        {
            throw new ArgumentException($"'{Address}' is not a Bluetooth address (expected the form A4:C1:38:12:34:56).");
        }

        _address = address;
        if (!_oneShot && !NeedsAdvertisementCheck.ContainsKey(address))
        {
            // Reserve a pre-connect slot when starting fresh so 3+ lights starting concurrently negotiate Balanced
            // on their first connect instead of churning 15 ms -> 60 ms. Preparing() does not erase any existing
            // 2-minute CountAfterLoss window, and retrying offline lights (NeedsAdvertisementCheck set) skip this
            // reservation so they never churn 2 healthy lights between ThroughputOptimized and Balanced.
            Rebalance(_ => SpeedPolicy.Preparing(this, address));
        }

        var initialDevice = await BluetoothLEDevice.FromBluetoothAddressAsync(address).AsTask(ct).ConfigureAwait(false);
        _device = initialDevice;

        var alreadyConnected = initialDevice?.ConnectionStatus == BluetoothConnectionStatus.Connected;
        _device = await ResolvePreparedDeviceAsync(
            initialDevice,
            isAlreadyConnected: alreadyConnected,
            needsAdvertisementCheck: NeedsAdvertisementCheck.ContainsKey(address),
            waitForAdvertisementAsync: token => SharedAdvertisementWatcher.WaitForAsync(address, AdvertisementWait, token),
            onAdvertisementHeard: () => NeedsAdvertisementCheck.TryRemove(address, out _),
            createWithAddressTypeAsync: (type, token) => BluetoothLEDevice.FromBluetoothAddressAsync(address, type).AsTask(token),
            disposeDevice: device =>
            {
                if (ReferenceEquals(_device, device))
                {
                    _device = null;
                }

                device.Dispose();
            },
            ct).ConfigureAwait(false);

        _prepared = true;

        if (!_oneShot)
        {
            // Promote from Preparing (or register a newly heard light) so the other links make room before connect.
            Rebalance(_ => SpeedPolicy.Found(this, address));
        }
    }

    internal static async Task<TDevice> ResolvePreparedDeviceAsync<TDevice>(
        TDevice? initialDevice,
        bool isAlreadyConnected,
        bool needsAdvertisementCheck,
        Func<CancellationToken, Task<BluetoothAddressType?>> waitForAdvertisementAsync,
        Action onAdvertisementHeard,
        Func<BluetoothAddressType, CancellationToken, Task<TDevice?>> createWithAddressTypeAsync,
        Action<TDevice> disposeDevice,
        CancellationToken ct)
        where TDevice : class
    {
        var device = initialDevice;
        var mustHearAdvertisement = device is null || (!isAlreadyConnected && needsAdvertisementCheck);
        if (mustHearAdvertisement)
        {
            // Listen passively outside the connect gate: Windows only knows unpaired lights it has heard
            // advertising recently, and an offline or phone-held light won't advertise at all.
            var addressType = await waitForAdvertisementAsync(ct).ConfigureAwait(false);
            if (addressType is not { } type)
            {
                if (device is not null)
                {
                    TryRun(() => disposeDevice(device));
                }

                throw new IOException(
                    "Light not found. Check that it is powered, within range of this PC, and not connected to the Govee Home app on a phone.");
            }

            onAdvertisementHeard();
            if (device is not null)
            {
                // Dispose any existing unconnected handle before recreating with the advertised address type
                // (Public vs Random) so stale GATT handles or wrong address types are never reused.
                TryRun(() => disposeDevice(device));
                device = null;
            }

            device = await createWithAddressTypeAsync(type, ct).ConfigureAwait(false);
        }

        if (device is null)
        {
            throw new IOException(
                "Light not found. Check that it is powered, within range of this PC, and not connected to the Govee Home app on a phone.");
        }

        return device;
    }

    public async Task ConnectAsync(CancellationToken ct)
    {
        if (!_prepared)
        {
            await PrepareAsync(ct).ConfigureAwait(false);
        }

        var address = _address;
        try
        {
            await ConnectCoreAsync(address, ct).ConfigureAwait(false);
            NeedsAdvertisementCheck.TryRemove(address, out _);
        }
        catch (Exception ex) when (ex is not ArgumentException)
        {
            // Require a passive advertisement check (outside the connect gate) before retrying, so an offline
            // or phone-held light cannot repeatedly hold the connect gate and block healthy lights.
            NeedsAdvertisementCheck[address] = 0;

            if (_reachedWithCachedServices && (ex is not OperationCanceledException || !ct.IsCancellationRequested))
            {
                // The light was there but setting up with Windows' cached copy of its services failed; that copy may be
                // out of date (e.g. after a firmware update), so ask the light itself next time.
                NeedsFreshServices[address] = 0;
            }

            throw;
        }
    }

    public void InvalidateCachedServices()
    {
        if (_reachedWithCachedServices && _address != 0)
        {
            NeedsFreshServices[_address] = 0;
            _log.Debug(Source, $"{Address}: connect timed out using cached GATT services; will refresh over the air on next retry.");
        }
    }

    public void MarkIntentionalClose() => _intentionalClose = true;

    private async Task ConnectCoreAsync(ulong address, CancellationToken ct)
    {
        var device = _device ?? throw new IOException(
            "Light not found. Check that it is powered, within range of this PC, and not connected to the Govee Home app on a phone.");

        Interlocked.Increment(ref s_connectingLinks);
        try
        {
            device.ConnectionStatusChanged += OnConnectionStatusChanged;
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            {
                device.ConnectionParametersChanged += OnConnectionParametersChanged;
            }

            _session = await GattSession.FromDeviceIdAsync(device.BluetoothDeviceId).AsTask(ct).ConfigureAwait(false);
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
            (_service, cacheMode) = await FindServiceAsync(device, fresh, ct).ConfigureAwait(false);

            // Fetch all characteristics of the Govee service in one call; otherwise looking up an optional
            // characteristic (like 2b12 version on older/non-encrypted lights) would force an uncached GATT round trip.
            BluetoothCacheMode charCacheMode;
            (_write, _notify, _version, charCacheMode) = await FindCharacteristicsAsync(_service, cacheMode, ct).ConfigureAwait(false);
            _reachedWithCachedServices = cacheMode == BluetoothCacheMode.Cached && charCacheMode == BluetoothCacheMode.Cached;

            _writeOption = _write.CharacteristicProperties.HasFlag(GattCharacteristicProperties.WriteWithoutResponse)
                ? GattWriteOption.WriteWithoutResponse
                : GattWriteOption.WriteWithResponse;

            // Services from the cache don't prove the light is reachable; the session going active does.
            if (maintained)
            {
                await WaitForActiveSessionAsync(_session, ct).ConfigureAwait(false);
            }

            if (_notify is not null && (!_oneShot || _needsNotifications))
            {
                await SubscribeAsync(_notify, ct).ConfigureAwait(false);
            }

            if (_oneShot)
            {
                _connected = true;
                if (cacheMode == BluetoothCacheMode.Uncached || charCacheMode == BluetoothCacheMode.Uncached)
                {
                    NeedsFreshServices.TryRemove(address, out _);
                }

                _log.Debug(Source, $"{Address}: one-shot connected ({cacheMode} services), {_writeOption}.");
            }
            else
            {
                Rebalance(_ => ActiveLinks.Add(this));
                try
                {
                    await Task.Delay(SettleTime, ct).ConfigureAwait(false);
                    _connected = true;
                    if (device.ConnectionStatus != BluetoothConnectionStatus.Connected || (maintained && _session.SessionStatus != GattSessionStatus.Active))
                    {
                        _connected = false;
                        throw new IOException("The light dropped the connection right after connecting. It may be too far from this PC.");
                    }
                }
                catch
                {
                    UnregisterActiveLinkAndRebalance();
                    throw;
                }

                if (cacheMode == BluetoothCacheMode.Uncached || charCacheMode == BluetoothCacheMode.Uncached)
                {
                    NeedsFreshServices.TryRemove(address, out _);
                }

                RefreshConnectionParameters(device, logAlways: true);
                var intervalNote = ConnectionIntervalMs is { } intervalMs ? $", interval {intervalMs:0.##} ms" : string.Empty;
                _log.Debug(Source, $"{Address}: connected ({cacheMode} services), ATT MTU {_session.MaxPduSize}, {_writeOption}{intervalNote}.");
            }
        }
        finally
        {
            Interlocked.Decrement(ref s_connectingLinks);
        }
    }

    public async Task<byte[]?> ReadVersionAsync(CancellationToken ct)
    {
        if (_version is null)
        {
            return null;
        }

        var result = await _version.ReadValueAsync(BluetoothCacheMode.Uncached).AsTask(ct).ConfigureAwait(false);
        if (result.Status != GattCommunicationStatus.Success)
        {
            if (result.Status == GattCommunicationStatus.ProtocolError)
            {
                // e.g. an invalid handle from stale cached services.
                NeedsFreshServices[_address] = 0;
            }

            throw new IOException(DescribeFailure("Version read", result.Status, result.ProtocolError));
        }

        if (result.Value is null)
        {
            throw new IOException("Version read failed: the light returned no version payload.");
        }

        return result.Value.ToArray();
    }

    public async Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        var characteristic = _write ?? throw new InvalidOperationException("Not connected.");
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var buffer = ToBuffer(data);
            if (_writeOption == GattWriteOption.WriteWithoutResponse)
            {
                var status = await characteristic.WriteValueAsync(buffer, GattWriteOption.WriteWithoutResponse).AsTask(ct).ConfigureAwait(false);
                if (status != GattCommunicationStatus.Success)
                {
                    if (status == GattCommunicationStatus.ProtocolError)
                    {
                        NeedsFreshServices[_address] = 0;
                    }

                    throw new IOException(DescribeFailure("Write", status, null));
                }
            }
            else
            {
                var result = await characteristic.WriteValueWithResultAsync(buffer, _writeOption).AsTask(ct).ConfigureAwait(false);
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
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static IBuffer ToBuffer(ReadOnlyMemory<byte> data) =>
        MemoryMarshal.TryGetArray(data, out var segment) && segment.Array is not null
            ? segment.Array.AsBuffer(segment.Offset, segment.Count)
            : data.ToArray().AsBuffer();

    public ValueTask DisposeAsync()
    {
        if (IsDisposed)
        {
            return ValueTask.CompletedTask;
        }

        // _writeLock is left undisposed: a write abandoned after its timeout may still finish and release it.
        return DisposeCoreAsync(
            tryBeginDispose: () => Interlocked.Exchange(ref _disposed, 1) == 0,
            markDisconnected: () => _connected = false,
            detachValueChanged: _notify is { } notify ? () => notify.ValueChanged -= OnValueChanged : null,
            isDeviceConnected: _device is { } deviceForStatus ? () => deviceForStatus.ConnectionStatus == BluetoothConnectionStatus.Connected : null,
            unsubscribeNotificationsAsync: _notify is { } notifyForCccd && (!_oneShot || _needsNotifications)
                ? ct => notifyForCccd.WriteClientCharacteristicConfigurationDescriptorAsync(
                    GattClientCharacteristicConfigurationDescriptorValue.None).AsTask(ct)
                : null,
            detachConnectionStatusChanged: _device is { } deviceForStatusEvent ? () => deviceForStatusEvent.ConnectionStatusChanged -= OnConnectionStatusChanged : null,
            detachConnectionParametersChanged: _device is { } deviceForParamsEvent
                ? () =>
                {
                    if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
                    {
                        deviceForParamsEvent.ConnectionParametersChanged -= OnConnectionParametersChanged;
                    }
                }
                : null,
            detachSessionStatusChanged: _session is { } sessionForEvent ? () => sessionForEvent.SessionStatusChanged -= OnSessionStatusChanged : null,
            releaseSessionConnection: _session is { } sessionForMaintain ? () => sessionForMaintain.MaintainConnection = false : null,
            disposeSession: _session is { } sessionForDispose ? sessionForDispose.Dispose : null,
            unregisterActiveLinkAndRebalance: UnregisterActiveLinkAndRebalance,
            disposeService: _service is { } service ? service.Dispose : null,
            disposeDevice: _device is { } deviceForDispose ? deviceForDispose.Dispose : null);
    }

    internal static async ValueTask DisposeCoreAsync(
        Func<bool> tryBeginDispose,
        Action? markDisconnected,
        Action? detachValueChanged,
        Func<bool>? isDeviceConnected,
        Func<CancellationToken, Task>? unsubscribeNotificationsAsync,
        Action? detachConnectionStatusChanged,
        Action? detachConnectionParametersChanged,
        Action? detachSessionStatusChanged,
        Action? releaseSessionConnection,
        Action? disposeSession,
        Action unregisterActiveLinkAndRebalance,
        Action? disposeService,
        Action? disposeDevice,
        TimeSpan? unsubscribeTimeout = null)
    {
        if (!tryBeginDispose())
        {
            return;
        }

        markDisconnected?.Invoke();
        try
        {
            if (detachValueChanged is not null)
            {
                TryRun(detachValueChanged);
            }

            if (unsubscribeNotificationsAsync is not null && isDeviceConnected is not null && TryRun(isDeviceConnected, fallback: false))
            {
                try
                {
                    using var timeout = new CancellationTokenSource(unsubscribeTimeout ?? TimeSpan.FromMilliseconds(500));
                    await unsubscribeNotificationsAsync(timeout.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or COMException or ObjectDisposedException or InvalidOperationException or UnauthorizedAccessException)
                {
                }
            }

            if (detachConnectionStatusChanged is not null)
            {
                TryRun(detachConnectionStatusChanged);
            }

            if (detachConnectionParametersChanged is not null)
            {
                TryRunConnectionParameters(detachConnectionParametersChanged);
            }
        }
        finally
        {
            if (detachSessionStatusChanged is not null)
            {
                TryRun(detachSessionStatusChanged);
            }

            if (releaseSessionConnection is not null)
            {
                TryRun(releaseSessionConnection);
            }

            if (disposeSession is not null)
            {
                TryRun(disposeSession);
            }

            unregisterActiveLinkAndRebalance();

            if (disposeService is not null)
            {
                TryRun(disposeService);
            }

            if (disposeDevice is not null)
            {
                TryRun(disposeDevice);
            }
        }
    }

    /// <summary>
    /// One shared, ref-counted passive advertisement watcher for all lights waiting to be seen. Passive scanning
    /// receives ADV_IND (with BluetoothAddress and BluetoothAddressType) without sending SCAN_REQ packets, so it
    /// interferes far less with other lights connecting or streaming, and sharing one watcher avoids ResourceInUse.
    /// </summary>
    private static class SharedAdvertisementWatcher
    {
        private static readonly SharedAdvertisementWatcherCoordinator Coordinator = new(new WinRtAdvertisementWatcherFactory());

        public static Task<BluetoothAddressType?> WaitForAsync(ulong address, TimeSpan timeout, CancellationToken ct) =>
            Coordinator.WaitForAsync(address, timeout, ct);
    }

    private sealed class WinRtAdvertisementWatcherFactory : IAdvertisementWatcherFactory
    {
        public IAdvertisementWatcher Create() => new WinRtAdvertisementWatcher();
    }

    private sealed class WinRtAdvertisementWatcher : IAdvertisementWatcher
    {
        private readonly BluetoothLEAdvertisementWatcher _inner = new() { ScanningMode = BluetoothLEScanningMode.Passive };
        private Action<IAdvertisementWatcher, ulong, BluetoothAddressType>? _received;
        private Action<IAdvertisementWatcher, BluetoothError>? _stopped;

        public event Action<IAdvertisementWatcher, ulong, BluetoothAddressType>? Received
        {
            add
            {
                var wasNull = _received is null;
                _received += value;
                if (wasNull && _received is not null)
                {
                    _inner.Received += OnInnerReceived;
                }
            }
            remove
            {
                _received -= value;
                if (_received is null)
                {
                    _inner.Received -= OnInnerReceived;
                }
            }
        }

        public event Action<IAdvertisementWatcher, BluetoothError>? Stopped
        {
            add
            {
                var wasNull = _stopped is null;
                _stopped += value;
                if (wasNull && _stopped is not null)
                {
                    _inner.Stopped += OnInnerStopped;
                }
            }
            remove
            {
                _stopped -= value;
                if (_stopped is null)
                {
                    _inner.Stopped -= OnInnerStopped;
                }
            }
        }

        public void Start() => _inner.Start();

        public void Stop() => _inner.Stop();

        private void OnInnerReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args) =>
            Volatile.Read(ref _received)?.Invoke(this, args.BluetoothAddress, args.BluetoothAddressType);

        private void OnInnerStopped(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementWatcherStoppedEventArgs args) =>
            Volatile.Read(ref _stopped)?.Invoke(this, args.Error);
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

    private static async Task<(GattCharacteristic Write, GattCharacteristic? Notify, GattCharacteristic? Version, BluetoothCacheMode Mode)>
        FindCharacteristicsAsync(GattDeviceService service, BluetoothCacheMode mode, CancellationToken ct)
    {
        // Try the primary cache mode first; only fall back to the other mode if the required write
        // characteristic is missing (so absent optional characteristics like 2b12 never force an uncached round trip).
        BluetoothCacheMode[] attempts = mode == BluetoothCacheMode.Cached
            ? [BluetoothCacheMode.Cached, BluetoothCacheMode.Uncached]
            : [BluetoothCacheMode.Uncached, BluetoothCacheMode.Cached];

        foreach (var attempt in attempts)
        {
            var result = await service.GetCharacteristicsAsync(attempt).AsTask(ct).ConfigureAwait(false);
            if (result.Status != GattCommunicationStatus.Success || result.Characteristics.Count == 0)
            {
                continue;
            }

            GattCharacteristic? write = null;
            GattCharacteristic? notify = null;
            GattCharacteristic? version = null;
            foreach (var characteristic in result.Characteristics)
            {
                if (characteristic.Uuid == GoveeBle.WriteCharacteristicUuid)
                {
                    write ??= characteristic;
                }
                else if (characteristic.Uuid == GoveeBle.NotifyCharacteristicUuid)
                {
                    notify ??= characteristic;
                }
                else if (characteristic.Uuid == GoveeBle.VersionCharacteristicUuid)
                {
                    version ??= characteristic;
                }
            }

            if (write is not null)
            {
                return (write, notify, version, attempt);
            }
        }

        throw new IOException("The light has no Govee write characteristic.");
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

    private void UnregisterActiveLinkAndRebalance()
    {
        if (_oneShot)
        {
            return;
        }

        ReleasePreferredParameters();
        var counted = false;
        var intentional = _intentionalClose;
        Rebalance(now =>
        {
            ActiveLinks.Remove(this);
            counted = SpeedPolicy.Closed(this, now, intentional);
        });
        if (counted)
        {
            _ = RebalanceLaterAsync();
        }
    }

    /// <summary>Once this light doesn't count any more, the others may go back to the fast mode.</summary>
    private static async Task RebalanceLaterAsync()
    {
        await Task.Delay(BleLinkSpeedPolicy.CountAfterLoss + TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        Rebalance(null);
    }

    /// <summary>
    /// Changes who is connected or about to connect, then gives every connected light the mode that fits. With up to two
    /// lights, strips ask for the fast mode; with more, all use the balanced one (see <see cref="BleLinkSpeedPolicy"/>).
    /// </summary>
    /// <param name="change">Gets the current time.</param>
    private static void Rebalance(Action<TimeSpan>? change)
    {
        WinRtBleLink[] links;
        int lights;
        long generation;
        lock (ActiveLinksGate)
        {
            var now = Stopwatch.GetElapsedTime(0);
            change?.Invoke(now);
            lights = SpeedPolicy.CountLights(now);
            generation = ++s_rebalanceGeneration;
            links = [.. ActiveLinks];
        }

        foreach (var link in links)
        {
            var target = lights > BleLinkSpeedPolicy.MaxFastLights
                ? PreferredMode.Balanced
                : link._preferHighThroughput
                    ? PreferredMode.ThroughputOptimized
                    : PreferredMode.None;
            link.ApplyPreferredParameters(target, lights, generation);
        }
    }

    private void ApplyPreferredParameters(PreferredMode target, int lights, long generation)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            return;
        }

        lock (_paramGate)
        {
            if (IsDisposed || _device is null || generation < _appliedGeneration)
            {
                return;
            }

            _appliedGeneration = generation;
            if (_appliedMode == target)
            {
                return;
            }

            if (_connectionRequest is not null)
            {
                TryRun(_connectionRequest.Dispose);
                _connectionRequest = null;
            }

            _appliedMode = PreferredMode.None;
            if (target == PreferredMode.None)
            {
                return;
            }

            try
            {
                var parameters = target == PreferredMode.ThroughputOptimized
                    ? BluetoothLEPreferredConnectionParameters.ThroughputOptimized
                    : BluetoothLEPreferredConnectionParameters.Balanced;
                var request = _device.RequestPreferredConnectionParameters(parameters);
                _log.Debug(Source, $"{Address}: {target} connection parameters {request.Status} ({lights} Bluetooth light(s)).");
                if (request.Status == BluetoothLEPreferredConnectionParametersRequestStatus.Success)
                {
                    _connectionRequest = request;
                    _appliedMode = target;
                }
                else
                {
                    TryRun(request.Dispose);
                }
            }
            catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException or TypeLoadException or MissingMethodException)
            {
                _log.Debug(Source, $"{Address}: couldn't request {target} connection parameters: {ex.Message}");
            }
        }
    }

    private void ReleasePreferredParameters()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            return;
        }

        lock (_paramGate)
        {
            if (_connectionRequest is not null)
            {
                TryRun(_connectionRequest.Dispose);
                _connectionRequest = null;
            }

            _appliedMode = PreferredMode.None;
        }
    }

    private void OnConnectionParametersChanged(BluetoothLEDevice sender, object args) =>
        RefreshConnectionParameters(sender, logAlways: false);

    private void RefreshConnectionParameters(BluetoothLEDevice sender, bool logAlways)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) || IsDisposed)
        {
            return;
        }

        try
        {
            var parameters = sender.GetConnectionParameters();
            if (parameters is not null && parameters.ConnectionInterval > 0)
            {
                var intervalMs = parameters.ConnectionInterval * 1.25;
                var previous = Volatile.Read(ref _connectionIntervalMs);
                Volatile.Write(ref _connectionIntervalMs, intervalMs);
                Volatile.Write(ref _linkTimeoutMs, parameters.LinkTimeout * 10.0);
                if (logAlways || Math.Abs(previous - intervalMs) >= 0.5)
                {
                    _log.Debug(
                        Source,
                        $"{Address}: connection interval {intervalMs:0.##} ms (latency {parameters.ConnectionLatency}, timeout {parameters.LinkTimeout * 10} ms).");
                }
            }
        }
        catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException or TypeLoadException or MissingMethodException)
        {
        }
    }

    private void OnValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        if (args.CharacteristicValue is IBuffer buffer)
        {
            try
            {
                Notification?.Invoke(buffer.ToArray());
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                _log.Debug(Source, $"{Address}: notification callback failed: {ex.Message}");
            }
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
            _disconnectReason = reason;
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
        catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException or UnauthorizedAccessException)
        {
        }
    }

    private static T TryRun<T>(Func<T> func, T fallback)
    {
        try
        {
            return func();
        }
        catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException or UnauthorizedAccessException)
        {
            return fallback;
        }
    }

    private static void TryRunConnectionParameters(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException or UnauthorizedAccessException or TypeLoadException or MissingMethodException)
        {
        }
    }
}

internal interface IAdvertisementWatcher
{
    event Action<IAdvertisementWatcher, ulong, BluetoothAddressType>? Received;

    event Action<IAdvertisementWatcher, BluetoothError>? Stopped;

    void Start();

    void Stop();
}

internal interface IAdvertisementWatcherFactory
{
    IAdvertisementWatcher Create();
}

internal sealed class SharedAdvertisementWatcherCoordinator(IAdvertisementWatcherFactory watcherFactory)
{
    private readonly Lock _gate = new();
    private readonly List<Waiter> _waiters = [];
    private IAdvertisementWatcher? _watcher;

    public async Task<BluetoothAddressType?> WaitForAsync(ulong address, TimeSpan timeout, CancellationToken ct)
    {
        var waiter = new Waiter(address);
        lock (_gate)
        {
            _waiters.Add(waiter);
            if (_watcher is null)
            {
                var watcher = watcherFactory.Create();
                watcher.Received += OnReceived;
                watcher.Stopped += OnStopped;
                try
                {
                    watcher.Start();
                    _watcher = watcher;
                }
                catch
                {
                    watcher.Received -= OnReceived;
                    watcher.Stopped -= OnStopped;
                    _waiters.Remove(waiter);
                    throw;
                }
            }
        }

        try
        {
            return await waiter.Found.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }
        finally
        {
            lock (_gate)
            {
                _waiters.Remove(waiter);
                if (_waiters.Count == 0 && _watcher is not null)
                {
                    var watcher = _watcher;
                    _watcher = null;
                    watcher.Received -= OnReceived;
                    watcher.Stopped -= OnStopped;
                    TryStop(watcher);
                }
            }
        }
    }

    private void OnReceived(IAdvertisementWatcher sender, ulong bluetoothAddress, BluetoothAddressType addressType)
    {
        List<TaskCompletionSource<BluetoothAddressType?>>? matched = null;
        lock (_gate)
        {
            foreach (var waiter in _waiters)
            {
                if (waiter.Address == bluetoothAddress)
                {
                    (matched ??= []).Add(waiter.Found);
                }
            }
        }

        if (matched is not null)
        {
            foreach (var tcs in matched)
            {
                tcs.TrySetResult(addressType);
            }
        }
    }

    private void OnStopped(IAdvertisementWatcher sender, BluetoothError error)
    {
        List<Waiter> pending;
        lock (_gate)
        {
            if (!ReferenceEquals(_watcher, sender))
            {
                return;
            }

            _watcher = null;
            sender.Received -= OnReceived;
            sender.Stopped -= OnStopped;
            pending = [.. _waiters];
        }

        foreach (var waiter in pending)
        {
            if (error != BluetoothError.Success)
            {
                waiter.Found.TrySetException(new IOException($"Bluetooth scan stopped ({error}). Check that Bluetooth is turned on."));
            }
            else
            {
                waiter.Found.TrySetResult(null);
            }
        }
    }

    private static void TryStop(IAdvertisementWatcher watcher)
    {
        try
        {
            watcher.Stop();
        }
        catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException or UnauthorizedAccessException)
        {
        }
    }

    private sealed class Waiter(ulong address)
    {
        public ulong Address { get; } = address;

        public TaskCompletionSource<BluetoothAddressType?> Found { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
