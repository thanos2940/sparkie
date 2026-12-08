using Sparkie.Core.Ble;
using Sparkie.Core.Devices;
using Sparkie.Core.Protocol;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;

namespace Sparkie.Platform.Windows.Bluetooth;

/// <summary>Listens for Bluetooth LE advertisements and reports named devices, at most once a second each.</summary>
internal sealed class WinRtBleScanner : IBleScanner
{
    private static readonly TimeSpan ReportInterval = TimeSpan.FromSeconds(1);

    private readonly BluetoothLEAdvertisementWatcher _watcher = new() { ScanningMode = BluetoothLEScanningMode.Active };
    private readonly Dictionary<ulong, Seen> _seen = [];
    private readonly Lock _gate = new();
    private bool _disposed;

    public WinRtBleScanner()
    {
        _watcher.Received += OnReceived;
        _watcher.Stopped += OnStopped;
    }

    public event Action<BleAdvertisement>? Found;

    public event Action<string>? Stopped;

    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _seen.Clear();
            if (_watcher.Status == BluetoothLEAdvertisementWatcherStatus.Started)
            {
                return;
            }

            _watcher.Start();
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (_watcher.Status is BluetoothLEAdvertisementWatcherStatus.Started or BluetoothLEAdvertisementWatcherStatus.Created)
            {
                try
                {
                    _watcher.Stop();
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
                {
                }
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _watcher.Received -= OnReceived;
            _watcher.Stopped -= OnStopped;
            try
            {
                _watcher.Stop();
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
            }
        }
    }

    private void OnReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
    {
        var name = args.Advertisement.LocalName ?? string.Empty;
        var hasGoveeService = args.Advertisement.ServiceUuids.Contains(GoveeBle.ServiceUuid);
        BleAdvertisement? report = null;
        lock (_gate)
        {
            if (!_seen.TryGetValue(args.BluetoothAddress, out var seen))
            {
                seen = new Seen();
                _seen[args.BluetoothAddress] = seen;
            }

            // Names usually arrive in scan responses; remember them for the advertisements without one.
            var nameChanged = name.Length > 0 && !string.Equals(name, seen.Name, StringComparison.Ordinal);
            if (nameChanged)
            {
                seen.Name = name;
            }

            seen.HasGoveeService |= hasGoveeService;
            var now = DateTime.UtcNow;
            if ((seen.Name.Length > 0 || seen.HasGoveeService) && (nameChanged || now - seen.LastReport >= ReportInterval))
            {
                seen.LastReport = now;
                var sku = ModelCatalog.ExtractSku(seen.Name);
                report = new BleAdvertisement(
                    BleAddress.Format(args.BluetoothAddress),
                    seen.Name.Length > 0 ? seen.Name : "(unnamed)",
                    args.RawSignalStrengthInDBm,
                    sku,
                    seen.HasGoveeService || ModelCatalog.LooksLikeGoveeName(seen.Name));
            }
        }

        if (report is not null)
        {
            Found?.Invoke(report);
        }
    }

    private void OnStopped(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementWatcherStoppedEventArgs args)
    {
        Stopped?.Invoke(args.Error switch
        {
            BluetoothError.Success => string.Empty,
            BluetoothError.RadioNotAvailable => "Bluetooth is turned off or the adapter is unavailable.",
            BluetoothError.ResourceInUse => "The Bluetooth adapter is busy; try again in a moment.",
            BluetoothError.DisabledByPolicy => "Bluetooth is disabled by a system policy.",
            BluetoothError.DisabledByUser => "Bluetooth access is turned off in Windows privacy settings.",
            BluetoothError.NotSupported => "This Bluetooth adapter doesn't support Bluetooth LE scanning.",
            _ => $"Bluetooth scanning stopped ({args.Error}).",
        });
    }

    private sealed class Seen
    {
        public string Name { get; set; } = string.Empty;

        public bool HasGoveeService { get; set; }

        public DateTime LastReport { get; set; } = DateTime.MinValue;
    }
}
