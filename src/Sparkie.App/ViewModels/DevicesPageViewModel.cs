using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sparkie.Core.Ble;
using Sparkie.Core.Devices;
using Sparkie.Core.Layout;
using Sparkie.Core.Protocol;

namespace Sparkie.App.ViewModels;

/// <summary>The Lights page: configured lights, discovery and the selected light's settings and tests.</summary>
public sealed partial class DevicesPageViewModel : ObservableObject
{
    private static readonly TimeSpan DiscoveryDuration = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ScanInterval = TimeSpan.FromSeconds(2.5);

    private readonly MainViewModel _main;
    private readonly Dictionary<string, DiscoveredDeviceViewModel> _found = [];
    private DeviceViewModel? _selectedDevice;
    private bool _isDiscovering;
    private bool _showDiscovery;
    private bool _showAllBluetooth;
    private string _discoveryStatus = string.Empty;
    private string? _bluetoothProblem;
    private CancellationTokenSource? _discovery;

    public DevicesPageViewModel(MainViewModel main)
    {
        _main = main;
        _selectedDevice = main.Devices.FirstOrDefault();
        Editor = _selectedDevice is null ? null : new DeviceEditorViewModel(this, _selectedDevice);
        main.Host.Lan.DeviceDiscovered += info => Dispatcher.UIThread.Post(() => OnLanDevice(info));
        main.Devices.CollectionChanged += (_, _) =>
        {
            RefreshAdded();
            OnPropertyChanged(nameof(HasDevices));
            OnPropertyChanged(nameof(HasNoDevices));
        };
    }

    public MainViewModel Main => _main;

    public ObservableCollection<DeviceViewModel> Devices => _main.Devices;

    public ObservableCollection<DiscoveredDeviceViewModel> Discovered { get; } = [];

    public bool HasDevices => Devices.Count > 0;

    public bool HasNoDevices => Devices.Count == 0;

    public DeviceViewModel? SelectedDevice
    {
        get => _selectedDevice;
        set
        {
            if (SetProperty(ref _selectedDevice, value))
            {
                Editor = value is null ? null : new DeviceEditorViewModel(this, value);
                OnPropertyChanged(nameof(Editor));
                OnPropertyChanged(nameof(HasSelection));
            }
        }
    }

    public bool HasSelection => SelectedDevice is not null;

    /// <summary>The editor for the selected light (null when nothing is selected, so the editor's bindings never see a null light).</summary>
    public DeviceEditorViewModel? Editor { get; private set; }

    public bool IsDiscovering
    {
        get => _isDiscovering;
        private set => SetProperty(ref _isDiscovering, value);
    }

    public bool ShowDiscovery
    {
        get => _showDiscovery;
        set => SetProperty(ref _showDiscovery, value);
    }

    public bool ShowAllBluetooth
    {
        get => _showAllBluetooth;
        set
        {
            if (SetProperty(ref _showAllBluetooth, value))
            {
                RebuildDiscovered();
            }
        }
    }

    public string DiscoveryStatus
    {
        get => _discoveryStatus;
        private set => SetProperty(ref _discoveryStatus, value);
    }

    public string? BluetoothProblem
    {
        get => _bluetoothProblem;
        private set
        {
            if (SetProperty(ref _bluetoothProblem, value))
            {
                OnPropertyChanged(nameof(HasBluetoothProblem));
            }
        }
    }

    public bool HasBluetoothProblem => !string.IsNullOrEmpty(BluetoothProblem);

    public string? LanProblem => _main.Host.LanProblem;

    public bool HasLanProblem => !string.IsNullOrEmpty(LanProblem);

    [RelayCommand]
    private async Task FindLightsAsync()
    {
        ShowDiscovery = true;
        if (IsDiscovering)
        {
            return;
        }

        IsDiscovering = true;
        DiscoveryStatus = "Searching your network and Bluetooth for Govee lights...";
        using var cts = new CancellationTokenSource(DiscoveryDuration);
        _discovery = cts;
        foreach (var known in _main.Host.Lan.KnownDevices)
        {
            OnLanDevice(known);
        }

        IBleScanner? scanner = null;
        var bluetooth = _main.Host.Platform.Bluetooth;
        if (bluetooth is null)
        {
            BluetoothProblem = "Bluetooth lights can only be found and controlled by the Windows version of Sparkie.";
        }
        else
        {
            BluetoothProblem = await bluetooth.CheckAvailabilityAsync();
            if (BluetoothProblem is null)
            {
                scanner = bluetooth.CreateScanner();
                scanner.Found += OnBleFoundBackground;
                scanner.Stopped += OnBleStoppedBackground;
                try
                {
                    scanner.Start();
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
                {
                    BluetoothProblem = $"Bluetooth scanning failed: {ex.Message}";
                }
            }
        }

        try
        {
            while (!cts.IsCancellationRequested)
            {
                if (_main.Host.LanProblem is null)
                {
                    _main.Host.Lan.Scan();
                }

                await Task.Delay(ScanInterval, cts.Token);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (scanner is not null)
            {
                scanner.Found -= OnBleFoundBackground;
                scanner.Stopped -= OnBleStoppedBackground;
                scanner.Stop();
                scanner.Dispose();
            }

            _discovery = null;
            IsDiscovering = false;
            DiscoveryStatus = Discovered.Count switch
            {
                0 => "No lights found. For Wi-Fi lights, turn on LAN Control in the Govee Home app (light settings) and let Sparkie " +
                     "through Windows Firewall on this network type. Bluetooth lights must be powered, nearby, and not connected " +
                     "to the Govee app on a phone.",
                1 => "Found 1 light.",
                var n => $"Found {n} lights.",
            };
        }
    }

    [RelayCommand]
    private void StopDiscovery() => _discovery?.Cancel();

    [RelayCommand]
    private void CloseDiscovery()
    {
        _discovery?.Cancel();
        ShowDiscovery = false;
    }

    [RelayCommand]
    private void AddDiscovered(DiscoveredDeviceViewModel? found)
    {
        if (found is null || found.IsAdded)
        {
            return;
        }

        var device = new DeviceConfig
        {
            Name = found.Title,
            Sku = found.Sku ?? string.Empty,
            Transport = found.Transport,
            Address = found.Address,
            LanDeviceId = found.DeviceId,
        };
        ModelCatalog.ApplyDefaults(device);
        device.Runs = [LayoutBuilder.EdgeRun(EdgePreset.FullScreen, device.SegmentCount)];
        SelectedDevice = _main.AddDevice(device);
        found.IsAdded = true;
    }

    [RelayCommand]
    private void AddManually()
    {
        var device = new DeviceConfig { Name = $"Light {Devices.Count + 1}" };
        device.Runs = [LayoutBuilder.EdgeRun(EdgePreset.FullScreen, device.SegmentCount)];
        SelectedDevice = _main.AddDevice(device);
    }

    [RelayCommand]
    private async Task RemoveSelectedAsync()
    {
        if (SelectedDevice is not { } device)
        {
            return;
        }

        var index = Devices.IndexOf(device);
        await _main.RemoveDeviceAsync(device);
        SelectedDevice = Devices.Count == 0 ? null : Devices[Math.Clamp(index, 0, Devices.Count - 1)];
    }

    [RelayCommand]
    private Task TestAsync(string? pattern)
    {
        if (SelectedDevice is not { } device)
        {
            return Task.CompletedTask;
        }

        var parsed = Enum.TryParse<TestPattern>(pattern, out var value) ? value : TestPattern.Off;
        return _main.RunTestAsync(device, parsed);
    }

    [RelayCommand]
    private void ApplyModelDefaults()
    {
        if (SelectedDevice is not { } device)
        {
            return;
        }

        var before = device.Model.SegmentCount;
        ModelCatalog.ApplyDefaults(device.Model);
        if (device.Model.SegmentCount != before && device.Model.Runs.Count == 1 && device.Model.Runs[0].Count == before)
        {
            device.Model.Runs[0].Count = device.Model.SegmentCount;
        }

        device.Refresh();
        _main.NotifyDeviceChanged(device);
    }

    [RelayCommand]
    private void EditLayout()
    {
        _main.LayoutPage.SelectedDevice = SelectedDevice;
        _main.CurrentPage = AppPage.Layout;
    }

    internal void OnLanDevice(LanDeviceInfo info)
    {
        // Wi-Fi lights are listed by device id, so one the router moves shows up once, at its new address.
        var address = info.Address.ToString();
        var found = GetOrAdd(TransportKind.Lan, string.IsNullOrWhiteSpace(info.DeviceId) ? address : info.DeviceId, address);
        found.Address = address;
        found.DeviceId = info.DeviceId;
        found.Sku = string.IsNullOrWhiteSpace(info.Sku) ? found.Sku : info.Sku;
        found.Name = string.IsNullOrWhiteSpace(found.Name) ? $"Govee {info.Sku}" : found.Name;
        RebuildDiscovered();
    }

    internal void OnBleFound(BleAdvertisement advertisement)
    {
        var address = BleAddress.Normalize(advertisement.Address);
        var found = GetOrAdd(TransportKind.Ble, address, address);
        found.Name = advertisement.Name;
        found.Sku = advertisement.Sku ?? found.Sku;
        found.Rssi = advertisement.Rssi;
        found.LooksLikeGovee = advertisement.LooksLikeGovee;
        RebuildDiscovered();
    }

    private void OnBleFoundBackground(BleAdvertisement advertisement) =>
        Dispatcher.UIThread.Post(() => OnBleFound(advertisement));

    private void OnBleStoppedBackground(string reason)
    {
        if (!string.IsNullOrEmpty(reason))
        {
            Dispatcher.UIThread.Post(() => BluetoothProblem = reason);
        }
    }

    private DiscoveredDeviceViewModel GetOrAdd(TransportKind transport, string id, string address)
    {
        var key = $"{transport}:{id}";
        if (!_found.TryGetValue(key, out var found))
        {
            found = new DiscoveredDeviceViewModel(transport, address, AddDiscovered);
            _found[key] = found;
        }

        return found;
    }

    private void RebuildDiscovered()
    {
        var visible = _found.Values
            .Where(f => f.Transport == TransportKind.Lan || ShowAllBluetooth || f.LooksLikeGovee)
            .OrderBy(f => f.Transport)
            .ThenByDescending(f => f.Rssi ?? 0)
            .ThenBy(f => f.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Update in place so the list doesn't flicker while advertisements stream in.
        for (var i = Discovered.Count - 1; i >= 0; i--)
        {
            if (!visible.Contains(Discovered[i]))
            {
                Discovered.RemoveAt(i);
            }
        }

        for (var i = 0; i < visible.Count; i++)
        {
            var current = Discovered.IndexOf(visible[i]);
            if (current < 0)
            {
                Discovered.Insert(i, visible[i]);
            }
            else if (current != i)
            {
                Discovered.Move(current, i);
            }
        }

        RefreshAdded();
    }

    private void RefreshAdded()
    {
        foreach (var found in _found.Values)
        {
            found.IsAdded = Devices.Any(d =>
                d.Model.Transport == found.Transport &&
                (string.Equals(BleAddress.Normalize(d.Model.Address), BleAddress.Normalize(found.Address), StringComparison.OrdinalIgnoreCase) ||
                 (found.DeviceId.Length > 0 && string.Equals(d.Model.LanDeviceId, found.DeviceId, StringComparison.OrdinalIgnoreCase))));
        }
    }
}

/// <summary>Pairs the selected light with the page's commands for the editor panel.</summary>
public sealed class DeviceEditorViewModel(DevicesPageViewModel page, DeviceViewModel device)
{
    public DevicesPageViewModel Page { get; } = page;

    public DeviceViewModel Device { get; } = device;
}
