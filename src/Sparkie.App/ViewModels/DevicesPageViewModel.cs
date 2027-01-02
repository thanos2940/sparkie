using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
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

    /// <summary>How long Identify blinks a light before it stops by itself.</summary>
    internal static readonly TimeSpan IdentifyDuration = TimeSpan.FromSeconds(3);

    /// <summary>Maximum number of non-Govee BLE devices retained in discovery memory.</summary>
    internal const int MaxNonGoveeBleEntries = 200;

    private const int BulkResetThreshold = 16;

    /// <summary>How long the undo banner stays visible after removing a light.</summary>
    internal static readonly TimeSpan UndoWindow = TimeSpan.FromSeconds(10);

    /// <summary>Detail tab indexes for <see cref="SelectedDetailTab"/>.</summary>
    public const int OverviewTab = 0;
    public const int ConnectionTab = 1;
    public const int ColourTab = 2;

    private readonly MainViewModel _main;
    private readonly Dictionary<string, DiscoveredDeviceViewModel> _found = [];
    private readonly LinkedList<string> _nonGoveeBleOrder = new();
    private readonly Dictionary<string, LinkedListNode<string>> _nonGoveeBleNodes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<DeviceViewModel>> _configuredBleByAddress = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _configuredLanIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, LanIpBucket> _configuredLanFallbackByIp = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, LanIpBucket> _configuredLanAllByIp = new(StringComparer.OrdinalIgnoreCase);
    private readonly DiscoveryCollection _discovered = new();
    private readonly ConcurrentQueue<BleAdvertisement> _pendingBle = new();
    private readonly DispatcherTimer _bleFlushTimer;
    private readonly DispatcherTimer _identifyTimer;
    private readonly DispatcherTimer _undoTimer;
    private readonly Action<LanDeviceInfo> _lanDeviceDiscovered;
    private readonly NotifyCollectionChangedEventHandler _devicesChanged;
    private int _bleFlushScheduled;
    private bool _disposed;
    private CancellationTokenSource? _discovery;
    private string _apiKey = string.Empty;
    private int _selectedDetailTab;
    private DeviceViewModel? _identifyDevice;
    private DeviceConfig? _removedDevice;
    private int _removedDeviceIndex;
    private string _searchQuery = string.Empty;
    private DeviceViewModel? _selectedDevice;
    private DeviceViewModel? _pinnedEditedDevice;
    private bool _updatingProjection;

    public DevicesPageViewModel(MainViewModel main)
    {
        _main = main;
        SelectedDeviceVisualToHardware = [];
        SelectedDeviceExcludedSegments = [];
        RoomSuggestions = [];
        RemovedDeviceBannerText = string.Empty;
        FilterClearedNoticeText = string.Empty;
        DiscoveryStatus = string.Empty;
        NamesStatus = string.Empty;
        _bleFlushTimer = new DispatcherTimer { Interval = BleRebuildInterval };
        _bleFlushTimer.Tick += OnBleFlushTick;
        _identifyTimer = new DispatcherTimer { Interval = IdentifyDuration };
        _identifyTimer.Tick += OnIdentifyTick;
        _undoTimer = new DispatcherTimer { Interval = UndoWindow };
        _undoTimer.Tick += OnUndoTimerTick;

        _lanDeviceDiscovered = info => Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
            {
                OnLanDevice(info);
            }
        });
        _devicesChanged = (_, _) =>
        {
            RebuildConfiguredDeviceIndex();
            RefreshAdded();
            RefreshProjection();
            OnPropertyChanged(nameof(HasDevices));
            OnPropertyChanged(nameof(HasNoDevices));
            OnPropertyChanged(nameof(ShowEmptyState));
            OnPropertyChanged(nameof(ShowEditor));
            OnPropertyChanged(nameof(ShowSelectPrompt));
            OnPropertyChanged(nameof(ShowGoveeNamesButton));
            OnPropertyChanged(nameof(LightsCountSummary));
        };
        main.Host.Lan.DeviceDiscovered += _lanDeviceDiscovered;
        main.Devices.CollectionChanged += _devicesChanged;
        main.VisualColorsChanged += OnVisualColorsChanged;
        main.PropertyChanged += OnMainPropertyChanged;
        RebuildConfiguredDeviceIndex();
        RefreshProjection();
        SelectedDevice = main.Devices.FirstOrDefault();
        RefreshSelectedGeometry();
    }

    private void OnMainPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.TestingDevice)
            or nameof(MainViewModel.ActiveTestPattern)
            or nameof(MainViewModel.TestDescription))
        {
            NotifySelectedTestState();
        }
    }

    private void NotifySelectedTestState()
    {
        OnPropertyChanged(nameof(SelectedTestDescription));
        OnPropertyChanged(nameof(SelectedActiveTestPattern));
        OnPropertyChanged(nameof(IsSelectedDeviceTesting));
        OnPropertyChanged(nameof(IsRedTestActive));
        OnPropertyChanged(nameof(IsGreenTestActive));
        OnPropertyChanged(nameof(IsBlueTestActive));
        OnPropertyChanged(nameof(IsWhiteTestActive));
        OnPropertyChanged(nameof(IsRainbowTestActive));
        OnPropertyChanged(nameof(IsSegmentWalkTestActive));
        OnPropertyChanged(nameof(IsIdentifyTestActive));
    }

    /// <summary>What the running test shows, but only when it runs on the selected light (another light's test is
    /// not described under this light's test buttons, and the segment counter shows its own status inside its card).</summary>
    public string? SelectedTestDescription =>
        SelectedDevice is { } device && _main.TestingDevice == device && !OwnsStaticFrame(device)
            ? _main.TestDescription
            : null;

    /// <summary>The test pattern currently running on <see cref="SelectedDevice"/>, or null when idle or on another light.</summary>
    public TestPattern? SelectedActiveTestPattern =>
        SelectedDevice is { } device && _main.TestingDevice == device ? _main.ActiveTestPattern : null;

    public bool IsSelectedDeviceTesting => SelectedActiveTestPattern is not null;

    public bool IsRedTestActive => SelectedActiveTestPattern == TestPattern.Red;

    public bool IsGreenTestActive => SelectedActiveTestPattern == TestPattern.Green;

    public bool IsBlueTestActive => SelectedActiveTestPattern == TestPattern.Blue;

    public bool IsWhiteTestActive => SelectedActiveTestPattern == TestPattern.White;

    public bool IsRainbowTestActive => SelectedActiveTestPattern == TestPattern.Rainbow;

    public bool IsSegmentWalkTestActive => SelectedActiveTestPattern == TestPattern.SegmentWalk;

    public bool IsIdentifyTestActive => SelectedActiveTestPattern == TestPattern.Identify;

    public MainViewModel Main => _main;

    public ObservableCollection<DeviceViewModel> Devices => _main.Devices;

    /// <summary>Visible lights when no light has a room tag (flat list).</summary>
    public ObservableCollection<DeviceViewModel> FilteredDevices { get; } = [];

    /// <summary>Visible room groups when at least one light has a room tag.</summary>
    public ObservableCollection<DeviceRoomGroupViewModel> FilteredRoomGroups { get; } = [];

    public ObservableCollection<DiscoveredDeviceViewModel> Discovered => _discovered;

    internal int FoundCount => _found.Count;

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (SetProperty(ref _searchQuery, value ?? string.Empty))
            {
                _pinnedEditedDevice = null;
                FilterClearedNoticeText = string.Empty;
                OnPropertyChanged(nameof(HasSearchQuery));
                RefreshProjection();
            }
        }
    }

    public bool HasSearchQuery => !string.IsNullOrWhiteSpace(_searchQuery);

    /// <summary>True while a notice explains that the search filter was cleared to show a light.</summary>
    public bool HasFilterClearedNotice => !string.IsNullOrEmpty(FilterClearedNoticeText);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFilterClearedNotice))]
    public partial string FilterClearedNoticeText { get; private set; }

    [RelayCommand]
    private void DismissFilterClearedNotice() => FilterClearedNoticeText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowFlatList))]
    public partial bool ShowRoomGroups { get; private set; }

    public bool HasFilteredDevices => FilteredDevices.Count > 0 || FilteredRoomGroups.Count > 0;

    public bool ShowFlatList => HasFilteredDevices && !ShowRoomGroups;

    public bool ShowNoMatches => HasDevices && !HasFilteredDevices;

    /// <summary>Distinct existing room names across configured lights for autocomplete suggestions.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<string> RoomSuggestions { get; private set; }

    public bool CanMoveSelectedUp => GetReorderTargetIndex(SelectedDevice, -1) >= 0;

    public bool CanMoveSelectedDown => GetReorderTargetIndex(SelectedDevice, +1) >= 0;

    [RelayCommand]
    private void ClearSearch() => SearchQuery = string.Empty;

    [RelayCommand(CanExecute = nameof(CanMoveSelectedUp))]
    private void MoveSelectedUp()
    {
        if (SelectedDevice is { } device && GetReorderTargetIndex(device, -1) is >= 0 and var target)
        {
            _main.MoveDevice(device, target);
        }
    }

    [RelayCommand(CanExecute = nameof(CanMoveSelectedDown))]
    private void MoveSelectedDown()
    {
        if (SelectedDevice is { } device && GetReorderTargetIndex(device, +1) is >= 0 and var target)
        {
            _main.MoveDevice(device, target);
        }
    }

    [RelayCommand]
    private void SelectDevice(DeviceViewModel? device)
    {
        if (device is not null)
        {
            SelectedDevice = device;
        }
    }

    public bool HasDevices => Devices.Count > 0;

    public bool HasNoDevices => Devices.Count == 0;

    /// <summary>Shows the centered onboarding card only when no lights exist and inline discovery is closed.</summary>
    public bool ShowEmptyState => HasNoDevices && !ShowDiscovery;

    /// <summary>Shows the right-pane editor only when a light is selected and the filter has matches.</summary>
    public bool ShowEditor => HasSelection && !ShowNoMatches;

    /// <summary>Shows the right-pane "Select a light" prompt only when lights exist, none is selected, and the filter has matches.</summary>
    public bool ShowSelectPrompt => HasDevices && !HasSelection && !ShowNoMatches;

    public bool ShowGoveeNamesButton => HasDevices || ShowDiscovery;

    /// <summary>"3 lights · 1 Wi-Fi · 2 Bluetooth" under the page title.</summary>
    public string LightsCountSummary
    {
        get
        {
            var count = Devices.Count;
            if (count == 0)
            {
                return "No lights yet";
            }

            var parts = new List<string> { Count(count, "light") };
            var lan = Devices.Count(d => d.IsLan);
            var ble = Devices.Count(d => d.IsBle);
            if (lan > 0)
            {
                parts.Add($"{lan} Wi-Fi");
            }

            if (ble > 0)
            {
                parts.Add($"{ble} Bluetooth");
            }

            return string.Join(" · ", parts);
        }
    }

    /// <summary>The selected light's detail tab (0 Overview, 1 Connection, 2 Colour), kept when another light is picked.</summary>
    public int SelectedDetailTab
    {
        get => _selectedDetailTab;
        set
        {
            // A ListBox briefly reports -1 while its items are rebuilt: keep the last real tab.
            if (value < 0)
            {
                OnPropertyChanged();
                return;
            }

            var previousTab = _selectedDetailTab;
            if (SetProperty(ref _selectedDetailTab, Math.Min(value, ColourTab)))
            {
                if (previousTab == OverviewTab && _selectedDetailTab != OverviewTab)
                {
                    CommitPendingRoomDraft();
                    _ = CloseSegmentFinderAsync();
                }

                IsConfirmingRemove = false;
                if (previousTab == ColourTab && _selectedDetailTab != ColourTab)
                {
                    _ = CloseCalibrationAsync();
                }

                OnPropertyChanged(nameof(IsOverviewTab));
                OnPropertyChanged(nameof(IsConnectionTab));
                OnPropertyChanged(nameof(IsColourTab));
            }
        }
    }

    public bool IsOverviewTab => SelectedDetailTab == OverviewTab;

    public bool IsConnectionTab => SelectedDetailTab == ConnectionTab;

    public bool IsColourTab => SelectedDetailTab == ColourTab;

    public DeviceViewModel? SelectedDevice
    {
        get => _selectedDevice;
        set
        {
            if (_updatingProjection && value is null && _selectedDevice is not null)
            {
                return;
            }

            var previous = _selectedDevice;
            if (!ReferenceEquals(previous, value) && previous is not null && ReferenceEquals(Editor?.Device, previous))
            {
                CommitPendingRoomDraft();
            }

            if (SetProperty(ref _selectedDevice, value))
            {
                var releasePin = !_updatingProjection &&
                    _pinnedEditedDevice is not null &&
                    !ReferenceEquals(value, _pinnedEditedDevice);
                if (releasePin)
                {
                    _pinnedEditedDevice = null;
                }

                IsConfirmingRemove = false;
                if (previous is not null)
                {
                    previous.IsSelected = false;
                }

                if (value is not null)
                {
                    value.IsSelected = true;
                }

                if (Calibration is not null && Calibration.Device != value)
                {
                    _ = CloseCalibrationAsync();
                }

                if (SegmentFinder is not null && SegmentFinder.Device != value)
                {
                    _ = CloseSegmentFinderAsync();
                }

                Editor?.Dispose();
                Editor = value is null ? null : new DeviceEditorViewModel(this, value);
                OnPropertyChanged(nameof(Editor));
                OnPropertyChanged(nameof(HasSelection));
                OnPropertyChanged(nameof(ShowEditor));
                OnPropertyChanged(nameof(ShowSelectPrompt));
                OnPropertyChanged(nameof(RemoveConfirmMessage));
                OnPropertyChanged(nameof(SelectedDeviceVisualColors));
                OnPropertyChanged(nameof(HasSelectedDeviceVisualColors));
                NotifySelectedTestState();
                OnPropertyChanged(nameof(CanFindSegments));
                NotifyReorderState();
                RefreshSelectedGeometry();

                if (releasePin && HasSearchQuery)
                {
                    RefreshProjection();
                }
            }
        }
    }

    [ObservableProperty]
    public partial DevicePhysicalLayout? SelectedDeviceLayout { get; private set; }

    [ObservableProperty]
    public partial int[] SelectedDeviceVisualToHardware { get; private set; }

    [ObservableProperty]
    public partial IReadOnlyList<int> SelectedDeviceExcludedSegments { get; private set; }

    public IReadOnlyList<Rgb>? SelectedDeviceVisualColors => _main.GetVisualColors(SelectedDevice?.Id);

    public bool HasSelectedDeviceVisualColors => SelectedDeviceVisualColors is { Count: > 0 };

    public bool HasSelection => SelectedDevice is not null;

    /// <summary>The editor for the selected light (null when nothing is selected, so the editor's bindings never see a null light).</summary>
    public DeviceEditorViewModel? Editor { get; private set; }

    /// <summary>Active guided colour calibration session for the selected light, or null when closed.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCalibrating))]
    public partial GuidedCalibrationViewModel? Calibration { get; private set; }

    public bool IsCalibrating => Calibration is not null;

    /// <summary>The "find the number of segments" questions for the selected light, or null when closed.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFindingSegments), nameof(CanFindSegments))]
    public partial SegmentCountFinderViewModel? SegmentFinder { get; private set; }

    partial void OnSegmentFinderChanged(SegmentCountFinderViewModel? value) => NotifySelectedTestState();

    public bool IsFindingSegments => SegmentFinder is not null;

    /// <summary>The selected light colours several segments separately, so its segments can be counted.</summary>
    public bool CanFindSegments => SegmentFinder is null && SelectedDevice is { } device && SegmentCountProbe.CanProbe(device.Model);

    /// <summary>True while the segment counter drives <paramref name="device"/>.</summary>
    public bool OwnsStaticFrame(DeviceViewModel device) => SegmentFinder?.Device == device;

    /// <summary>Asks yes/no questions while lighting one segment at a time, to find how many segments the light has.</summary>
    [RelayCommand]
    private async Task FindSegmentCountAsync()
    {
        if (SelectedDevice is not { } device || !SegmentCountProbe.CanProbe(device.Model))
        {
            return;
        }

        if (SegmentFinder?.Device == device)
        {
            return;
        }

        await CloseSegmentFinderAsync();
        await CloseCalibrationAsync();

        // The Layout page's walk, identify wizard and selection highlight drive lights the same way: one at a time.
        await _main.LayoutPage.CancelSegmentCalibrationAsync();
        if (SelectedDevice != device)
        {
            return;
        }

        var finder = new SegmentCountFinderViewModel(_main, device, CloseSegmentFinderAsync);
        SegmentFinder = finder;
        await finder.StartAsync();
    }

    /// <summary>Closes the segment counter (if open) and turns its test output off.</summary>
    public async Task CloseSegmentFinderAsync()
    {
        if (SegmentFinder is not { } finder)
        {
            return;
        }

        SegmentFinder = null;
        finder.Abort();
        finder.Dispose();
        await _main.StopTestIfDeviceAsync(finder.Device);
        finder.Dispose();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DiscoveryTitle))]
    public partial bool IsDiscovering { get; private set; }

    public string DiscoveryTitle => IsDiscovering ? "Looking for nearby lights…" : "Nearby lights";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState), nameof(ShowGoveeNamesButton))]
    public partial bool ShowDiscovery { get; set; }

    [ObservableProperty]
    public partial bool ShowAllBluetooth { get; set; }

    partial void OnShowAllBluetoothChanged(bool value) => RebuildDiscovered(preferReset: true);

    [ObservableProperty]
    public partial string DiscoveryStatus { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBluetoothProblem))]
    public partial string? BluetoothProblem { get; private set; }

    public bool HasBluetoothProblem => !string.IsNullOrEmpty(BluetoothProblem);

    public string? LanProblem => _main.Host.LanProblem;

    public bool HasLanProblem => !string.IsNullOrEmpty(LanProblem);

    /// <summary>A Govee API key entered by the user. Saved in OS-protected storage when requested, never in config.json.</summary>
    public string ApiKey
    {
        get => _apiKey;
        set
        {
            if (SetProperty(ref _apiKey, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(CanFetchNames));
                OnPropertyChanged(nameof(CanSaveApiKey));
                GetNamesCommand.NotifyCanExecuteChanged();
                SaveApiKeyCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool HasSavedApiKey => _main.Host.GoveeApiKey is not null;

    public bool CanSaveApiKey => !IsFetchingNames && !string.IsNullOrWhiteSpace(ApiKey);

    public string SavedApiKeyCaption => HasSavedApiKey
        ? "Your API key is saved and encrypted for your Windows account. Paste a new one to replace it, or clear it."
        : "In Govee Home, open Profile, Settings, Apply for API Key. Read names uses it once; save it to play Device scenes too.";

    internal void OnGoveeApiKeyChanged()
    {
        OnPropertyChanged(nameof(HasSavedApiKey));
        OnPropertyChanged(nameof(SavedApiKeyCaption));
        OnPropertyChanged(nameof(CanFetchNames));
        GetNamesCommand.NotifyCanExecuteChanged();
        ClearSavedApiKeyCommand.NotifyCanExecuteChanged();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNamesBanner))]
    public partial bool ShowNameImport { get; set; }

    partial void OnShowNameImportChanged(bool value)
    {
        if (!value)
        {
            ApiKey = string.Empty;
        }
    }

    [RelayCommand]
    private void ToggleNameImport() => ShowNameImport = !ShowNameImport;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanFetchNames), nameof(CanSaveApiKey))]
    [NotifyCanExecuteChangedFor(nameof(GetNamesCommand), nameof(SaveApiKeyCommand))]
    public partial bool IsFetchingNames { get; private set; }

    public bool CanFetchNames => !IsFetchingNames && (!string.IsNullOrWhiteSpace(ApiKey) || HasSavedApiKey);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNamesStatus), nameof(HasNamesError), nameof(HasNamesBanner))]
    public partial string NamesStatus { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNamesError))]
    public partial bool IsNamesError { get; private set; }

    public bool HasNamesStatus => NamesStatus.Length > 0;

    public bool HasNamesError => HasNamesStatus && IsNamesError;

    public bool HasNamesBanner => HasNamesStatus && !ShowNameImport;

    public string NamesSummary => _main.Host.Config.GoveeNames.Count switch
    {
        0 => "Bluetooth lights only give model codes. Sparkie can show the names you gave them in the Govee Home app instead.",
        1 => "Using 1 name from the Govee Home app.",
        var n => $"Using {n} names from the Govee Home app.",
    };

    [RelayCommand]
    private async Task FindLightsAsync()
    {
        ShowDiscovery = true;
        RefreshAdded();
        if (IsDiscovering)
        {
            return;
        }

        IsDiscovering = true;
        ClearNonGoveeBleEntries();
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
    private void DismissNamesStatus()
    {
        IsNamesError = false;
        NamesStatus = string.Empty;
    }

    /// <summary>Reads the lights' names from the Govee Home app using the pasted or saved API key.</summary>
    [RelayCommand(CanExecute = nameof(CanFetchNames))]
    private async Task GetNamesAsync()
    {
        if (!CanFetchNames)
        {
            return;
        }

        var apiKey = !string.IsNullOrWhiteSpace(ApiKey)
            ? ApiKey.Trim()
            : await _main.Host.GetGoveeApiKeyAsync() ?? string.Empty;
        IsFetchingNames = true;
        IsNamesError = false;
        NamesStatus = "Asking Govee for your lights' names...";
        try
        {
            var names = await _main.Host.Cloud.GetNamesAsync(apiKey);
            var result = _main.ApplyGoveeNames(names);
            RebuildDiscovered(preferReset: true);
            ApiKey = string.Empty;
            IsNamesError = false;
            NamesStatus = Describe(names.Count, result);
            ShowNameImport = false;
            OnPropertyChanged(nameof(NamesSummary));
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

    /// <summary>Validates the pasted API key with Govee and saves it in OS-protected storage.</summary>
    [RelayCommand(CanExecute = nameof(CanSaveApiKey))]
    private async Task SaveApiKeyAsync()
    {
        if (!CanSaveApiKey)
        {
            return;
        }

        var apiKey = ApiKey.Trim();
        IsFetchingNames = true;
        IsNamesError = false;
        NamesStatus = "Testing Govee API key...";
        try
        {
            var names = await _main.Host.Cloud.GetNamesAsync(apiKey);
            await _main.Host.SaveGoveeApiKeyAsync(apiKey);
            _main.ApplyGoveeNames(names);
            RebuildDiscovered(preferReset: true);
            ApiKey = string.Empty;
            IsNamesError = false;
            NamesStatus = "API key checked and saved.";
            OnPropertyChanged(nameof(NamesSummary));
            _main.NotifyGoveeApiKeyChanged();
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

    /// <summary>Removes the saved Govee API key from OS-protected storage.</summary>
    [RelayCommand]
    private async Task ClearSavedApiKeyAsync()
    {
        await _main.Host.ClearGoveeApiKeyAsync();
        ApiKey = string.Empty;
        IsNamesError = false;
        NamesStatus = "Saved Govee API key cleared.";
        _main.NotifyGoveeApiKeyChanged();
    }

    [RelayCommand]
    private void CloseDiscovery()
    {
        _discovery?.Cancel();
        ShowDiscovery = false;
        ClearNonGoveeBleEntries();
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
            LanDeviceId = found.DeviceId,
        };
        device.SetTransportAddress(found.Transport, found.Address);
        ModelCatalog.ApplyDefaults(device);
        device.Runs = [LayoutBuilder.EdgeRun(EdgePreset.FullScreen, device.SegmentCount)];
        var added = _main.AddDevice(device);
        if (found.Transport == TransportKind.Ble)
        {
            added.SignalDbm = found.Rssi;
        }

        RevealAndSelectDevice(added);
        found.IsAdded = true;
    }

    [RelayCommand]
    private void AddManually()
    {
        var device = new DeviceConfig { Name = $"Light {Devices.Count + 1}" };
        device.Runs = [LayoutBuilder.EdgeRun(EdgePreset.FullScreen, device.SegmentCount)];
        var added = _main.AddDevice(device);
        RevealAndSelectDevice(added);

        // The address is what a manually added light needs first, and it lives on the Connection tab.
        SelectedDetailTab = ConnectionTab;
    }

    internal void RevealAndSelectDevice(DeviceViewModel device)
    {
        if (HasSearchQuery && !MatchesSearch(device))
        {
            var previousQuery = _searchQuery.Trim();
            SearchQuery = string.Empty;
            FilterClearedNoticeText = $"Cleared filter \"{previousQuery}\" to show {device.Title}.";
        }

        SelectedDevice = device;
    }

    /// <summary>True while the inline confirmation banner for removing the selected light is open.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RemoveConfirmMessage))]
    public partial bool IsConfirmingRemove { get; private set; }

    public string RemoveConfirmMessage => SelectedDevice is { } device
        ? $"Remove \"{device.Title}\"? Its layout and colour calibration will be removed."
        : string.Empty;

    /// <summary>True while a recently removed light can be restored from the top undo banner.</summary>
    public bool HasRemovedDeviceUndo => _removedDevice is not null;

    [ObservableProperty]
    public partial string RemovedDeviceBannerText { get; private set; }

    internal void SetUndoTimeoutForTesting(TimeSpan timeout) => _undoTimer.Interval = timeout;

    [RelayCommand]
    private void RequestRemoveSelected()
    {
        if (SelectedDevice is null)
        {
            return;
        }

        IsConfirmingRemove = true;
    }

    [RelayCommand]
    private void CancelRemoveSelected() => IsConfirmingRemove = false;

    [RelayCommand]
    private async Task ConfirmRemoveSelectedAsync()
    {
        if (SelectedDevice is not { } device)
        {
            return;
        }

        IsConfirmingRemove = false;
        var index = Devices.IndexOf(device);
        var visibleIndex = GetVisibleFilteredDevices().IndexOf(device);
        var snapshot = device.Model.Clone();
        var title = device.Title;

        await _main.RemoveDeviceAsync(device);
        if (_disposed)
        {
            return;
        }

        var visibleAfter = GetVisibleFilteredDevices();
        SelectedDevice = visibleAfter.Count == 0
            ? null
            : visibleAfter[Math.Clamp(visibleIndex >= 0 ? visibleIndex : 0, 0, visibleAfter.Count - 1)];
        RefreshAdded();

        _removedDevice = snapshot;
        _removedDeviceIndex = index;
        RemovedDeviceBannerText = $"Removed \"{title}\".";
        OnPropertyChanged(nameof(HasRemovedDeviceUndo));
        _undoTimer.Stop();
        _undoTimer.Start();
    }

    [RelayCommand]
    private void UndoRemove()
    {
        if (_removedDevice is not { } device)
        {
            return;
        }

        var index = _removedDeviceIndex;
        ClearRemovedDeviceUndo();
        var restored = _main.RestoreDevice(device.Clone(), index);
        RevealAndSelectDevice(restored);
        RefreshAdded();
    }

    [RelayCommand]
    private void DismissUndo() => ClearRemovedDeviceUndo();

    private void OnUndoTimerTick(object? sender, EventArgs e) => ClearRemovedDeviceUndo();

    private void ClearRemovedDeviceUndo()
    {
        _undoTimer.Stop();
        var hadUndo = _removedDevice is not null;
        _removedDevice = null;
        _removedDeviceIndex = 0;
        RemovedDeviceBannerText = string.Empty;
        if (hadUndo)
        {
            OnPropertyChanged(nameof(HasRemovedDeviceUndo));
        }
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
        var after = device.Model.SegmentCount;
        if (after != before)
        {
            device.Model.SegmentCount = before;
            device.Model.SetSegmentCount(after);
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

        await CloseSegmentFinderAsync();
        await CloseCalibrationAsync();
        await _main.LayoutPage.CancelSegmentCalibrationAsync();
        if (_disposed || SelectedDevice != device || Calibration?.Device == device)
        {
            return;
        }

        SelectedDetailTab = ColourTab;
        var session = new GuidedCalibrationViewModel(_main, device, CloseCalibrationAsync);
        Calibration = session;
        await session.StartAsync();
    }

    public async Task CloseCalibrationAsync(bool commit = false)
    {
        if (Calibration is not { } session)
        {
            return;
        }

        Calibration = null;
        session.Abort();
        if (!commit)
        {
            session.RestoreSnapshot();
        }

        session.Dispose();
        await _main.StopCalibrationAsync();
    }

    /// <summary>Blinks the selected light white so it can be found, and stops by itself after a few seconds.</summary>
    [RelayCommand]
    private async Task IdentifyAsync()
    {
        if (SelectedDevice is not { } device)
        {
            return;
        }

        // The timer of an earlier Identify keeps running until this one has really started: if this light can't be
        // tested (no address, turned off while syncing, the test failed) the earlier blink must still stop by itself.
        await _main.RunTestAsync(device, TestPattern.Identify);
        if (_disposed || _main.TestingDevice != device || _main.ActiveTestPattern != TestPattern.Identify)
        {
            return;
        }

        _identifyDevice = device;
        _identifyTimer.Stop();
        _identifyTimer.Start();
    }

    private async void OnIdentifyTick(object? sender, EventArgs e)
    {
        _identifyTimer.Stop();
        var device = _identifyDevice;
        _identifyDevice = null;

        // Only stop the blink this page started: a test picked in the meantime keeps running. The check is repeated
        // under the test gate, so a pattern picked while this waits for it is never stopped.
        if (!_disposed && device is not null)
        {
            try
            {
                await _main.StopTestIfAsync(device, TestPattern.Identify);
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    [RelayCommand]
    private void ResetColourCalibration() => SelectedDevice?.ResetColorCalibration();

    [RelayCommand]
    private void EditLayout()
    {
        _main.LayoutPage.SelectedDevice = SelectedDevice;
        _main.CurrentPage = AppPage.Layout;

        // "Map to screen": open straight on the screen areas step once the light has a shape; a light that isn't
        // placed yet starts with its shape (step 1), even when it was already the Layout page's light.
        _main.LayoutPage.CurrentStep = _main.LayoutPage.IsShapeStepDone ? LayoutStep.ScreenAreas : LayoutStep.Shape;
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

    internal void OnDeviceModelChanged(DeviceViewModel device, DeviceChangeScope scope = DeviceChangeScope.All)
    {
        var geometryChanged = (scope & DeviceChangeScope.GeometryLayout) != 0;
        var identityChanged = (scope & DeviceChangeScope.IdentityRoom) != 0;

        if (geometryChanged)
        {
            device.InvalidateGeometry();
        }

        if (identityChanged)
        {
            RebuildConfiguredDeviceIndex();
            RefreshAdded();
            if (ReferenceEquals(device, _selectedDevice) && HasSearchQuery && !MatchesSearch(device))
            {
                _pinnedEditedDevice = device;
            }

            RefreshProjection();
            OnPropertyChanged(nameof(LightsCountSummary));
        }

        if (geometryChanged && device == SelectedDevice)
        {
            RefreshSelectedGeometry();
            OnPropertyChanged(nameof(CanFindSegments));
        }
    }

    internal void RefreshRoomGroupStates() => RoomGroupSync.RefreshStates(FilteredRoomGroups);

    public void ReloadFromConfig()
    {
        ClearRemovedDeviceUndo();
        _pinnedEditedDevice = null;
        if (_searchQuery.Length > 0)
        {
            _searchQuery = string.Empty;
            OnPropertyChanged(nameof(SearchQuery));
            OnPropertyChanged(nameof(HasSearchQuery));
        }

        FilterClearedNoticeText = string.Empty;
        RebuildConfiguredDeviceIndex();
        RefreshAdded();
        RefreshProjection();
        SelectedDevice = Devices.FirstOrDefault();
        RefreshSelectedGeometry();
        OnPropertyChanged(nameof(NamesSummary));
        OnPropertyChanged(nameof(ShowGoveeNamesButton));
        OnPropertyChanged(nameof(LightsCountSummary));
    }

    internal void RefreshProjection()
    {
        var previousSelection = _selectedDevice;
        var isFiltered = HasSearchQuery;
        if (_pinnedEditedDevice is not null && (!isFiltered || !Devices.Contains(_pinnedEditedDevice)))
        {
            _pinnedEditedDevice = null;
        }

        var matched = Devices.Where(d => ReferenceEquals(d, _pinnedEditedDevice) || MatchesSearch(d)).ToList();

        _updatingProjection = true;
        try
        {
            if (_main.HasRoomGroups)
            {
                if (FilteredDevices.Count > 0)
                {
                    FilteredDevices.Clear();
                }

                var totalRoomCounts = isFiltered ? RoomGroupSync.CountByRoom(Devices) : null;
                RoomGroupSync.Sync(
                    FilteredRoomGroups,
                    matched,
                    (group, enabled) => _main.SetDevicesEnabled(group.Devices, enabled),
                    (group, brightness) => _main.SetDevicesBrightness(group.Devices, brightness),
                    isFiltered,
                    totalRoomCounts,
                    group => _main.PowerOffDevicesAsync(group.Devices));
                ShowRoomGroups = FilteredRoomGroups.Count > 0;
            }
            else
            {
                if (FilteredRoomGroups.Count > 0)
                {
                    FilteredRoomGroups.Clear();
                }

                MainViewModel.SyncCollectionInPlace(FilteredDevices, matched);
                ShowRoomGroups = false;
            }
        }
        finally
        {
            _updatingProjection = false;
        }

        if (previousSelection is not null && matched.Contains(previousSelection))
        {
            if (_selectedDevice != previousSelection)
            {
                SelectedDevice = previousSelection;
            }
            else
            {
                previousSelection.IsSelected = true;
            }
        }
        else if (matched.Count > 0)
        {
            SelectedDevice = matched[0];
        }
        else
        {
            SelectedDevice = null;
        }

        UpdateRoomSuggestions();
        OnPropertyChanged(nameof(HasFilteredDevices));
        OnPropertyChanged(nameof(ShowFlatList));
        OnPropertyChanged(nameof(ShowNoMatches));
        OnPropertyChanged(nameof(ShowEditor));
        OnPropertyChanged(nameof(ShowSelectPrompt));
        NotifyReorderState();
    }

    internal enum GroupedNavigationStep
    {
        Previous,
        Next,
        First,
        Last,
    }

    internal DeviceViewModel? MoveGroupedSelection(GroupedNavigationStep step, DeviceViewModel? anchor = null)
    {
        if (!ShowRoomGroups)
        {
            return null;
        }

        var ordered = GetVisibleFilteredDevices();
        if (ordered.Count == 0)
        {
            return null;
        }

        var current = anchor ?? SelectedDevice;
        var currentIndex = current is not null ? ordered.IndexOf(current) : -1;
        var targetIndex = step switch
        {
            GroupedNavigationStep.Previous => currentIndex > 0 ? currentIndex - 1 : 0,
            GroupedNavigationStep.Next => currentIndex < 0 ? 0 : Math.Min(currentIndex + 1, ordered.Count - 1),
            GroupedNavigationStep.First => 0,
            GroupedNavigationStep.Last => ordered.Count - 1,
            _ => -1,
        };

        if (targetIndex < 0)
        {
            return null;
        }

        var target = ordered[targetIndex];
        SelectedDevice = target;
        return target;
    }

    private List<DeviceViewModel> GetVisibleFilteredDevices()
    {
        if (ShowRoomGroups)
        {
            var ordered = new List<DeviceViewModel>();
            foreach (var group in FilteredRoomGroups)
            {
                ordered.AddRange(group.Devices);
            }

            return ordered;
        }

        return [.. FilteredDevices];
    }

    private bool MatchesSearch(DeviceViewModel device)
    {
        var query = _searchQuery.Trim();
        if (query.Length == 0)
        {
            return true;
        }

        return device.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
            || device.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
            || device.Room.Contains(query, StringComparison.OrdinalIgnoreCase)
            || device.ModelName.Contains(query, StringComparison.OrdinalIgnoreCase)
            || device.Sku.Contains(query, StringComparison.OrdinalIgnoreCase)
            || device.ModelName.Contains(query, StringComparison.OrdinalIgnoreCase)
            || device.Address.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private void UpdateRoomSuggestions()
    {
        var suggestions = Devices
            .Select(d => MainViewModel.NormalizeRoomKey(d.Room))
            .Where(r => r.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(r => r, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (!suggestions.SequenceEqual(RoomSuggestions, StringComparer.Ordinal))
        {
            RoomSuggestions = suggestions;
        }
    }

    private int GetReorderTargetIndex(DeviceViewModel? device, int delta)
    {
        if (device is null || Devices.Count < 2)
        {
            return -1;
        }

        ObservableCollection<DeviceViewModel>? siblings;
        if (_main.HasRoomGroups)
        {
            siblings = FilteredRoomGroups.FirstOrDefault(g => g.Devices.Contains(device))?.Devices;
        }
        else
        {
            siblings = FilteredDevices;
        }

        if (siblings is null || siblings.Count < 2)
        {
            return -1;
        }

        var pos = siblings.IndexOf(device);

        var targetPos = pos + delta;
        if (pos < 0 || targetPos < 0 || targetPos >= siblings.Count)
        {
            return -1;
        }

        return Devices.IndexOf(siblings[targetPos]);
    }

    /// <summary>
    /// Commits any unsaved room draft on the current editor (e.g. when leaving the Lights page). A light that was removed
    /// or replaced by reloaded settings keeps its room: its draft must not queue a save of the new settings.
    /// </summary>
    public void CommitPendingRoomDraft()
    {
        if (Editor is { } editor && Devices.Contains(editor.Device))
        {
            editor.CommitRoomDraft();
        }
    }

    internal event Action<string>? RoomCommitted;

    internal void NotifyRoomCommitted(string deviceId) => RoomCommitted?.Invoke(deviceId);

    private void NotifyReorderState()
    {
        OnPropertyChanged(nameof(CanMoveSelectedUp));
        OnPropertyChanged(nameof(CanMoveSelectedDown));
        MoveSelectedUpCommand.NotifyCanExecuteChanged();
        MoveSelectedDownCommand.NotifyCanExecuteChanged();
    }

    private void OnVisualColorsChanged()
    {
        OnPropertyChanged(nameof(SelectedDeviceVisualColors));
        OnPropertyChanged(nameof(HasSelectedDeviceVisualColors));
    }

    private void RefreshSelectedGeometry()
    {
        if (SelectedDevice is not { } device)
        {
            SelectedDeviceLayout = null;
            SelectedDeviceVisualToHardware = [];
            SelectedDeviceExcludedSegments = [];
            return;
        }

        var layout = DeviceGeometryBuilder.Build(device.Model);
        SelectedDeviceLayout = layout;
        SelectedDeviceVisualToHardware = device.Model.Calibration.ResolveVisualToHardware(layout);
        SelectedDeviceExcludedSegments = device.ExcludedSegments;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Editor?.Dispose();
        Editor = null;
        Calibration?.Abort();
        Calibration?.Dispose();
        SegmentFinder?.Abort();
        SegmentFinder?.Dispose();
        _discovery?.Cancel();
        _bleFlushTimer.Stop();
        _bleFlushTimer.Tick -= OnBleFlushTick;
        _identifyTimer.Stop();
        _identifyTimer.Tick -= OnIdentifyTick;
        _undoTimer.Stop();
        _undoTimer.Tick -= OnUndoTimerTick;
        _removedDevice = null;
        _main.Host.Lan.DeviceDiscovered -= _lanDeviceDiscovered;
        _main.Devices.CollectionChanged -= _devicesChanged;
        _main.VisualColorsChanged -= OnVisualColorsChanged;
        _main.PropertyChanged -= OnMainPropertyChanged;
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
        var isNew = !_found.TryGetValue(key, out var found);
        if (isNew)
        {
            found = new DiscoveredDeviceViewModel(TransportKind.Ble, address, AddDiscovered);
            _found[key] = found;
        }

        var nameChanged = !string.Equals(found!.Name, advertisement.Name, StringComparison.Ordinal);
        var skuChanged = advertisement.Sku is not null && !string.Equals(found.Sku, advertisement.Sku, StringComparison.OrdinalIgnoreCase);
        var goveeChanged = found.LooksLikeGovee != advertisement.LooksLikeGovee;
        found.Name = advertisement.Name;
        found.Sku = advertisement.Sku ?? found.Sku;
        found.Rssi = advertisement.Rssi;
        found.LooksLikeGovee = advertisement.LooksLikeGovee;

        var evicted = UpdateNonGoveeBleRetention(key, found.LooksLikeGovee);

        // A light that is already set up shows its last measured signal on its detail card.
        if (address.Length > 0 && _configuredBleByAddress.TryGetValue(address, out var configuredBle))
        {
            foreach (var device in configuredBle)
            {
                device.SignalDbm = advertisement.Rssi;
            }
        }

        return (ShowAllBluetooth && evicted) ||
            ((ShowAllBluetooth || found.LooksLikeGovee) && (isNew || nameChanged || skuChanged || goveeChanged));
    }

    private bool UpdateNonGoveeBleRetention(string key, bool looksLikeGovee)
    {
        if (looksLikeGovee)
        {
            if (_nonGoveeBleNodes.Remove(key, out var existing))
            {
                _nonGoveeBleOrder.Remove(existing);
            }

            return false;
        }

        if (_nonGoveeBleNodes.TryGetValue(key, out var node))
        {
            if (!ReferenceEquals(_nonGoveeBleOrder.First, node))
            {
                _nonGoveeBleOrder.Remove(node);
                _nonGoveeBleOrder.AddFirst(node);
            }
        }
        else
        {
            node = _nonGoveeBleOrder.AddFirst(key);
            _nonGoveeBleNodes[key] = node;
        }

        var evicted = false;
        while (_nonGoveeBleOrder.Count > MaxNonGoveeBleEntries)
        {
            var oldest = _nonGoveeBleOrder.Last!;
            _nonGoveeBleOrder.RemoveLast();
            _nonGoveeBleNodes.Remove(oldest.Value);
            _found.Remove(oldest.Value);
            evicted = true;
        }

        return evicted;
    }

    private void ClearNonGoveeBleEntries()
    {
        if (_nonGoveeBleOrder.Count == 0)
        {
            return;
        }

        foreach (var key in _nonGoveeBleOrder)
        {
            _found.Remove(key);
        }

        _nonGoveeBleOrder.Clear();
        _nonGoveeBleNodes.Clear();
        if (ShowAllBluetooth)
        {
            RebuildDiscovered(preferReset: true);
        }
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

    private void RebuildDiscovered(bool preferReset = false)
    {
        var visible = new List<DiscoveredDeviceViewModel>(_found.Count);
        foreach (var entry in _found.Values)
        {
            if (entry.Transport == TransportKind.Lan || ShowAllBluetooth || entry.LooksLikeGovee)
            {
                visible.Add(entry);
            }
        }

        ApplyNames(visible);
        var ordered = visible
            .OrderBy(f => f.Transport == TransportKind.Lan ? 0 : 1)
            .ThenByDescending(f => f.SortRssi is short r ? (int)r : int.MinValue)
            .ThenBy(f => f.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();

        SyncDiscovered(ordered, preferReset);
        RefreshAdded();
    }

    private void SyncDiscovered(List<DiscoveredDeviceViewModel> visible, bool preferReset)
    {
        if (Discovered.Count == visible.Count)
        {
            var identical = true;
            for (var i = 0; i < visible.Count; i++)
            {
                if (!ReferenceEquals(Discovered[i], visible[i]))
                {
                    identical = false;
                    break;
                }
            }

            if (identical)
            {
                return;
            }
        }

        if (preferReset || visible.Count == 0 || (Discovered.Count == 0 && visible.Count > 1))
        {
            _discovered.ReplaceAll(visible);
            return;
        }

        var visibleSet = new HashSet<DiscoveredDeviceViewModel>(visible);
        var removedCount = 0;
        for (var i = 0; i < Discovered.Count; i++)
        {
            if (!visibleSet.Contains(Discovered[i]))
            {
                removedCount++;
            }
        }

        var addedCount = visible.Count - (Discovered.Count - removedCount);
        if (removedCount + addedCount > BulkResetThreshold)
        {
            _discovered.ReplaceAll(visible);
            return;
        }

        // Update in place so the list doesn't flicker while advertisements stream in.
        for (var i = Discovered.Count - 1; i >= 0; i--)
        {
            if (!visibleSet.Contains(Discovered[i]))
            {
                Discovered.RemoveAt(i);
            }
        }

        var positions = new Dictionary<DiscoveredDeviceViewModel, int>(Discovered.Count);
        for (var i = 0; i < Discovered.Count; i++)
        {
            positions[Discovered[i]] = i;
        }

        for (var i = 0; i < visible.Count; i++)
        {
            var target = visible[i];
            if (i < Discovered.Count && ReferenceEquals(Discovered[i], target))
            {
                continue;
            }

            if (!positions.TryGetValue(target, out var current))
            {
                Discovered.Insert(i, target);
                for (var j = i; j < Discovered.Count; j++)
                {
                    positions[Discovered[j]] = j;
                }
            }
            else if (current != i)
            {
                Discovered.Move(current, i);
                var lo = Math.Min(current, i);
                var hi = Math.Max(current, i);
                for (var j = lo; j <= hi; j++)
                {
                    positions[Discovered[j]] = j;
                }
            }
        }
    }

    /// <summary>
    /// Names each found light from the Govee Home app when it can, and adds a short id to lights that would otherwise
    /// look the same ("Smart LED Bulb (E14F)").
    /// </summary>
    private void ApplyNames(List<DiscoveredDeviceViewModel> visible)
    {
        if (visible.Count == 0)
        {
            return;
        }

        var names = _main.Host.Config.GoveeNames;
        string?[]? matched = null;
        if (names.Count > 0)
        {
            var identities = new LightIdentity[visible.Count];
            for (var i = 0; i < visible.Count; i++)
            {
                identities[i] = Identity(visible[i]);
            }

            matched = GoveeNameMatcher.Match(names, identities);
        }

        var titleCounts = new Dictionary<string, int>(visible.Count, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < visible.Count; i++)
        {
            var light = visible[i];
            light.GoveeName = matched?[i];
            var baseTitle = light.BaseTitle;
            titleCounts[baseTitle] = titleCounts.TryGetValue(baseTitle, out var count) ? count + 1 : 1;
        }

        for (var i = 0; i < visible.Count; i++)
        {
            var light = visible[i];
            light.ShowShortId = titleCounts[light.BaseTitle] > 1;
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
            text.Append(CultureInfo.InvariantCulture, $" Renamed {Count(result.Renamed, "light")}.");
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

    private void RebuildConfiguredDeviceIndex()
    {
        _configuredBleByAddress.Clear();
        _configuredLanIds.Clear();
        _configuredLanFallbackByIp.Clear();
        _configuredLanAllByIp.Clear();

        foreach (var device in Devices)
        {
            var model = device.Model;
            if (model.Transport == TransportKind.Ble)
            {
                var normalized = BleAddress.Normalize(model.Address);
                if (normalized.Length == 0)
                {
                    continue;
                }

                if (!_configuredBleByAddress.TryGetValue(normalized, out var list))
                {
                    list = [];
                    _configuredBleByAddress[normalized] = list;
                }

                list.Add(device);
            }
            else if (model.Transport == TransportKind.Lan)
            {
                var configuredId = model.LanDeviceId.Trim();
                if (configuredId.Length > 0)
                {
                    _configuredLanIds.Add(configuredId);
                }

                var configuredIp = model.Address.Trim();
                if (configuredIp.Length > 0)
                {
                    var configuredSku = model.Sku.Trim();
                    AddToLanIpBucket(_configuredLanAllByIp, configuredIp, configuredSku);
                    if (configuredId.Length == 0)
                    {
                        AddToLanIpBucket(_configuredLanFallbackByIp, configuredIp, configuredSku);
                    }
                }
            }
        }
    }

    private static void AddToLanIpBucket(Dictionary<string, LanIpBucket> map, string ip, string sku)
    {
        if (!map.TryGetValue(ip, out var bucket))
        {
            bucket = new LanIpBucket();
            map[ip] = bucket;
        }

        bucket.AddSku(sku);
    }

    private void RefreshAdded()
    {
        foreach (var found in _found.Values)
        {
            found.IsAdded = IsConfiguredDevice(found);
        }
    }

    private bool IsConfiguredDevice(DiscoveredDeviceViewModel found)
    {
        if (found.Transport == TransportKind.Lan)
        {
            var foundId = found.DeviceId.Trim();
            if (foundId.Length > 0)
            {
                if (_configuredLanIds.Contains(foundId))
                {
                    return true;
                }

                // Fall back to IP only when a manually-added light has no device id yet, and never across different SKUs
                // (e.g. router DHCP reassigned a former IP to another Govee model).
                var foundIp = found.Address.Trim();
                return foundIp.Length > 0 &&
                    _configuredLanFallbackByIp.TryGetValue(foundIp, out var fallbackBucket) &&
                    fallbackBucket.MatchesSku((found.Sku ?? string.Empty).Trim());
            }

            var ip = found.Address.Trim();
            return ip.Length > 0 &&
                _configuredLanAllByIp.TryGetValue(ip, out var allBucket) &&
                allBucket.MatchesSku((found.Sku ?? string.Empty).Trim());
        }

        return found.Address.Length > 0 && _configuredBleByAddress.ContainsKey(found.Address);
    }

    private sealed class LanIpBucket
    {
        private bool _hasEmptySku;
        private HashSet<string>? _skus;

        public void AddSku(string trimmedSku)
        {
            if (trimmedSku.Length == 0)
            {
                _hasEmptySku = true;
            }
            else
            {
                _skus ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                _skus.Add(trimmedSku);
            }
        }

        public bool MatchesSku(string trimmedFoundSku) =>
            trimmedFoundSku.Length == 0 || _hasEmptySku || (_skus is not null && _skus.Contains(trimmedFoundSku));
    }

    private sealed class DiscoveryCollection : ObservableCollection<DiscoveredDeviceViewModel>
    {
        public void ReplaceAll(IReadOnlyList<DiscoveredDeviceViewModel> items)
        {
            CheckReentrancy();
            Items.Clear();
            foreach (var item in items)
            {
                Items.Add(item);
            }

            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }
}

/// <summary>Pairs the selected light with the page's commands for the editor panel and holds a deferred room draft.</summary>
public sealed partial class DeviceEditorViewModel : ObservableObject, IDisposable
{
    private string _roomDraft;
    private bool _isRoomDraftDirty;
    private bool _disposed;

    public DeviceEditorViewModel(DevicesPageViewModel page, DeviceViewModel device)
    {
        Page = page;
        Device = device;
        _roomDraft = device.Room;
        Device.PropertyChanged += OnDevicePropertyChanged;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Device.PropertyChanged -= OnDevicePropertyChanged;
    }

    public DevicesPageViewModel Page { get; }

    public DeviceViewModel Device { get; }

    private void OnDevicePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!_isRoomDraftDirty && (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(DeviceViewModel.Room)))
        {
            var latest = Device.Room;
            if (!string.Equals(_roomDraft, latest, StringComparison.Ordinal))
            {
                _roomDraft = latest;
                OnPropertyChanged(nameof(RoomDraft));
                OnPropertyChanged(nameof(HasPendingRoomDraft));
            }
        }
    }

    /// <summary>Local room input buffer so typing does not rebuild room groups or suggestions on every keystroke.</summary>
    public string RoomDraft
    {
        get => _roomDraft;
        set
        {
            var next = value ?? string.Empty;
            if (SetProperty(ref _roomDraft, next))
            {
                _isRoomDraftDirty = !string.Equals(NormalizeDraft(_roomDraft), NormalizeDraft(Device.Room), StringComparison.Ordinal);
                OnPropertyChanged(nameof(HasPendingRoomDraft));
            }
        }
    }

    public bool HasPendingRoomDraft =>
        _isRoomDraftDirty && !string.Equals(NormalizeDraft(_roomDraft), NormalizeDraft(Device.Room), StringComparison.Ordinal);

    /// <summary>Commits <see cref="RoomDraft"/> to <see cref="DeviceViewModel.Room"/> once, matching existing room casing.</summary>
    public bool CommitRoomDraft()
    {
        if (!_isRoomDraftDirty)
        {
            return false;
        }

        _isRoomDraftDirty = false;
        var trimmed = NormalizeDraft(_roomDraft);
        var resolved = trimmed;
        if (resolved.Length > 0)
        {
            foreach (var existing in Page.RoomSuggestions)
            {
                if (string.Equals(existing, resolved, StringComparison.OrdinalIgnoreCase))
                {
                    resolved = existing;
                    break;
                }
            }
        }

        var current = NormalizeDraft(Device.Room);
        var changed = !string.Equals(current, resolved, StringComparison.Ordinal);

        if (!string.Equals(_roomDraft, resolved, StringComparison.Ordinal))
        {
            _roomDraft = resolved;
            OnPropertyChanged(nameof(RoomDraft));
        }

        if (changed)
        {
            Device.Room = resolved;
            OnPropertyChanged(nameof(HasPendingRoomDraft));
            Page.NotifyRoomCommitted(Device.Id);
            return true;
        }

        OnPropertyChanged(nameof(HasPendingRoomDraft));
        return false;
    }

    /// <summary>Discards any unsaved room draft and restores the committed room name.</summary>
    public void RevertRoomDraft()
    {
        _isRoomDraftDirty = false;
        var committed = Device.Room;
        if (!string.Equals(_roomDraft, committed, StringComparison.Ordinal))
        {
            _roomDraft = committed;
            OnPropertyChanged(nameof(RoomDraft));
        }

        OnPropertyChanged(nameof(HasPendingRoomDraft));
    }

    internal void SyncRoomDraftFromDevice()
    {
        if (!_isRoomDraftDirty)
        {
            RevertRoomDraft();
        }
    }

    private static string NormalizeDraft(string? text) => (text ?? string.Empty).Trim();
}
