using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Avalonia.Threading;
using Sparkie.App.Controls;
using Sparkie.App.Services;
using Sparkie.Core.Cloud;
using Sparkie.Core.Color;
using Sparkie.Core.Devices;
using Sparkie.Core.Engine;
using Sparkie.Core.Layout;
using Sparkie.Core.Logging;
using Sparkie.Core.Protocol;

namespace Sparkie.App.ViewModels;

public enum AppPage
{
    Sync,
    Lights,
    Layout,
    Settings,
    Log,
}

/// <summary>Owns the editable config, starts and stops sync, and fans engine snapshots out to the pages.</summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private const string Source = "App";
    private static readonly TimeSpan ApplyDelay = TimeSpan.FromMilliseconds(80);
    private static readonly TimeSpan SaveDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan TestUpdateDelay = TimeSpan.FromMilliseconds(80);

    /// <summary>Previews and colour strips follow every snapshot (about 30 a second); text changes 4 times a second so it stays readable.</summary>
    private const long StatusIntervalMs = 250;

    private readonly DispatcherTimer _applyTimer;
    private readonly DispatcherTimer _saveTimer;
    private readonly DispatcherTimer _testStatusTimer;
    private readonly DispatcherTimer _testUpdateTimer;
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly SemaphoreSlim _testGate = new(1, 1);
    private readonly Action<LanDeviceInfo> _lanDeviceDiscovered;
    private readonly Dictionary<string, (RectN?[] Zones, int[]? Leaders)> _zones = [];
    private readonly Dictionary<string, IReadOnlyList<Rgb>> _visualColors = [];
    private readonly ColorProcessor _calibrationProcessor = new();
    private EngineSnapshot? _latest;
    private int _snapshotPosted;
    private AppPage _currentPage;
    private bool _isSyncing;
    private bool _isBusy;
    private bool _stopPending;
    private bool _disposed;
    private string? _notice;
    private IReadOnlyList<string> _captureFacts = [];
    private string _rateText = string.Empty;
    private string? _captureError;
    private string? _captureNotice;
    private string _lightsSummary = string.Empty;
    private OutputState? _syncHealth;
    private long _lastStatusUpdate = -StatusIntervalMs;
    private bool _showZones = true;
    private DeviceViewModel? _testingDevice;
    private string? _testDescription;
    private DeviceViewModel? _calibrationDevice;
    private ILightOutput? _calibrationOutput;
    private string? _calibrationKey;
    private Rgb? _calibrationReferenceColor;
    private bool _isWindowVisible = true;

    public MainViewModel(AppHost host)
    {
        Host = host;
        foreach (var device in host.Config.Devices)
        {
            Devices.Add(new DeviceViewModel(device, OnDeviceChanged));
        }

        _applyTimer = new DispatcherTimer { Interval = ApplyDelay };
        _applyTimer.Tick += OnApplyTick;

        _saveTimer = new DispatcherTimer { Interval = SaveDelay };
        _saveTimer.Tick += OnSaveTick;

        _testStatusTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _testStatusTimer.Tick += OnTestStatusTick;

        _testUpdateTimer = new DispatcherTimer { Interval = TestUpdateDelay };
        _testUpdateTimer.Tick += OnTestUpdateTick;

        Preview = new PreviewState();
        SyncPage = new SyncPageViewModel(this);
        LightsPage = new DevicesPageViewModel(this);
        LayoutPage = new LayoutPageViewModel(this);
        SettingsPage = new SettingsPageViewModel(this);
        LogPage = new LogPageViewModel(host.Log, Path.GetDirectoryName(host.LogPath ?? host.ConfigPath));

        _lanDeviceDiscovered = info => Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
            {
                OnLanDeviceSeen(info);
            }
        });
        host.Engine.SnapshotReady += OnSnapshot;
        host.Lan.DeviceDiscovered += _lanDeviceDiscovered;
        Notice = host.ConfigProblem ?? host.LanProblem;
        CurrentPage = Devices.Count == 0 ? AppPage.Lights : AppPage.Sync;
        RebuildLayers();
        UpdatePreviewDemand();
    }

    public AppHost Host { get; }

    public ObservableCollection<DeviceViewModel> Devices { get; } = [];

    public PreviewState Preview { get; }

    public SyncPageViewModel SyncPage { get; }

    public DevicesPageViewModel LightsPage { get; }

    public LayoutPageViewModel LayoutPage { get; }

    public SettingsPageViewModel SettingsPage { get; }

    public LogPageViewModel LogPage { get; }

    public AppPage CurrentPage
    {
        get => _currentPage;
        set
        {
            var previous = _currentPage;
            if (SetProperty(ref _currentPage, value))
            {
                if (previous == AppPage.Layout && value != AppPage.Layout)
                {
                    _ = LayoutPage.CancelSegmentCalibrationAsync();
                }

                if (value == AppPage.Layout)
                {
                    // Segment counts or runs may have been changed on the Lights page.
                    LayoutPage.Refresh();
                }

                OnPropertyChanged(nameof(CurrentPageIndex));
                OnPropertyChanged(nameof(CurrentPageViewModel));
                UpdatePreviewDemand();
                if (IsPreviewPageVisible)
                {
                    RebuildLayers();
                }
            }
        }
    }

    /// <summary>The navigation list's selection.</summary>
    public int CurrentPageIndex
    {
        get => (int)CurrentPage;
        set
        {
            if (value >= 0 && value <= (int)AppPage.Log)
            {
                CurrentPage = (AppPage)value;
            }
        }
    }

    public object CurrentPageViewModel => CurrentPage switch
    {
        AppPage.Sync => SyncPage,
        AppPage.Lights => LightsPage,
        AppPage.Layout => LayoutPage,
        AppPage.Settings => SettingsPage,
        _ => LogPage,
    };

    public bool IsSyncing
    {
        get => _isSyncing;
        private set
        {
            if (SetProperty(ref _isSyncing, value))
            {
                OnPropertyChanged(nameof(SyncButtonText));
                OnPropertyChanged(nameof(SyncStateText));
                UpdateSyncSummary();
            }
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set => SetProperty(ref _isBusy, value);
    }

    public string SyncButtonText => IsSyncing ? "Stop sync" : "Start sync";

    public string SyncStateText => IsSyncing ? "Syncing with your screen" : "Not syncing";

    /// <summary>A message worth showing at the top of the window (setup problems, sync errors).</summary>
    public string? Notice
    {
        get => _notice;
        set
        {
            if (SetProperty(ref _notice, value))
            {
                OnPropertyChanged(nameof(HasNotice));
            }
        }
    }

    public bool HasNotice => !string.IsNullOrEmpty(Notice);

    /// <summary>
    /// What is being captured, as short facts for the preview's chips: method, display, resolution and HDR, then
    /// the loop rate. Empty when not syncing.
    /// </summary>
    public IReadOnlyList<string> CaptureFacts
    {
        get => _captureFacts;
        private set => SetProperty(ref _captureFacts, value);
    }

    /// <summary>
    /// How often light colours are worked out, how often the screen delivered a new picture (a still screen sends
    /// few) and how long the colour work takes per frame.
    /// </summary>
    public string RateText
    {
        get => _rateText;
        private set => SetProperty(ref _rateText, value);
    }

    /// <summary>Something about the captured picture worth knowing, such as protected video being blacked out.</summary>
    public string? CaptureNotice
    {
        get => _captureNotice;
        private set
        {
            if (SetProperty(ref _captureNotice, value))
            {
                OnPropertyChanged(nameof(HasCaptureNotice));
            }
        }
    }

    public bool HasCaptureNotice => !string.IsNullOrEmpty(CaptureNotice);

    /// <summary>"Syncing · 2 of 3 lights connected" or "Not syncing", for the status pill.</summary>
    public string SyncSummary => IsSyncing ? $"Syncing · {LightsSummary}" : "Not syncing";

    /// <summary>"2 of 3 lights connected" while syncing.</summary>
    public string LightsSummary
    {
        get => _lightsSummary;
        private set
        {
            if (SetProperty(ref _lightsSummary, value))
            {
                OnPropertyChanged(nameof(SyncSummary));
            }
        }
    }

    /// <summary>The status pill's colour: Running when every light is connected, Connecting while some aren't, null when idle.</summary>
    public OutputState? SyncHealth
    {
        get => _syncHealth;
        private set => SetProperty(ref _syncHealth, value);
    }

    /// <summary>Draw each light's zones over the live preview (off shows the captured picture alone).</summary>
    public bool ShowZones
    {
        get => _showZones;
        set => SetProperty(ref _showZones, value);
    }

    public string? CaptureError
    {
        get => _captureError;
        private set
        {
            if (SetProperty(ref _captureError, value))
            {
                OnPropertyChanged(nameof(HasCaptureError));
            }
        }
    }

    public bool HasCaptureError => !string.IsNullOrEmpty(CaptureError);

    public DeviceViewModel? TestingDevice
    {
        get => _testingDevice;
        private set => SetProperty(ref _testingDevice, value);
    }

    public string? TestDescription
    {
        get => _testDescription;
        private set => SetProperty(ref _testDescription, value);
    }

    /// <summary>Set by the window: previews aren't updated while it is hidden in the tray.</summary>
    public bool IsWindowVisible
    {
        get => _isWindowVisible;
        set
        {
            if (SetProperty(ref _isWindowVisible, value))
            {
                UpdatePreviewDemand();
            }
        }
    }

    public event Action? SyncStateChanged;

    public event Action? VisualColorsChanged;

    public IReadOnlyList<Rgb>? GetVisualColors(string? deviceId) =>
        deviceId is not null && _visualColors.TryGetValue(deviceId, out var colors) ? colors : null;

    [RelayCommand]
    private Task ToggleSyncAsync() => IsSyncing ? StopSyncAsync() : StartSyncAsync();

    [RelayCommand]
    private void DismissNotice() => Notice = null;

    [RelayCommand]
    private void Navigate(AppPage page) => CurrentPage = page;

    /// <summary>Opens a light's settings on the Lights page.</summary>
    [RelayCommand]
    private void OpenLight(DeviceViewModel? device)
    {
        if (device is null)
        {
            return;
        }

        LightsPage.SelectedDevice = device;
        CurrentPage = AppPage.Lights;
    }

    public async Task StartSyncAsync()
    {
        if (IsSyncing || IsBusy || _disposed)
        {
            return;
        }

        await _syncGate.WaitAsync();
        try
        {
            if (IsSyncing || _disposed)
            {
                return;
            }

            _stopPending = false;
            IsBusy = true;
            try
            {
                await LayoutPage.CancelSegmentCalibrationAsync();
                await LightsPage.CloseCalibrationAsync();
                await StopTestAsync();
                await StopCalibrationAsync();
                if (_stopPending || _disposed)
                {
                    return;
                }

                Host.Engine.Start(Host.Config.Clone());
                IsSyncing = true;
                foreach (var device in Devices)
                {
                    device.ClearRuntime(!device.Enabled ? "Turned off in Sparkie"
                        : string.IsNullOrWhiteSpace(device.Address) ? "Needs an address" : "Starting...");
                }

                _lastStatusUpdate = -StatusIntervalMs;
                UpdateSyncSummary();

                if (!Devices.Any(d => d.Enabled && !string.IsNullOrWhiteSpace(d.Address)))
                {
                    Notice = "No lights are set up yet. Add one on the Lights page; the preview shows what would be sent.";
                }
            }
            catch (Exception ex)
            {
                Host.Log.Error(Source, "Couldn't start sync", ex);
                Notice = $"Couldn't start sync: {ex.Message}";
            }
            finally
            {
                IsBusy = false;
            }
        }
        finally
        {
            _syncGate.Release();
        }

        SyncStateChanged?.Invoke();
    }

    public async Task StopSyncAsync()
    {
        _stopPending = true;
        if (!IsSyncing && !IsBusy && !Host.Engine.IsRunning)
        {
            return;
        }

        await _syncGate.WaitAsync();
        try
        {
            if (!IsSyncing && !Host.Engine.IsRunning)
            {
                return;
            }

            IsBusy = true;
            try
            {
                await Host.Engine.StopAsync();
            }
            finally
            {
                IsSyncing = false;
                IsBusy = false;
                TestingDevice = null;
                TestDescription = null;
                CaptureFacts = [];
                RateText = string.Empty;
                CaptureError = null;
                CaptureNotice = null;
                _visualColors.Clear();
                Preview.Frame = null;
                Preview.Content = RectN.Full;
                foreach (var device in Devices)
                {
                    device.ClearRuntime("Not syncing");
                }

                VisualColorsChanged?.Invoke();
                RebuildLayers();
                UpdateSyncSummary();
            }
        }
        finally
        {
            _syncGate.Release();
        }

        SyncStateChanged?.Invoke();
    }

    /// <summary>Shows a test pattern on one light (through the running sync when it is already connected there).</summary>
    public async Task RunTestAsync(DeviceViewModel device, TestPattern pattern)
    {
        await LayoutPage.CancelSegmentCalibrationAsync();
        await LightsPage.CloseCalibrationAsync();
        await _testGate.WaitAsync();
        try
        {
            await StopCalibrationCoreAsync();

            if (IsSyncing && Host.Engine.HasOutputFor(device.Id))
            {
                Host.Engine.SetTestPattern(device.Id, pattern == TestPattern.Off ? null : pattern);
                if (TestingDevice is { } previous && previous != device)
                {
                    Host.Engine.SetTestPattern(previous.Id, null);
                }

                TestingDevice = pattern == TestPattern.Off ? null : device;
                TestDescription = pattern == TestPattern.Off ? null : Describe(pattern);
                return;
            }

            if (pattern == TestPattern.Off)
            {
                await StopTestCoreAsync();
                return;
            }

            if (string.IsNullOrWhiteSpace(device.Address))
            {
                device.ApplyRuntime(OutputState.Unavailable, "Enter the light's address first.");
                return;
            }

            if (IsSyncing && !device.Enabled)
            {
                device.ApplyRuntime(OutputState.Unavailable, "Turn the light on in Sparkie (or stop sync) to test it.");
                return;
            }

            if (TestingDevice is { } other && other != device)
            {
                other.ClearRuntime(IsSyncing ? other.StatusText : "Not syncing");
            }

            try
            {
                await Host.Tests.RunAsync(device.Model.Clone(), pattern);
                TestingDevice = device;
                TestDescription = Describe(pattern);
                _testStatusTimer.Start();
                UpdateTestStatus();
            }
            catch (Exception ex)
            {
                Host.Log.Error(Source, $"Couldn't run test pattern on {device.Title}", ex);
                device.ApplyRuntime(OutputState.Unavailable, $"Test failed: {ex.Message}");
            }
        }
        finally
        {
            _testGate.Release();
        }
    }

    public async Task StopTestAsync()
    {
        await _testGate.WaitAsync();
        try
        {
            await StopTestCoreAsync();
        }
        finally
        {
            _testGate.Release();
        }
    }

    /// <summary>
    /// Drives raw hardware segment colours at 20 Hz without applying calibration remapping,
    /// used by interactive segment orientation &amp; order calibration.
    /// </summary>
    public async Task RunStaticFrameAsync(DeviceViewModel device, ReadOnlyMemory<Rgb> hardwareColors, CancellationToken ct = default)
    {
        await LightsPage.CloseCalibrationAsync();
        if (ct.IsCancellationRequested)
        {
            return;
        }

        if (IsSyncing)
        {
            await StopSyncAsync();
        }

        if (ct.IsCancellationRequested)
        {
            return;
        }

        await _testGate.WaitAsync(CancellationToken.None);
        try
        {
            if (ct.IsCancellationRequested || LayoutPage.SegmentCalibration?.Device != device)
            {
                return;
            }

            await StopCalibrationCoreAsync();

            if (string.IsNullOrWhiteSpace(device.Address))
            {
                await StopTestCoreAsync();
                device.ApplyRuntime(OutputState.Unavailable, "Enter the light's address first.");
                return;
            }

            if (TestingDevice is { } other && other != device)
            {
                other.ClearRuntime("Not syncing");
            }

            try
            {
                await Host.Tests.RunStaticFrameAsync(device.Model.Clone(), hardwareColors);
                TestingDevice = device;
                TestDescription = "Identifying physical segments.";
                _testStatusTimer.Start();
                UpdateTestStatus();
            }
            catch (Exception ex)
            {
                Host.Log.Error(Source, $"Couldn't run segment calibration frame on {device.Title}", ex);
                device.ApplyRuntime(OutputState.Unavailable, $"Test failed: {ex.Message}");
            }
        }
        finally
        {
            _testGate.Release();
        }
    }

    /// <summary>
    /// Drives a single light with a calibrated solid reference colour during Guided Calibration.
    /// Applies global <see cref="ColorSettings"/> and the light's <see cref="DeviceConfig.ColorAdjust"/> live.
    /// </summary>
    public async Task RunCalibrationColorAsync(DeviceViewModel device, Rgb referenceColor)
    {
        await LayoutPage.CancelSegmentCalibrationAsync();
        if (IsSyncing)
        {
            await StopSyncAsync();
        }

        await _testGate.WaitAsync();
        try
        {
            await StopTestCoreAsync();
            _calibrationDevice = device;
            _calibrationReferenceColor = referenceColor;

            if (string.IsNullOrWhiteSpace(device.Address))
            {
                await DisposeCalibrationOutputAsync();
                device.ApplyRuntime(OutputState.Unavailable, "Enter the light's address first.");
                return;
            }

            var key = device.Id + "|" + LightOutputFactory.ConnectionKey(device.Model);
            try
            {
                if (_calibrationOutput is null || _calibrationKey != key)
                {
                    await DisposeCalibrationOutputAsync();
                    var output = Host.Factory.Create(device.Model.Clone());
                    output.Start();
                    _calibrationOutput = output;
                    _calibrationKey = key;
                }
                else
                {
                    _calibrationOutput.UpdateSettings(device.Model.Clone());
                }

                SubmitCalibrationColor(device, referenceColor);
                _testStatusTimer.Start();
                UpdateTestStatus();
            }
            catch (Exception ex)
            {
                Host.Log.Error(Source, $"Couldn't start calibration output on {device.Title}", ex);
                device.ApplyRuntime(OutputState.Unavailable, $"Calibration output failed: {ex.Message}");
            }
        }
        finally
        {
            _testGate.Release();
        }
    }

    public async Task StopCalibrationAsync()
    {
        await _testGate.WaitAsync();
        try
        {
            await StopCalibrationCoreAsync();
        }
        finally
        {
            _testGate.Release();
        }
    }

    private async Task StopTestCoreAsync()
    {
        _testUpdateTimer.Stop();
        if (_calibrationOutput is null)
        {
            _testStatusTimer.Stop();
        }

        if (IsSyncing && TestingDevice is { } device)
        {
            Host.Engine.SetTestPattern(device.Id, null);
        }

        await Host.Tests.StopAsync();
        if (!IsSyncing)
        {
            TestingDevice?.ClearRuntime("Not syncing");
        }

        TestingDevice = null;
        TestDescription = null;
    }

    private async Task StopCalibrationCoreAsync()
    {
        var previous = _calibrationDevice;
        _calibrationDevice = null;
        _calibrationReferenceColor = null;
        await DisposeCalibrationOutputAsync();
        if (TestingDevice is null)
        {
            _testStatusTimer.Stop();
        }

        if (previous is not null && !IsSyncing)
        {
            previous.ClearRuntime("Not syncing");
        }
    }

    private async Task DisposeCalibrationOutputAsync()
    {
        var output = _calibrationOutput;
        _calibrationOutput = null;
        _calibrationKey = null;
        if (output is not null)
        {
            try
            {
                await output.DisposeAsync();
            }
            catch (Exception ex)
            {
                Host.Log.Warn(Source, "Error stopping calibration output", ex);
            }
        }
    }

    private void SubmitCalibrationColor(DeviceViewModel device, Rgb referenceColor)
    {
        if (_calibrationOutput is not { } output)
        {
            return;
        }

        ReadOnlySpan<Rgb> input = [referenceColor];
        Span<Rgb> processed = stackalloc Rgb[1];
        _calibrationProcessor.Reset();
        _calibrationProcessor.Process(input, processed, Host.Config.Color, device.Model.ColorAdjust, 0);

        var buffer = new Rgb[device.Model.EffectiveSegmentCount];
        Array.Fill(buffer, processed[0]);
        output.Submit(buffer);
    }

    public DeviceViewModel AddDevice(DeviceConfig device)
    {
        Host.Config.Devices.Add(device);
        var vm = new DeviceViewModel(device, OnDeviceChanged);
        Devices.Add(vm);
        ConfigChanged();
        return vm;
    }

    public async Task RemoveDeviceAsync(DeviceViewModel device)
    {
        if (LayoutPage.SegmentCalibration?.Device == device)
        {
            await LayoutPage.CancelSegmentCalibrationAsync();
        }

        if (LightsPage.Calibration?.Device == device)
        {
            await LightsPage.CloseCalibrationAsync();
        }

        if (TestingDevice == device)
        {
            await StopTestAsync();
        }

        if (_calibrationDevice == device)
        {
            await StopCalibrationAsync();
        }

        _visualColors.Remove(device.Id);
        Host.Config.Devices.Remove(device.Model);
        Devices.Remove(device);
        ConfigChanged();
    }

    /// <summary>Call after any settings edit: applies it to the running sync shortly and saves.</summary>
    public void ConfigChanged()
    {
        if (_disposed)
        {
            return;
        }

        _applyTimer.Stop();
        _applyTimer.Start();
        _saveTimer.Stop();
        _saveTimer.Start();
        if (_calibrationDevice is { } calDev && _calibrationReferenceColor is { } refColor)
        {
            SubmitCalibrationColor(calDev, refColor);
        }

        RebuildLayers();
    }

    public void FlushSave()
    {
        _saveTimer.Stop();
        Host.SaveConfig();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _applyTimer.Stop();
        _applyTimer.Tick -= OnApplyTick;
        _saveTimer.Stop();
        _saveTimer.Tick -= OnSaveTick;
        _testStatusTimer.Stop();
        _testStatusTimer.Tick -= OnTestStatusTick;
        _testUpdateTimer.Stop();
        _testUpdateTimer.Tick -= OnTestUpdateTick;
        Host.Engine.SnapshotReady -= OnSnapshot;
        Host.Lan.DeviceDiscovered -= _lanDeviceDiscovered;
        LightsPage.Dispose();
        LogPage.Dispose();
        if (_calibrationOutput is { } calOutput)
        {
            _calibrationOutput = null;
            _calibrationDevice = null;
            _calibrationReferenceColor = null;
            _ = calOutput.DisposeAsync();
        }
    }

    /// <summary>Colours to draw for a light's zones, matched to segments (single-colour lights repeat one colour).</summary>
    internal static IReadOnlyList<Rgb>? ColorsForZones(IReadOnlyList<Rgb>? colors, int zoneCount)
    {
        if (colors is null || colors.Count == 0)
        {
            return null;
        }

        if (colors.Count == 1 && zoneCount > 1)
        {
            return Enumerable.Repeat(colors[0], zoneCount).ToArray();
        }

        return colors;
    }

    private static string Describe(TestPattern pattern) => pattern switch
    {
        TestPattern.SegmentWalk => "Segment walk: one segment lights at a time, starting with segment 1 in red.",
        TestPattern.Rainbow => "Rainbow across all segments.",
        _ => $"Solid {pattern.ToString().ToLowerInvariant()}.",
    };

    /// <summary>A light's settings or layout changed.</summary>
    public void NotifyDeviceChanged(DeviceViewModel device) => OnDeviceChanged(device);

    /// <summary>
    /// Keeps the names read from the Govee Home app, and gives them to lights whose names nobody chose (Bluetooth names
    /// like ihoment_H6008_E14F, or the model's name). A name typed in Sparkie is kept.
    /// </summary>
    internal GoveeNameResult ApplyGoveeNames(IReadOnlyList<GoveeName> names)
    {
        Host.Config.GoveeNames = [.. names.Select(n => n.Clone())];
        var matched = GoveeNameMatcher.Match(names, [.. Devices.Select(d => Identity(d.Model))]);
        int renamed = 0, kept = 0, unmatched = 0;
        for (var i = 0; i < Devices.Count; i++)
        {
            var device = Devices[i];
            if (matched[i] is not { } name)
            {
                unmatched++;
            }
            else if (string.Equals(device.Name, name, StringComparison.Ordinal))
            {
                continue;
            }
            else if (GoveeNameMatcher.LooksAutomatic(device.Name, device.Model.Sku))
            {
                device.Name = name;
                renamed++;
            }
            else
            {
                kept++;
            }
        }

        ConfigChanged();
        return new GoveeNameResult(renamed, kept, unmatched);
    }

    private static LightIdentity Identity(DeviceConfig device) => device.Transport == TransportKind.Ble
        ? new LightIdentity(device.LanDeviceId, device.Address, device.Sku, device.Name)
        : new LightIdentity(device.LanDeviceId, null, device.Sku);

    /// <summary>
    /// A Wi-Fi light answered a scan. Remembers the device id of lights added by IP address, and updates the
    /// address of a known light the router has moved (Wi-Fi lights are identified by device id, not IP).
    /// </summary>
    internal void OnLanDeviceSeen(LanDeviceInfo info)
    {
        if (string.IsNullOrWhiteSpace(info.DeviceId))
        {
            return;
        }

        var address = info.Address.ToString();
        foreach (var device in Devices)
        {
            var model = device.Model;
            if (model.Transport != TransportKind.Lan)
            {
                continue;
            }

            if (string.Equals(model.LanDeviceId, info.DeviceId, StringComparison.OrdinalIgnoreCase))
            {
                if (model.Address.Trim() != address)
                {
                    Host.Log.Info(Source, $"{device.Title} moved from {model.Address} to {address}; address updated.");
                    model.Address = address;
                    device.Refresh();
                    OnDeviceChanged(device);
                }
            }
            else if (string.IsNullOrWhiteSpace(model.LanDeviceId) && model.Address.Trim() == address)
            {
                model.LanDeviceId = info.DeviceId;
                ConfigChanged();
            }
        }
    }

    private void OnApplyTick(object? sender, EventArgs e)
    {
        _applyTimer.Stop();
        if (IsSyncing && !_disposed)
        {
            Host.Engine.UpdateConfig(Host.Config.Clone());
        }
    }

    private void OnSaveTick(object? sender, EventArgs e)
    {
        if (!_disposed)
        {
            FlushSave();
        }
    }

    private void OnTestStatusTick(object? sender, EventArgs e) => UpdateTestStatus();

    private void OnTestUpdateTick(object? sender, EventArgs e)
    {
        _testUpdateTimer.Stop();
        if (!_disposed && TestingDevice is { } device && !IsSyncing)
        {
            _ = RefreshActiveTestAsync(device);
        }
    }

    private async Task RefreshActiveTestAsync(DeviceViewModel device)
    {
        await _testGate.WaitAsync();
        try
        {
            if (_disposed || TestingDevice != device || IsSyncing)
            {
                return;
            }

            await Host.Tests.RunAsync(device.Model.Clone(), Host.Tests.Pattern);
        }
        catch (Exception ex)
        {
            Host.Log.Error(Source, $"Couldn't update active test on {device.Title}", ex);
            device.ApplyRuntime(OutputState.Unavailable, $"Test failed: {ex.Message}");
        }
        finally
        {
            _testGate.Release();
        }
    }

    private void OnDeviceChanged(DeviceViewModel device)
    {
        _zones.Remove(device.Id);
        ConfigChanged();
        LayoutPage.OnDeviceModelChanged(device);
        LightsPage.OnDeviceModelChanged(device);
        if (TestingDevice == device && !IsSyncing && LayoutPage.SegmentCalibration is null)
        {
            _testUpdateTimer.Stop();
            _testUpdateTimer.Start();
        }
    }

    private void UpdateTestStatus()
    {
        if (IsSyncing)
        {
            return;
        }

        if (TestingDevice is { } device && Host.Tests.Output is { } output)
        {
            device.ApplyRuntime(output.State, output.Status);
            return;
        }

        if (_calibrationDevice is { } calDevice && _calibrationOutput is { } calOutput)
        {
            calDevice.ApplyRuntime(calOutput.State, calOutput.Status);
        }
    }

    private void OnSnapshot(EngineSnapshot snapshot)
    {
        if (_disposed)
        {
            return;
        }

        Volatile.Write(ref _latest, snapshot);
        if (Interlocked.Exchange(ref _snapshotPosted, 1) == 0)
        {
            Dispatcher.UIThread.Post(ApplyLatestSnapshot, DispatcherPriority.Background);
        }
    }

    private void ApplyLatestSnapshot()
    {
        Interlocked.Exchange(ref _snapshotPosted, 0);
        var snapshot = Interlocked.Exchange(ref _latest, null);
        if (snapshot is null || !IsSyncing || _disposed)
        {
            return;
        }

        var now = Environment.TickCount64;
        var statusDue = now - _lastStatusUpdate >= StatusIntervalMs;
        if (statusDue)
        {
            _lastStatusUpdate = now;
        }

        var showPreview = IsPreviewPageVisible;
        var needVisualColors = showPreview || statusDue || CurrentPage == AppPage.Lights;
        if (!statusDue && !needVisualColors)
        {
            return;
        }

        var byId = snapshot.Devices.ToDictionary(d => d.DeviceId);
        foreach (var device in Devices)
        {
            if (byId.TryGetValue(device.Id, out var state))
            {
                _visualColors[device.Id] = state.VisualColors;
                if (statusDue)
                {
                    device.ApplyRuntime(state, updateColors: showPreview);
                }
                else if (showPreview)
                {
                    device.ApplyColors(state.Colors);
                }
            }
        }

        VisualColorsChanged?.Invoke();

        if (statusDue)
        {
            CaptureError = snapshot.CaptureError;
            CaptureNotice = snapshot.CaptureError is null ? snapshot.CaptureNotice : null;
            var facts = snapshot.CaptureError is null ? SplitFacts(snapshot.CaptureDescription) : [];
            if (!facts.SequenceEqual(CaptureFacts))
            {
                CaptureFacts = facts;
            }

            RateText = snapshot.CaptureError is null
                ? string.Create(CultureInfo.InvariantCulture, $"Lights {snapshot.LoopFps:0} fps · screen {snapshot.CaptureFps:0} fps · {snapshot.ProcessMilliseconds:0.0} ms per frame")
                : string.Empty;
            UpdateSyncSummary();
        }

        if (showPreview)
        {
            // Frames only come while a preview is on screen; keep the last one rather than blanking it.
            if (snapshot.Frame is not null || snapshot.CaptureError is not null)
            {
                Preview.Frame = snapshot.Frame;
            }

            Preview.Content = snapshot.Content;
            RebuildLayers(byId);
        }
    }

    /// <summary>Capture descriptions list their facts separated by " · ".</summary>
    private static string[] SplitFacts(string description) =>
        description.Split(" · ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private void UpdateSyncSummary()
    {
        if (!IsSyncing)
        {
            LightsSummary = string.Empty;
            SyncHealth = null;
            OnPropertyChanged(nameof(SyncSummary));
            return;
        }

        var active = Devices.Where(d => d.Enabled && !string.IsNullOrWhiteSpace(d.Address)).ToList();
        var running = active.Count(d => d.State == OutputState.Running);
        LightsSummary = active.Count == 0
            ? "no lights to send to"
            : $"{running} of {active.Count} {(active.Count == 1 ? "light" : "lights")} connected";
        SyncHealth = active.Count > 0 && running == active.Count ? OutputState.Running
            : running == 0 && active.Count > 0 && active.All(d => d.State == OutputState.Unavailable) ? OutputState.Unavailable
            : OutputState.Connecting;
        OnPropertyChanged(nameof(SyncSummary));
    }

    private bool IsPreviewPageVisible => IsWindowVisible && CurrentPage is AppPage.Sync or AppPage.Layout;

    /// <summary>Screen copies are only made for the pages that show them (Sync and Layout) while the window is open.</summary>
    private void UpdatePreviewDemand() =>
        Host.Engine.PreviewFrames = IsPreviewPageVisible;

    private void RebuildLayers(IReadOnlyDictionary<string, DeviceSnapshot>? runtime = null)
    {
        var layers = new List<PreviewLayer>(Devices.Count);
        foreach (var device in Devices)
        {
            if (!_zones.TryGetValue(device.Id, out var placed))
            {
                placed = (LayoutBuilder.ResolveVisualZones(device.Model),
                    SegmentGroups.Leaders(device.Model.SegmentCount, device.Model.Groups));
                _zones[device.Id] = placed;
            }

            IReadOnlyList<Rgb>? colors = null;
            if (runtime is not null && runtime.TryGetValue(device.Id, out var state))
            {
                colors = ColorsForZones(state.VisualColors, placed.Zones.Length);
            }

            layers.Add(new PreviewLayer(device.Id, device.Title, placed.Zones, colors, device.Enabled, placed.Leaders));
        }

        Preview.Layers = layers;
    }
}

/// <summary>What reading names from the Govee Home app changed: lights renamed, lights that kept a name typed in
/// Sparkie, and lights Govee's list doesn't have.</summary>
internal readonly record struct GoveeNameResult(int Renamed, int Kept, int Unmatched);
