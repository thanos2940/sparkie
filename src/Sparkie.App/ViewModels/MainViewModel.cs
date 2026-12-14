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
using Sparkie.Core.Lighting;
using Sparkie.Core.Logging;
using Sparkie.Core.Protocol;
using Sparkie.Core.Updates;

namespace Sparkie.App.ViewModels;

public enum AppPage
{
    Sync,
    Ambient,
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

    /// <summary>When sync stops, DreamView lights go back to their own mode, so they don't keep the last colour.</summary>
    private const string OffHeadline = "Off — your lights are back to normal";
    private const string TrayOffHeadline = "Off · your lights are back to normal";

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
    private IReadOnlyList<string> _detailFacts = [];
    private string _rateText = string.Empty;
    private string? _captureError;
    private string? _captureNotice;
    private string _lightsSummary = string.Empty;
    private string _syncHeadline = OffHeadline;
    private string _trayHeadline = TrayOffHeadline;
    private OutputState? _syncHealth;
    private long _lastStatusUpdate = -StatusIntervalMs;
    private bool _showZones = true;
    private DeviceViewModel? _testingDevice;
    private TestPattern? _activeTestPattern;
    private string? _testDescription;
    private DeviceViewModel? _calibrationDevice;
    private ILightOutput? _calibrationOutput;
    private string? _calibrationKey;
    private Rgb? _calibrationReferenceColor;
    private bool _isWindowVisible = true;
    private bool _isTrayFlyoutVisible;
    private IReadOnlyList<Rgb> _screenStripColors = [];
    private UpdateRelease? _availableUpdate;
    private bool _updateBannerDismissed;
    private bool _isCheckingForUpdates;
    private bool _isDownloadingUpdate;
    private double _downloadProgressPercent;
    private string? _updateStatusText;
    private string? _updateError;
    private string? _stagedUpdatePath;
    private CancellationTokenSource? _updateCts;

    /// <summary>The tray strip's colours alternate between two reused arrays: no churn at 30 updates a second, and the
    /// reference still changes each time so the bound ColorStrip redraws.</summary>
    private Rgb[]? _stripBufferA;
    private Rgb[]? _stripBufferB;

    /// <summary>The tray colour strip shows at most this many colours, sampled evenly across every light.</summary>
    internal const int MaxScreenStripColors = 64;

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
        AmbientPage = new AmbientPageViewModel(this);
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

    public AmbientPageViewModel AmbientPage { get; }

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

                if (previous == AppPage.Lights && value != AppPage.Lights)
                {
                    _ = LightsPage.CloseSegmentFinderAsync();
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
        AppPage.Ambient => AmbientPage,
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
                OnPropertyChanged(nameof(PowerButtonText));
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

    /// <summary>The big power button's label: the current state ("Sync on" / "Sync off").</summary>
    public string PowerButtonText => IsSyncing ? "Sync on" : "Sync off";

    /// <summary>Plain-language status for the Live sync header, such as "3 lights following your screen".</summary>
    public string SyncHeadline
    {
        get => _syncHeadline;
        private set => SetProperty(ref _syncHeadline, value);
    }

    /// <summary>The tray flyout's status line: "On · 3 lights following your screen" or the off wording.</summary>
    public string TrayHeadline
    {
        get => _trayHeadline;
        private set => SetProperty(ref _trayHeadline, value);
    }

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
    /// The technical facts behind Live sync's Details chips: the capture facts, then the screen and light rates, the
    /// colour work time and the black-bar state. Only measured values: no delay is shown because none is measured.
    /// Empty when not syncing.
    /// </summary>
    public IReadOnlyList<string> DetailFacts
    {
        get => _detailFacts;
        private set => SetProperty(ref _detailFacts, value);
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

    /// <summary>The pattern <see cref="TestingDevice"/> is showing, or null (also while a static frame is driven).</summary>
    public TestPattern? ActiveTestPattern
    {
        get => _activeTestPattern;
        private set => SetProperty(ref _activeTestPattern, value);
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
                if (!value)
                {
                    // The orientation walk loops on the real light until stopped: hiding the window to the tray (or
                    // minimising it) is an exit path too, so nothing keeps walking out of sight.
                    _ = LayoutPage.StopWalkAsync();
                    _ = LayoutPage.StopSelectionLightAsync();
                    _ = LightsPage.CloseSegmentFinderAsync();
                }
                else
                {
                    LayoutPage.RequestSelectionLight();
                }
            }
        }
    }

    /// <summary>Set by the tray flyout while it is open: keeps its colour strip and light rows current even with the
    /// main window hidden. It never asks the engine for screen copies (Engine.PreviewFrames).</summary>
    public bool IsTrayFlyoutVisible
    {
        get => _isTrayFlyoutVisible;
        set
        {
            if (SetProperty(ref _isTrayFlyoutVisible, value) && value)
            {
                // Refresh the status and colours on the very next snapshot rather than up to 250 ms later.
                _lastStatusUpdate = -StatusIntervalMs;
            }
        }
    }

    /// <summary>The tray flyout's live strip: the screen's average in All mode, otherwise every used light's segment
    /// colours in order (at most <see cref="MaxScreenStripColors"/>). Empty while sync is off.</summary>
    public IReadOnlyList<Rgb> ScreenStripColors
    {
        get => _screenStripColors;
        private set => SetProperty(ref _screenStripColors, value);
    }

    public event Action? SyncStateChanged;

    public event Action? VisualColorsChanged;

    public IReadOnlyList<Rgb>? GetVisualColors(string? deviceId) =>
        deviceId is not null && _visualColors.TryGetValue(deviceId, out var colors) ? colors : null;

    [RelayCommand]
    private Task ToggleSyncAsync()
    {
        if (IsSyncing)
        {
            return StopSyncAsync();
        }

        Host.Config.Lighting.Mode = LightingMode.ScreenSync;
        ConfigChanged();
        return StartSyncAsync();
    }

    public event Action<string>? RestartForUpdateRequested;

    public UpdateRelease? AvailableUpdate
    {
        get => _availableUpdate;
        private set
        {
            if (SetProperty(ref _availableUpdate, value))
            {
                OnPropertyChanged(nameof(HasAvailableUpdate));
                OnPropertyChanged(nameof(ShowUpdateBanner));
                OnPropertyChanged(nameof(UpdateBannerTitle));
            }
        }
    }

    public bool HasAvailableUpdate => AvailableUpdate is not null;

    public bool UpdateBannerDismissed
    {
        get => _updateBannerDismissed;
        private set
        {
            if (SetProperty(ref _updateBannerDismissed, value))
            {
                OnPropertyChanged(nameof(ShowUpdateBanner));
            }
        }
    }

    public bool ShowUpdateBanner => HasAvailableUpdate && !UpdateBannerDismissed;

    public string UpdateBannerTitle => AvailableUpdate is { } u
        ? $"Sparkie {u.Version.ToString(3)} is available"
        : string.Empty;

    public bool IsCheckingForUpdates
    {
        get => _isCheckingForUpdates;
        private set => SetProperty(ref _isCheckingForUpdates, value);
    }

    public bool IsDownloadingUpdate
    {
        get => _isDownloadingUpdate;
        private set => SetProperty(ref _isDownloadingUpdate, value);
    }

    public double DownloadProgressPercent
    {
        get => _downloadProgressPercent;
        private set => SetProperty(ref _downloadProgressPercent, value);
    }

    public string? UpdateStatusText
    {
        get => _updateStatusText;
        private set
        {
            if (SetProperty(ref _updateStatusText, value))
            {
                OnPropertyChanged(nameof(HasUpdateStatus));
            }
        }
    }

    public bool HasUpdateStatus => !string.IsNullOrWhiteSpace(UpdateStatusText);

    public string? UpdateError
    {
        get => _updateError;
        private set
        {
            if (SetProperty(ref _updateError, value))
            {
                OnPropertyChanged(nameof(HasUpdateError));
            }
        }
    }

    public bool HasUpdateError => !string.IsNullOrWhiteSpace(UpdateError);

    public string? StagedUpdatePath
    {
        get => _stagedUpdatePath;
        private set
        {
            if (SetProperty(ref _stagedUpdatePath, value))
            {
                OnPropertyChanged(nameof(IsUpdateReadyToInstall));
            }
        }
    }

    public bool IsUpdateReadyToInstall => !string.IsNullOrEmpty(StagedUpdatePath);

    public bool CanApplyInPlace { get; } = AppUpdater.CanApplyInPlace();

    public string UpdateInstallButtonText => CanApplyInPlace ? "Update & restart" : "Download";

    [RelayCommand]
    private Task CheckForUpdates() => CheckForUpdatesAsync(silent: false);

    public async Task CheckForUpdatesAsync(bool silent = false)
    {
        if (IsCheckingForUpdates || IsDownloadingUpdate || _disposed)
        {
            return;
        }

        IsCheckingForUpdates = true;
        UpdateError = null;
        if (!silent)
        {
            UpdateStatusText = "Checking GitHub Releases…";
        }

        try
        {
            var current = GitHubReleaseClient.CurrentAppVersion(typeof(MainViewModel).Assembly);
            var result = await Host.Updates.CheckForUpdateAsync(current);
            if (_disposed)
            {
                return;
            }

            if (result.IsUpdateAvailable && result.Release is { } release)
            {
                AvailableUpdate = release;
                UpdateBannerDismissed = false;
                UpdateStatusText = $"Sparkie {release.Version.ToString(3)} is ready to download.";
                Host.Log.Info(Source, $"Update available: {release.TagName}");
            }
            else
            {
                AvailableUpdate = null;
                UpdateStatusText = silent ? null : $"You're up to date ({current.ToString(3)}).";
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or System.Text.Json.JsonException)
        {
            if (silent)
            {
                Host.Log.Debug(Source, $"Background update check skipped: {ex.Message}");
            }
            else
            {
                UpdateStatusText = null;
                UpdateError = $"Couldn't check for updates: {ex.Message}";
            }
        }
        finally
        {
            IsCheckingForUpdates = false;
        }
    }

    [RelayCommand]
    private async Task DownloadAndInstallUpdateAsync()
    {
        if (AvailableUpdate is not { } release || IsDownloadingUpdate || _disposed)
        {
            return;
        }

        if (!CanApplyInPlace)
        {
            var url = string.IsNullOrWhiteSpace(release.ReleasePageUrl) ? release.DownloadUrl : release.ReleasePageUrl;
            ShellLauncher.Open(url);
            UpdateStatusText = "Opened the release page in your browser (in-place self-update requires running Sparkie.exe directly).";
            return;
        }

        _updateCts?.Cancel();
        _updateCts?.Dispose();
        _updateCts = new CancellationTokenSource();
        var ct = _updateCts.Token;

        IsDownloadingUpdate = true;
        UpdateError = null;
        DownloadProgressPercent = 0;
        UpdateStatusText = $"Downloading Sparkie {release.Version.ToString(3)}…";

        try
        {
            var staged = AppUpdater.StagedPathFor(release.Version);
            var progress = new Progress<double>(p => DownloadProgressPercent = Math.Round(p * 100, 1));
            await Host.Updates.DownloadAndVerifyAsync(release, staged, progress, ct);
            if (_disposed)
            {
                return;
            }

            StagedUpdatePath = staged;
            UpdateStatusText = $"Sparkie {release.Version.ToString(3)} verified. Restarting…";
            RestartForUpdateRequested?.Invoke(staged);
        }
        catch (OperationCanceledException)
        {
            UpdateStatusText = "Update download cancelled.";
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            UpdateStatusText = null;
            UpdateError = $"Update failed: {ex.Message}";
            Host.Log.Warn(Source, "Update download/verification failed", ex);
        }
        finally
        {
            IsDownloadingUpdate = false;
        }
    }

    [RelayCommand]
    private void OpenReleaseNotes()
    {
        if (AvailableUpdate is { ReleasePageUrl.Length: > 0 } release)
        {
            ShellLauncher.Open(release.ReleasePageUrl);
        }
    }

    [RelayCommand]
    private void DismissUpdateBanner() => UpdateBannerDismissed = true;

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
                await LightsPage.CloseSegmentFinderAsync();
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
                ActiveTestPattern = null;
                TestDescription = null;
                CaptureFacts = [];
                DetailFacts = [];
                RateText = string.Empty;
                CaptureError = null;
                CaptureNotice = null;
                _visualColors.Clear();
                Preview.Frame = null;
                Preview.Content = RectN.Full;
                Preview.ScreenAverage = null;
                ScreenStripColors = [];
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
        await LightsPage.CloseSegmentFinderAsync();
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
                ActiveTestPattern = pattern == TestPattern.Off ? null : pattern;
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
                // The light tested before may be shown through the running sync: give it back to the screen.
                if (IsSyncing)
                {
                    Host.Engine.SetTestPattern(other.Id, null);
                }

                other.ClearRuntime(IsSyncing ? other.StatusText : "Not syncing");
            }

            try
            {
                await Host.Tests.RunAsync(device.Model.Clone(), pattern);

                TestingDevice = device;
                ActiveTestPattern = pattern;
                TestDescription = Describe(pattern);
                _testStatusTimer.Start();
                UpdateTestStatus();
            }
            catch (Exception ex)
            {
                Host.Log.Error(Source, $"Couldn't run test pattern on {device.Title}", ex);

                // The runner already let go of the previous test: don't keep reporting it as running.
                if (TestingDevice is not null)
                {
                    await StopTestCoreAsync();
                }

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
    /// Stops the test only if <paramref name="device"/> is still showing <paramref name="pattern"/> once the test gate
    /// is held, so a pattern picked at the same moment is never stopped by a stale check. Returns whether it stopped.
    /// </summary>
    public async Task<bool> StopTestIfAsync(DeviceViewModel device, TestPattern pattern)
    {
        await _testGate.WaitAsync();
        try
        {
            if (_disposed || TestingDevice != device || ActiveTestPattern != pattern)
            {
                return false;
            }

            await StopTestCoreAsync();
            return true;
        }
        finally
        {
            _testGate.Release();
        }
    }

    /// <summary>
    /// Drives raw hardware segment colours at 20 Hz without applying calibration remapping, used by interactive
    /// segment orientation &amp; order calibration, the Layout page's orientation walk and selection highlight, and the
    /// segment counter. Stops sync first. <paramref name="model"/> replaces the light's settings for this frame (the
    /// segment counter sends more segments than are configured); <paramref name="description"/> is shown as the test.
    /// </summary>
    public async Task RunStaticFrameAsync(
        DeviceViewModel device,
        ReadOnlyMemory<Rgb> hardwareColors,
        CancellationToken ct = default,
        DeviceConfig? model = null,
        string? description = null)
    {
        if (_disposed)
        {
            return;
        }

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
            if (ct.IsCancellationRequested || !IsStaticFrameOwned(device))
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
                await Host.Tests.RunStaticFrameAsync((model ?? device.Model).Clone(), hardwareColors);
                TestingDevice = device;
                ActiveTestPattern = null;
                TestDescription = description ?? (LayoutPage.SegmentCalibration is null
                    ? "Walking through the segments in order."
                    : "Identifying physical segments.");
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
    /// Asks a Bluetooth light being driven by a test (the segment counter) how many segments it has. Null when it
    /// isn't a Bluetooth test output or the light doesn't answer.
    /// </summary>
    public async Task<int?> ReadSegmentCountAsync(DeviceViewModel device, CancellationToken ct)
    {
        if (_disposed || TestingDevice != device || Host.Tests.Output is not Sparkie.Core.Ble.BleLightOutput ble)
        {
            return null;
        }

        try
        {
            return await ble.ReadSegmentCountAsync(TimeSpan.FromSeconds(15), ct);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>True while a Layout or Lights page tool drives <paramref name="device"/> with raw frames.</summary>
    public bool IsStaticFrameOwned(DeviceViewModel device) =>
        LayoutPage.OwnsStaticFrame(device) || LightsPage.OwnsStaticFrame(device);

    /// <summary>True when <paramref name="device"/> is connected through the running sync, so it can be overridden there.</summary>
    public bool CanOverrideWhileSyncing(DeviceViewModel device) =>
        !_disposed && IsSyncing && !IsBusy && Host.Engine.HasOutputFor(device.Id);

    /// <summary>Shows raw hardware colours on a light through the running sync, without reconnecting it.</summary>
    public void SetSyncStaticFrame(DeviceViewModel device, ReadOnlySpan<Rgb> hardwareColors) =>
        Host.Engine.SetStaticFrame(device.Id, hardwareColors);

    /// <summary>Gives a light overridden with <see cref="SetSyncStaticFrame"/> back to the screen.</summary>
    public void ClearSyncStaticFrame(DeviceViewModel device) => Host.Engine.ClearStaticFrame(device.Id);

    /// <summary>Stops the test output if it is still driving <paramref name="device"/>.</summary>
    public async Task StopTestIfDeviceAsync(DeviceViewModel device)
    {
        await _testGate.WaitAsync();
        try
        {
            if (!_disposed && TestingDevice == device)
            {
                await StopTestCoreAsync();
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
        ActiveTestPattern = null;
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

        var colorSettings = Host.Config.Color;
        if (LightsPage.Calibration?.StepIndex is 0 or 1 && colorSettings.RelativeBrightness > 0f)
        {
            colorSettings = colorSettings.Clone();
            colorSettings.RelativeBrightness = 0f;
        }

        ReadOnlySpan<Rgb> input = [referenceColor];
        Span<Rgb> processed = stackalloc Rgb[1];
        _calibrationProcessor.Reset();
        _calibrationProcessor.Process(input, processed, colorSettings, device.Model.ColorAdjust, 0);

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
        if (LayoutPage.OwnsStaticFrame(device))
        {
            // Closes the identify wizard or stops the orientation walk on this light.
            await LayoutPage.CancelSegmentCalibrationAsync();
        }

        if (LightsPage.Calibration?.Device == device)
        {
            await LightsPage.CloseCalibrationAsync();
        }

        if (LightsPage.OwnsStaticFrame(device))
        {
            await LightsPage.CloseSegmentFinderAsync();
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
        _updateCts?.Cancel();
        _updateCts?.Dispose();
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
        LayoutPage.CancelWalk();
        LayoutPage.CancelSelectionLight();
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
        TestPattern.Identify => "Identify: the light blinks white for a few seconds.",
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
            else if (string.IsNullOrWhiteSpace(model.LanDeviceId) && model.Address.Trim() == address &&
                     (string.IsNullOrWhiteSpace(model.Sku) || string.IsNullOrWhiteSpace(info.Sku) ||
                      string.Equals(model.Sku.Trim(), info.Sku.Trim(), StringComparison.OrdinalIgnoreCase)))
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
        if (TestingDevice == device && !IsSyncing && !IsStaticFrameOwned(device))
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

        // A snapshot replaced before the UI got to it was never shown: its preview buffer can be reused.
        if (Interlocked.Exchange(ref _latest, snapshot) is { Frame: { } skipped })
        {
            Host.Engine.ReturnPreviewFrame(skipped);
        }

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
            Host.Engine.ReturnPreviewFrame(snapshot?.Frame);
            return;
        }

        var now = Environment.TickCount64;
        var statusDue = now - _lastStatusUpdate >= StatusIntervalMs;
        if (statusDue)
        {
            _lastStatusUpdate = now;
        }

        var showPreview = IsPreviewPageVisible;
        var trayVisible = IsTrayFlyoutVisible;
        var needVisualColors = showPreview || statusDue || CurrentPage is AppPage.Lights or AppPage.Ambient || trayVisible;
        if (!statusDue && !needVisualColors)
        {
            Host.Engine.ReturnPreviewFrame(snapshot.Frame);
            return;
        }

        var byId = snapshot.Devices.ToDictionary(d => d.DeviceId);
        var pushVisualColors = showPreview || CurrentPage is AppPage.Lights or AppPage.Ambient || trayVisible;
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

                if (pushVisualColors)
                {
                    device.ApplyVisualColors(state.VisualColors);
                }
            }
            else if (statusDue)
            {
                // The engine dropped this light (turned off on its card, or its address was cleared): don't keep
                // showing it as connected with its last colours.
                var reason = !device.Enabled ? "Turned off in Sparkie"
                    : string.IsNullOrWhiteSpace(device.Address) ? "Needs an address"
                    : null;
                if (reason is not null && (device.StatusText != reason || device.State is not null || device.VisualColors.Count > 0))
                {
                    device.ClearRuntime(reason);
                    _visualColors.Remove(device.Id);
                }
            }
        }

        VisualColorsChanged?.Invoke();

        if (trayVisible)
        {
            UpdateScreenStrip(snapshot, byId);
        }

        if (statusDue)
        {
            CaptureError = snapshot.CaptureError;
            CaptureNotice = snapshot.CaptureError is null ? snapshot.CaptureNotice : null;
            var facts = snapshot.CaptureError is null ? SplitFacts(snapshot.CaptureDescription) : [];
            if (!facts.SequenceEqual(CaptureFacts))
            {
                CaptureFacts = facts;
            }

            var details = snapshot.CaptureError is null ? BuildDetailFacts(snapshot, facts) : [];
            if (!details.SequenceEqual(DetailFacts))
            {
                DetailFacts = details;
            }

            RateText = snapshot.CaptureError is null
                ? string.Create(CultureInfo.InvariantCulture, $"Lights {snapshot.LoopFps:0} fps · screen {snapshot.CaptureFps:0} fps · {snapshot.ProcessMilliseconds:0.0} ms per frame")
                : string.Empty;
            UpdateSyncSummary();
        }

        if (showPreview)
        {
            // Frames only come while a preview is on screen; keep the last one rather than blanking it. The previews
            // copy a new frame's pixels as soon as they get it, so the one it replaces can go back to the engine.
            if (snapshot.Frame is not null || snapshot.CaptureError is not null)
            {
                var shown = Preview.Frame;
                Preview.Frame = snapshot.Frame;
                if (shown is not null && !ReferenceEquals(shown, snapshot.Frame))
                {
                    Host.Engine.ReturnPreviewFrame(shown);
                }
            }

            Preview.Content = snapshot.Content;
            Preview.ScreenAverage = snapshot.ScreenAverage;
            RebuildLayers(byId);
        }
        else
        {
            Host.Engine.ReturnPreviewFrame(snapshot.Frame);
        }
    }

    private void UpdateScreenStrip(EngineSnapshot snapshot, Dictionary<string, DeviceSnapshot> byId)
    {
        if (SettingsPage.SyncMode == SyncMode.All && snapshot.ScreenAverage is { } average)
        {
            var single = NextStripBuffer(1);
            single[0] = average;
            ScreenStripColors = single;
            return;
        }

        var total = 0;
        foreach (var device in Devices)
        {
            if (device.Enabled && byId.TryGetValue(device.Id, out var state))
            {
                total += state.VisualColors.Count;
            }
        }

        if (total == 0)
        {
            if (ScreenStripColors.Count != 0)
            {
                ScreenStripColors = [];
            }

            return;
        }

        var count = Math.Min(total, MaxScreenStripColors);
        var strip = NextStripBuffer(count);
        var index = 0;
        var target = 0;
        foreach (var device in Devices)
        {
            if (!device.Enabled || !byId.TryGetValue(device.Id, out var state))
            {
                continue;
            }

            var colors = state.VisualColors;
            for (var i = 0; i < colors.Count && target < count; i++, index++)
            {
                // Sample evenly: slot `target` takes the colour at position target * total / count.
                if ((long)target * total / count == index)
                {
                    strip[target++] = colors[i];
                }
            }
        }

        ScreenStripColors = strip;
    }

    /// <summary>Returns whichever of the two strip buffers isn't on screen, resized only when the length changes.</summary>
    private Rgb[] NextStripBuffer(int length)
    {
        var useA = !ReferenceEquals(_screenStripColors, _stripBufferA);
        ref var buffer = ref useA ? ref _stripBufferA : ref _stripBufferB;
        if (buffer is null || buffer.Length != length)
        {
            buffer = new Rgb[length];
        }

        return buffer;
    }

    private string[] BuildDetailFacts(EngineSnapshot snapshot, IReadOnlyList<string> captureFacts)
    {
        var details = new string[captureFacts.Count + 4];
        for (var i = 0; i < captureFacts.Count; i++)
        {
            details[i] = captureFacts[i];
        }

        var n = captureFacts.Count;
        details[n] = string.Create(CultureInfo.InvariantCulture, $"Screen {snapshot.CaptureFps:0} fps");
        details[n + 1] = string.Create(CultureInfo.InvariantCulture, $"Lights updated {snapshot.LoopFps:0}×/s");
        details[n + 2] = string.Create(CultureInfo.InvariantCulture, $"Colour work {snapshot.ProcessMilliseconds:0.0} ms");
        details[n + 3] = !SettingsPage.LetterboxDetection ? "Black-bar detection off"
            : snapshot.Content != RectN.Full ? "Black bars trimmed"
            : "No black bars";
        return details;
    }

    /// <summary>Capture descriptions list their facts separated by " · ".</summary>
    private static string[] SplitFacts(string description) =>
        description.Split(" · ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public void RefreshLightingStatus() => UpdateSyncSummary();

    private void UpdateSyncSummary()
    {
        if (!IsSyncing)
        {
            LightsSummary = string.Empty;
            SyncHealth = null;
            SyncHeadline = OffHeadline;
            TrayHeadline = TrayOffHeadline;
            OnPropertyChanged(nameof(SyncSummary));
            AmbientPage?.NotifyState();
            return;
        }

        var active = Devices.Where(d => d.Enabled && !string.IsNullOrWhiteSpace(d.Address)).ToList();
        var running = active.Count(d => d.State == OutputState.Running);
        var lighting = Host.Config.Lighting;
        if (active.Count == 0)
        {
            SyncHeadline = "No lights to send to — add one on the Lights page";
        }
        else if (running == 0)
        {
            SyncHeadline = $"Connecting to {active.Count} {(active.Count == 1 ? "light" : "lights")}…";
        }
        else if (lighting.Mode == LightingMode.SolidColor)
        {
            SyncHeadline = $"{running} {(running == 1 ? "light" : "lights")} showing {lighting.SolidColor.ToHex()}";
        }
        else if (lighting.Mode == LightingMode.Scene)
        {
            SyncHeadline = $"{running} {(running == 1 ? "light" : "lights")} playing {LightingScenes.Find(lighting.SceneId).Name}";
        }
        else
        {
            SyncHeadline = running == active.Count
                ? $"{active.Count} {(active.Count == 1 ? "light" : "lights")} following your screen"
                : $"{running} of {active.Count} lights following your screen";
        }

        TrayHeadline = "On · " + SyncHeadline;
        LightsSummary = active.Count == 0
            ? "no lights to send to"
            : $"{running} of {active.Count} {(active.Count == 1 ? "light" : "lights")} connected";
        SyncHealth = active.Count > 0 && running == active.Count ? OutputState.Running
            : running == 0 && active.Count > 0 && active.All(d => d.State == OutputState.Unavailable) ? OutputState.Unavailable
            : OutputState.Connecting;
        OnPropertyChanged(nameof(SyncSummary));
        AmbientPage?.NotifyState();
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
