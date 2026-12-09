using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sparkie.Core.Ble;
using Sparkie.Core.Cloud;
using Sparkie.Core.Color;
using Sparkie.Core.Devices;
using Sparkie.Core.Layout;
using Sparkie.Core.Protocol;

namespace Sparkie.App.ViewModels;

/// <summary>The Lights page: configured lights, discovery and the selected light's settings and tests.</summary>
public sealed partial class DevicesPageViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan DiscoveryDuration = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ScanInterval = TimeSpan.FromSeconds(2.5);
    private static readonly TimeSpan BleRebuildInterval = TimeSpan.FromMilliseconds(200);

    private readonly MainViewModel _main;
    private readonly Dictionary<string, DiscoveredDeviceViewModel> _found = [];
    private readonly ConcurrentQueue<BleAdvertisement> _pendingBle = new();
    private readonly DispatcherTimer _bleFlushTimer;
    private readonly Action<LanDeviceInfo> _lanDeviceDiscovered;
    private readonly NotifyCollectionChangedEventHandler _devicesChanged;
    private int _bleFlushScheduled;
    private bool _disposed;
    private DeviceViewModel? _selectedDevice;
    private GuidedCalibrationViewModel? _calibration;
    private bool _isDiscovering;
    private bool _showDiscovery;
    private bool _showAllBluetooth;
    private string _discoveryStatus = string.Empty;
    private string? _bluetoothProblem;
    private CancellationTokenSource? _discovery;
    private string _apiKey = string.Empty;
    private string _namesStatus = string.Empty;
    private bool _isNamesError;
    private bool _showNameImport;
    private bool _isFetchingNames;
    private DevicePhysicalLayout? _selectedDeviceLayout;
    private int[] _selectedDeviceVisualToHardware = [];

    public DevicesPageViewModel(MainViewModel main)
    {
        _main = main;
        _selectedDevice = main.Devices.FirstOrDefault();
        Editor = _selectedDevice is null ? null : new DeviceEditorViewModel(this, _selectedDevice);
        _bleFlushTimer = new DispatcherTimer { Interval = BleRebuildInterval };
        _bleFlushTimer.Tick += OnBleFlushTick;

        _lanDeviceDiscovered = info => Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
            {
                OnLanDevice(info);
            }
        });
        _devicesChanged = (_, _) =>
        {
            RefreshAdded();
            OnPropertyChanged(nameof(HasDevices));
            OnPropertyChanged(nameof(HasNoDevices));
        };
        main.Host.Lan.DeviceDiscovered += _lanDeviceDiscovered;
        main.Devices.CollectionChanged += _devicesChanged;
        main.VisualColorsChanged += OnVisualColorsChanged;
        RefreshSelectedGeometry();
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
                if (Calibration is not null && Calibration.Device != value)
                {
                    _ = CloseCalibrationAsync();
                }

                Editor = value is null ? null : new DeviceEditorViewModel(this, value);
                OnPropertyChanged(nameof(Editor));
                OnPropertyChanged(nameof(HasSelection));
                OnPropertyChanged(nameof(SelectedDeviceVisualColors));
                RefreshSelectedGeometry();
            }
        }
    }

    public DevicePhysicalLayout? SelectedDeviceLayout
    {
        get => _selectedDeviceLayout;
        private set => SetProperty(ref _selectedDeviceLayout, value);
    }

    public int[] SelectedDeviceVisualToHardware
    {
        get => _selectedDeviceVisualToHardware;
        private set => SetProperty(ref _selectedDeviceVisualToHardware, value);
    }

    public IReadOnlyList<Rgb>? SelectedDeviceVisualColors => _main.GetVisualColors(SelectedDevice?.Id);

    public bool HasSelection => SelectedDevice is not null;

    /// <summary>The editor for the selected light (null when nothing is selected, so the editor's bindings never see a null light).</summary>
    public DeviceEditorViewModel? Editor { get; private set; }

    /// <summary>Active guided colour calibration session for the selected light, or null when closed.</summary>
    public GuidedCalibrationViewModel? Calibration
    {
        get => _calibration;
        private set
        {
            if (SetProperty(ref _calibration, value))
            {
                OnPropertyChanged(nameof(IsCalibrating));
            }
        }
    }

    public bool IsCalibrating => Calibration is not null;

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

    /// <summary>A Govee API key, pasted to read the names from the Govee Home app. Never saved.</summary>
    public string ApiKey
    {
        get => _apiKey;
        set => SetProperty(ref _apiKey, value ?? string.Empty);
    }

    public bool ShowNameImport
    {
        get => _showNameImport;
        set
        {
            if (SetProperty(ref _showNameImport, value))
            {
                OnPropertyChanged(nameof(NamesButtonText));
            }
        }
    }

    public bool IsFetchingNames
    {
        get => _isFetchingNames;
        private set => SetProperty(ref _isFetchingNames, value);
    }

    public string NamesStatus
    {
        get => _namesStatus;
        private set
        {
            if (SetProperty(ref _namesStatus, value))
            {
                OnPropertyChanged(nameof(HasNamesStatus));
            }
        }
    }

    public bool IsNamesError
    {
        get => _isNamesError;
        private set => SetProperty(ref _isNamesError, value);
    }

    public bool HasNamesStatus => NamesStatus.Length > 0;

    public string NamesSummary => _main.Host.Config.GoveeNames.Count switch
    {
        0 => "Bluetooth lights only give model codes. Sparkie can show the names you gave them in the Govee Home app instead.",
        1 => "Using 1 name from the Govee Home app.",
        var n => $"Using {n} names from the Govee Home app.",
    };

    public string NamesButtonText => ShowNameImport ? "Hide" : _main.Host.Config.GoveeNames.Count == 0 ? "Get names" : "Update";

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
            if (BluetoothProblem is null && !cts.IsCancellationRequested)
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

            FlushPendingBle();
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
    private void ToggleNameImport() => ShowNameImport = !ShowNameImport;

    /// <summary>Reads the lights' names from the Govee Home app with the pasted key, which is then forgotten.</summary>
    [RelayCommand]
    private async Task GetNamesAsync()
    {
        if (IsFetchingNames)
        {
            return;
        }

        IsFetchingNames = true;
        IsNamesError = false;
        NamesStatus = "Asking Govee for your lights' names...";
        try
        {
            var names = await _main.Host.Cloud.GetNamesAsync(ApiKey);
            ApiKey = string.Empty;
            var result = _main.ApplyGoveeNames(names);
            RebuildDiscovered();
            IsNamesError = false;
            NamesStatus = Describe(names.Count, result);
            ShowNameImport = false;
            OnPropertyChanged(nameof(NamesSummary));
            OnPropertyChanged(nameof(NamesButtonText));
        }
        catch (GoveeCloudException ex)
        {
            IsNamesError = true;
            NamesStatus = ex.Message;
        }
        finally
        {
            IsFetchingNames = false;
        }
    }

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
    private async Task StartCalibrationAsync()
    {
        if (SelectedDevice is not { } device)
        {
            return;
        }

        if (Calibration is not null && Calibration.Device == device)
        {
            return;
        }

        var session = new GuidedCalibrationViewModel(_main, device, CloseCalibrationAsync);
        Calibration = session;
        await session.StartAsync();
    }

    public async Task CloseCalibrationAsync()
    {
        if (Calibration is null)
        {
            return;
        }

        Calibration = null;
        await _main.StopCalibrationAsync();
    }

    [RelayCommand]
    private void EditLayout()
    {
        _main.LayoutPage.SelectedDevice = SelectedDevice;
        _main.CurrentPage = AppPage.Layout;
    }

    [RelayCommand]
    private async Task CalibrateSegmentsAsync()
    {
        if (SelectedDevice is null)
        {
            return;
        }

        _main.LayoutPage.SelectedDevice = SelectedDevice;
        _main.CurrentPage = AppPage.Layout;
        await _main.LayoutPage.StartSegmentCalibrationCommand.ExecuteAsync(null);
    }

    internal void OnDeviceModelChanged(DeviceViewModel device)
    {
        if (device == SelectedDevice)
        {
            RefreshSelectedGeometry();
        }
    }

    private void OnVisualColorsChanged() => OnPropertyChanged(nameof(SelectedDeviceVisualColors));

    private void RefreshSelectedGeometry()
    {
        if (SelectedDevice is not { } device)
        {
            SelectedDeviceLayout = null;
            SelectedDeviceVisualToHardware = [];
            return;
        }

        var layout = DeviceGeometryBuilder.Build(device.Model);
        SelectedDeviceLayout = layout;
        SelectedDeviceVisualToHardware = device.Model.Calibration.ResolveVisualToHardware(layout);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _discovery?.Cancel();
        _bleFlushTimer.Stop();
        _bleFlushTimer.Tick -= OnBleFlushTick;
        _main.Host.Lan.DeviceDiscovered -= _lanDeviceDiscovered;
        _main.Devices.CollectionChanged -= _devicesChanged;
        _main.VisualColorsChanged -= OnVisualColorsChanged;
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
        if (ApplyBleAdvertisement(advertisement))
        {
            RebuildDiscovered();
        }
    }

    private bool ApplyBleAdvertisement(BleAdvertisement advertisement)
    {
        var address = BleAddress.Normalize(advertisement.Address);
        var key = $"{TransportKind.Ble}:{address}";
        var isNew = !_found.ContainsKey(key);
        var found = GetOrAdd(TransportKind.Ble, address, address);
        var nameChanged = !string.Equals(found.Name, advertisement.Name, StringComparison.Ordinal);
        var skuChanged = advertisement.Sku is not null && !string.Equals(found.Sku, advertisement.Sku, StringComparison.OrdinalIgnoreCase);
        var goveeChanged = found.LooksLikeGovee != advertisement.LooksLikeGovee;
        found.Name = advertisement.Name;
        found.Sku = advertisement.Sku ?? found.Sku;
        found.Rssi = advertisement.Rssi;
        found.LooksLikeGovee = advertisement.LooksLikeGovee;
        return (ShowAllBluetooth || found.LooksLikeGovee) && (isNew || nameChanged || skuChanged || goveeChanged);
    }

    private void OnBleFoundBackground(BleAdvertisement advertisement)
    {
        if (_disposed)
        {
            return;
        }

        _pendingBle.Enqueue(advertisement);
        if (Interlocked.Exchange(ref _bleFlushScheduled, 1) == 0)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed && !_bleFlushTimer.IsEnabled)
                {
                    _bleFlushTimer.Start();
                }
            });
        }
    }

    private void OnBleFlushTick(object? sender, EventArgs e)
    {
        _bleFlushTimer.Stop();
        FlushPendingBle();
    }

    private void FlushPendingBle()
    {
        Interlocked.Exchange(ref _bleFlushScheduled, 0);
        if (_disposed)
        {
            return;
        }

        var needsRebuild = false;
        while (_pendingBle.TryDequeue(out var advertisement))
        {
            if (ApplyBleAdvertisement(advertisement))
            {
                needsRebuild = true;
            }
        }

        if (needsRebuild)
        {
            RebuildDiscovered();
        }
    }

    private void OnBleStoppedBackground(string reason)
    {
        if (!string.IsNullOrEmpty(reason))
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed)
                {
                    BluetoothProblem = reason;
                }
            });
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
        ApplyNames();
        var visible = _found.Values
            .Where(f => f.Transport == TransportKind.Lan || ShowAllBluetooth || f.LooksLikeGovee)
            .OrderBy(f => f.Transport == TransportKind.Lan ? 0 : 1)
            .ThenByDescending(f => f.SortRssi is short r ? (int)r : int.MinValue)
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

    /// <summary>
    /// Names each found light from the Govee Home app when it can, and adds a short id to lights that would otherwise
    /// look the same ("Smart LED Bulb (E14F)").
    /// </summary>
    private void ApplyNames()
    {
        var found = _found.Values.ToList();
        var names = _main.Host.Config.GoveeNames;
        var matched = names.Count == 0 ? null : GoveeNameMatcher.Match(names, found.Select(Identity).ToList());
        for (var i = 0; i < found.Count; i++)
        {
            found[i].GoveeName = matched?[i];
        }

        foreach (var same in found.GroupBy(f => f.BaseTitle, StringComparer.OrdinalIgnoreCase))
        {
            var several = same.Skip(1).Any();
            foreach (var light in same)
            {
                light.ShowShortId = several;
            }
        }
    }

    private static LightIdentity Identity(DiscoveredDeviceViewModel found) => found.Transport == TransportKind.Lan
        ? new LightIdentity(found.DeviceId, null, found.Sku)
        : new LightIdentity(null, found.Address, found.Sku, found.Name);

    private string Describe(int count, GoveeNameResult result)
    {
        if (count == 0)
        {
            return "Govee listed no named lights for this key. Lights that only have Bluetooth are often missing from " +
                "Govee's list: type their names under Name.";
        }

        var text = new StringBuilder($"Read {Count(count, "name")} from the Govee Home app.");
        if (result.Renamed > 0)
        {
            text.Append($" Renamed {Count(result.Renamed, "light")}.");
        }

        if (result.Kept > 0)
        {
            text.Append(result.Kept == 1 ? " 1 light you named here kept its name." : $" {result.Kept} lights you named here kept their names.");
        }

        var unnamed = result.Unmatched + _found.Values.Count(f => f.GoveeName is null && f.LooksLikeGovee && !f.IsAdded);
        if (unnamed > 0)
        {
            text.Append(unnamed == 1
                ? " 1 light isn't in Govee's list (often a light that only has Bluetooth): type its name under Name."
                : $" {unnamed} lights aren't in Govee's list (often lights that only have Bluetooth): type their names under Name.");
        }

        return text.ToString();
    }

    private static string Count(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";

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
