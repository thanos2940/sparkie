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
/// Windows connects to any light it has recently heard advertising.
/// </summary>
internal sealed class WinRtBleLink : IBleLink
{
    private const string Source = "Bluetooth";
    private static readonly TimeSpan AdvertisementWait = TimeSpan.FromSeconds(8);

    private readonly ILog _log;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private BluetoothLEDevice? _device;
    private GattSession? _session;
    private GattDeviceService? _service;
    private GattCharacteristic? _write;
    private GattCharacteristic? _notify;
    private GattCharacteristic? _version;
    private GattWriteOption _writeOption = GattWriteOption.WriteWithoutResponse;
    private BluetoothLEPreferredConnectionParametersRequest? _connectionRequest;
    private volatile bool _connected;
    private int _disconnectRaised;
    private bool _disposed;

    public WinRtBleLink(string address, ILog log)
    {
        Address = address;
        _log = log;
    }

    public string Address { get; }

    public int MaxWriteLength => _session is { } session ? Math.Max(20, session.MaxPduSize - 3) : 20;

    public event Action<byte[]>? Notification;

    public event Action? Disconnected;

    public async Task ConnectAsync(CancellationToken ct)
    {
        if (!BleAddress.TryParse(Address, out var address))
        {
            throw new ArgumentException($"'{Address}' is not a Bluetooth address (expected the form A4:C1:38:12:34:56).");
        }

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
        _session.MaintainConnection = true;
        _session.SessionStatusChanged += OnSessionStatusChanged;

        var cacheMode = BluetoothCacheMode.Uncached;
        (_service, cacheMode) = await FindServiceAsync(_device, ct).ConfigureAwait(false);
        _write = await FindCharacteristicAsync(_service, GoveeBle.WriteCharacteristicUuid, cacheMode, ct).ConfigureAwait(false)
            ?? throw new IOException("The light has no Govee write characteristic.");
        _notify = await FindCharacteristicAsync(_service, GoveeBle.NotifyCharacteristicUuid, cacheMode, ct).ConfigureAwait(false);
        _version = await FindCharacteristicAsync(_service, GoveeBle.VersionCharacteristicUuid, cacheMode, ct).ConfigureAwait(false);

        _writeOption = _write.CharacteristicProperties.HasFlag(GattCharacteristicProperties.WriteWithoutResponse)
            ? GattWriteOption.WriteWithoutResponse
            : GattWriteOption.WriteWithResponse;

        if (_notify is not null)
        {
            await SubscribeAsync(_notify, ct).ConfigureAwait(false);
        }

        RequestFastConnection();
        _connected = true;
        _log.Debug(Source, $"{Address}: connected, ATT MTU {_session.MaxPduSize}, {_writeOption}.");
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
        TryRun(() => _service?.Dispose());
        TryRun(() => _device?.Dispose());
        _writeLock.Dispose();
    }

    private static async Task<BluetoothAddressType?> WaitForAdvertisementAsync(ulong address, TimeSpan timeout, CancellationToken ct)
    {
        var found = new TaskCompletionSource<BluetoothAddressType>(TaskCreationOptions.RunContinuationsAsynchronously);
        var watcher = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Active };
        void OnReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
        {
            if (args.BluetoothAddress == address)
            {
                found.TrySetResult(args.BluetoothAddressType);
            }
        }

        watcher.Received += OnReceived;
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
            TryRun(watcher.Stop);
        }
    }

    private static async Task<(GattDeviceService Service, BluetoothCacheMode Mode)> FindServiceAsync(BluetoothLEDevice device, CancellationToken ct)
    {
        // Uncached discovery makes Windows connect now; the cached fallback helps lights that are slow to answer.
        GattDeviceServicesResult? last = null;
        foreach (var mode in new[] { BluetoothCacheMode.Uncached, BluetoothCacheMode.Cached })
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
        var result = await service.GetCharacteristicsForUuidAsync(uuid, mode).AsTask(ct).ConfigureAwait(false);
        if (result.Status == GattCommunicationStatus.Success && result.Characteristics.Count > 0)
        {
            return result.Characteristics[0];
        }

        if (mode == BluetoothCacheMode.Uncached)
        {
            result = await service.GetCharacteristicsForUuidAsync(uuid, BluetoothCacheMode.Cached).AsTask(ct).ConfigureAwait(false);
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
            _log.Warn(Source, $"{Address}: couldn't subscribe to notifications ({status}); encrypted lights won't connect.");
        }
    }

    private void RequestFastConnection()
    {
        // Windows 11 lets apps ask for a short connection interval, which roughly doubles how many updates get through.
        if (_device is null || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            return;
        }

        try
        {
            _connectionRequest = _device.RequestPreferredConnectionParameters(BluetoothLEPreferredConnectionParameters.ThroughputOptimized);
            _log.Debug(Source, $"{Address}: throughput-optimised connection parameters {_connectionRequest.Status}.");
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or TypeLoadException or MissingMethodException)
        {
            _log.Debug(Source, $"{Address}: couldn't request faster connection parameters: {ex.Message}");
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
