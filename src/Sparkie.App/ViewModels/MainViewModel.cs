using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Avalonia.Threading;
using Sparkie.App.Controls;
using Sparkie.App.Services;
using Sparkie.Core.Capture;
using Sparkie.Core.Cloud;
using Sparkie.Core.Color;
using Sparkie.Core.Config;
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

/// <summary>Effective lighting mode distribution across enabled addressed devices (or global mode when none are active).</summary>
public readonly record struct EffectiveLightingSummary(
    int ScreenSyncCount,
    int SolidColorCount,
    int SceneCount,
    int GradientCount = 0,
    int HardwareMetricCount = 0,
    int DeviceSceneCount = 0)
{
    public int AmbientCount => SolidColorCount + GradientCount + SceneCount + HardwareMetricCount + DeviceSceneCount;

    public int TotalCount => ScreenSyncCount + SolidColorCount + GradientCount + SceneCount + HardwareMetricCount + DeviceSceneCount;

    public bool IsUniformScreenSync => ScreenSyncCount > 0 && SolidColorCount == 0 && GradientCount == 0 && SceneCount == 0 && HardwareMetricCount == 0 && DeviceSceneCount == 0;

    public bool IsUniformSolidColor => SolidColorCount > 0 && ScreenSyncCount == 0 && GradientCount == 0 && SceneCount == 0 && HardwareMetricCount == 0 && DeviceSceneCount == 0;

    public bool IsUniformGradient => GradientCount > 0 && ScreenSyncCount == 0 && SolidColorCount == 0 && SceneCount == 0 && HardwareMetricCount == 0 && DeviceSceneCount == 0;

    public bool IsUniformScene => SceneCount > 0 && ScreenSyncCount == 0 && SolidColorCount == 0 && GradientCount == 0 && HardwareMetricCount == 0 && DeviceSceneCount == 0;

    public bool IsUniformHardwareMetric => HardwareMetricCount > 0 && ScreenSyncCount == 0 && SolidColorCount == 0 && GradientCount == 0 && SceneCount == 0 && DeviceSceneCount == 0;

    public bool IsUniformDeviceScene => DeviceSceneCount > 0 && ScreenSyncCount == 0 && SolidColorCount == 0 && GradientCount == 0 && SceneCount == 0 && HardwareMetricCount == 0;

    public bool IsMixed => TotalCount > 0 && !IsUniformScreenSync && !IsUniformSolidColor && !IsUniformGradient && !IsUniformScene && !IsUniformHardwareMetric && !IsUniformDeviceScene;

    public LightingMode? UniformMode => IsUniformScreenSync ? LightingMode.ScreenSync
        : IsUniformSolidColor ? LightingMode.SolidColor
        : IsUniformGradient ? LightingMode.Gradient
        : IsUniformScene ? LightingMode.Scene
        : IsUniformHardwareMetric ? LightingMode.HardwareMetric
        : IsUniformDeviceScene ? LightingMode.DeviceScene
        : null;
}

public enum BannerSeverity
{
    Info,
    Success,
    Warning,
    Error,
}

public sealed record ClearedOverrideEntry(string DeviceId, string FallbackTitle, LightingSettings Override);

public sealed record ClearedOverridesSnapshot(
    IReadOnlyList<ClearedOverrideEntry> Overrides,
    LightingMode? PreviousSharedMode,
    LightingSettings? PreviousSharedLighting = null,
    bool? WasRunning = null,
    string? ActionSummary = null);

/// <summary>Owns the editable config, starts and stops sync, and fans engine snapshots out to the pages.</summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable, IAsyncDisposable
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

    /// <summary>Minimum interval between UI exception banner updates so repeated errors don't flood the banner.</summary>
    internal static readonly TimeSpan UiExceptionCooldown = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan GateDrainTimeout = TimeSpan.FromMilliseconds(500);

    private readonly DispatcherTimer _applyTimer;
    private readonly DispatcherTimer _saveTimer;
    private readonly DispatcherTimer _testStatusTimer;
    private readonly DispatcherTimer _testUpdateTimer;
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly SemaphoreSlim _testGate = new(1, 1);
    private readonly Lock _saveQueueLock = new();
    private Task _pendingSaveTask = Task.CompletedTask;
    private long _saveSequence;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Action<LanDeviceInfo> _lanDeviceDiscovered;
    private readonly Action _lanListenStateChanged;
    private readonly Action _displaysChanged;
    private readonly Action<string?> _configSaveResult;
    private readonly Dictionary<string, (RectN?[] Zones, RectN?[]? PlacementZones, int[]? Leaders, DevicePhysicalLayout PhysicalLayout, int[]? ExcludedSegments)> _zones = [];
    private readonly Dictionary<string, IReadOnlyList<Rgb>> _visualColors = [];
    private readonly Dictionary<string, DeviceSnapshot> _snapshotDevices = [];
    private readonly HashSet<DeviceViewModel> _deviceLookup = new(ReferenceEqualityComparer.Instance);
    private readonly ColorProcessor _calibrationProcessor = new();
    private EngineSnapshot? _latest;
    private int _snapshotPosted;
    private long _lastUiExceptionTimestamp = long.MinValue;
    private bool _stopPending;
    private int _disposeStarted;
    private volatile bool _disposed;
    private string? _notice;
    private NoticeKind _activeNoticeKind;
    private BannerSeverity _bannerSeverity = BannerSeverity.Info;
    private int _queuedBannerCount;
    private string? _configLoadWarning;
    private bool _configLoadDismissed;
    private string? _configSaveWarning;
    private bool _configSaveDismissed;
    private string? _lanWarning;
    private bool _lanWarningDismissed;
    private string? _uiExceptionWarning;
    private bool _uiExceptionDismissed;
    private string? _powerOffWarning;
    private bool _powerOffWarningDismissed;
    private readonly List<string> _failedPowerOffDeviceIds = [];
    private readonly Dictionary<string, PowerOffResult> _failedPowerOffResults = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (TransportKind Transport, string Address)> _failedPowerOffEndpoints = new(StringComparer.Ordinal);
    private TimeSpan _powerOffTimeout = TimeSpan.FromSeconds(10);
    private bool _hasCustomPowerOffTimeout;
    private string? _syncStartError;
    private bool _captureErrorDismissed;
    private bool _capturePausedDismissed;
    private UpdateOutcome? _updateOutcome;
    private bool _updateOutcomeDismissed;
    private string? _noLightsNotice;
    private string? _allLightsDisabledNotice;
    private string? _generalNotice;
    private readonly HashSet<string> _sessionPoweredOffDeviceIds = new(StringComparer.Ordinal);
    private int _overrideUndoVersion;
    private long _lastStatusUpdate = -StatusIntervalMs;
    private DeviceViewModel? _calibrationDevice;
    private ClearedOverridesSnapshot? _clearedOverridesSnapshot;
    private ILightOutput? _calibrationOutput;
    private string? _calibrationKey;
    private Rgb? _calibrationReferenceColor;

    /// <summary>The tray strip's colours alternate between two reused arrays: no churn at 30 updates a second, and the
    /// reference still changes each time so the bound ColorStrip redraws.</summary>
    private Rgb[]? _stripBufferA;
    private Rgb[]? _stripBufferB;

    /// <summary>The tray colour strip shows at most this many colours, sampled evenly across every light.</summary>
    internal const int MaxScreenStripColors = 64;

    public MainViewModel(AppHost host)
    {
        Host = host;
        DetailFacts = [];
        SyncHeadline = OffHeadline;
        TrayHeadline = TrayOffHeadline;
        ShowZones = true;
        ScreenStripColors = [];
        if (host.Config.Devices.Count > 1)
        {
            var ordered = host.Config.Devices
                .Select((device, index) => (device, index))
                .OrderBy(x => x.device.SortOrder)
                .ThenBy(x => x.index)
                .Select(x => x.device)
                .ToList();
            host.Config.Devices.Clear();
            host.Config.Devices.AddRange(ordered);
        }

        Devices.CollectionChanged += OnDevicesCollectionChanged;

        for (var i = 0; i < host.Config.Devices.Count; i++)
        {
            var device = host.Config.Devices[i];
            device.SortOrder = i;
            Devices.Add(CreateDeviceViewModel(device));
        }

        SyncRoomGroups();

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
        LogPage = new LogPageViewModel(
            host.Log,
            Path.GetDirectoryName(host.LogPath ?? host.ConfigPath),
            CreateLogDiagnostics);

        SettingsPage.PropertyChanged += (_, e) =>
        {
            if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(SettingsPageViewModel.BrightnessPercent))
            {
                OnPropertyChanged(nameof(ActiveBrightnessPercent));
            }
        };
        AmbientPage.PropertyChanged += (_, e) =>
        {
            if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(AmbientPageViewModel.BrightnessPercent))
            {
                OnPropertyChanged(nameof(ActiveBrightnessPercent));
            }
        };

        _lanDeviceDiscovered = info => Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
            {
                OnLanDeviceSeen(info);
            }
        });
        _lanListenStateChanged = () => Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
            {
                OnLanListenStateChanged();
            }
        });
        _configSaveResult = _ =>
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                if (!_disposed)
                {
                    ApplyConfigSaveResult(Host.LastConfigSaveError);
                }
            }
            else
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_disposed)
                    {
                        ApplyConfigSaveResult(Host.LastConfigSaveError);
                    }
                });
            }
        };
        host.Engine.SnapshotReady += OnSnapshot;
        host.Lan.DeviceDiscovered += _lanDeviceDiscovered;
        host.Lan.ListenStateChanged += _lanListenStateChanged;
        host.ConfigSaveResult += _configSaveResult;
        _displaysChanged = () => Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
            {
                SettingsPage.RefreshMonitors();
            }
        });
        host.DisplaysChanged += _displaysChanged;
        _configLoadWarning = host.ConfigProblem;
        _lanWarning = host.LanProblem ?? host.Lan.ListenWarning;
        RefreshNotice();
        IsWindowVisible = true;
        CurrentPage = Devices.Count == 0 ? AppPage.Lights : AppPage.Sync;
        RebuildLayers();
        UpdatePreviewDemand();
        UpdateLogPageActive();
        UpdateAmbientPageActive();
    }

    public AppHost Host { get; }

    public ObservableCollection<DeviceViewModel> Devices { get; } = [];

    /// <summary>Flat list of devices populated only when no device has a room tag (avoids duplicate hidden visual trees).</summary>
    public ObservableCollection<DeviceViewModel> FlatDevices { get; } = [];

    /// <summary>Room-grouped devices populated when at least one device has a room tag.</summary>
    public ObservableCollection<DeviceRoomGroupViewModel> RoomGroups { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowFlatDevices))]
    public partial bool HasRoomGroups { get; private set; }

    public bool ShowFlatDevices => Devices.Count > 0 && !HasRoomGroups;

    public PreviewState Preview { get; }

    public SyncPageViewModel SyncPage { get; }

    public AmbientPageViewModel AmbientPage { get; }

    public DevicesPageViewModel LightsPage { get; }

    public LayoutPageViewModel LayoutPage { get; }

    public SettingsPageViewModel SettingsPage { get; }

    public LogPageViewModel LogPage { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentPageIndex), nameof(CurrentPageViewModel))]
    public partial AppPage CurrentPage { get; set; }

    partial void OnCurrentPageChanged(AppPage oldValue, AppPage newValue)
    {
        if (oldValue == AppPage.Layout && newValue != AppPage.Layout)
        {
            LayoutPage.ClearIdleSnapshot();
            _ = LayoutPage.CancelSegmentCalibrationAsync();
        }

        if (oldValue == AppPage.Lights && newValue != AppPage.Lights)
        {
            LightsPage.CommitPendingRoomDraft();
            _ = LightsPage.CloseSegmentFinderAsync();
            _ = LightsPage.CloseCalibrationAsync();
        }

        if (newValue == AppPage.Layout)
        {
            // Segment counts or runs may have been changed on the Lights page.
            LayoutPage.Refresh();
        }
        else if (newValue == AppPage.Settings)
        {
            SettingsPage.RefreshMonitors();
            if (SettingsPage.IsWindowTarget)
            {
                SettingsPage.RefreshWindowsIfIdle();
            }
        }
        else if (newValue == AppPage.Sync && SettingsPage.IsWindowTarget)
        {
            SettingsPage.RefreshWindowsIfIdle();
        }

        UpdatePreviewDemand();
        UpdateLogPageActive();
        UpdateAmbientPageActive();
        if (IsPreviewPageVisible)
        {
            RebuildLayers();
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

    [ObservableProperty]
    public partial bool IsSyncing { get; private set; }

    partial void OnIsSyncingChanged(bool value)
    {
        NotifyModeStateChanged();
        UpdateSyncSummary();
    }

    private EffectiveLightingSummary CountEffectiveModes()
    {
        int sync = 0, solid = 0, gradient = 0, scene = 0, hardware = 0, deviceScene = 0;
        for (var i = 0; i < Devices.Count; i++)
        {
            var device = Devices[i];
            if (!device.Enabled || device.IsSessionPoweredOff || string.IsNullOrWhiteSpace(device.Address))
            {
                continue;
            }

            switch (device.EffectiveLightingMode)
            {
                case LightingMode.SolidColor:
                    solid++;
                    break;
                case LightingMode.Gradient:
                    gradient++;
                    break;
                case LightingMode.Scene:
                    scene++;
                    break;
                case LightingMode.HardwareMetric:
                    hardware++;
                    break;
                case LightingMode.DeviceScene:
                    deviceScene++;
                    break;
                default:
                    sync++;
                    break;
            }
        }

        if (sync == 0 && solid == 0 && gradient == 0 && scene == 0 && hardware == 0 && deviceScene == 0)
        {
            return Host.Config.Lighting.Mode switch
            {
                LightingMode.SolidColor => new EffectiveLightingSummary(0, 1, 0),
                LightingMode.Gradient => new EffectiveLightingSummary(0, 0, 0, 1),
                LightingMode.Scene => new EffectiveLightingSummary(0, 0, 1),
                LightingMode.HardwareMetric => new EffectiveLightingSummary(0, 0, 0, 0, 1),
                LightingMode.DeviceScene => new EffectiveLightingSummary(0, 0, 0, 0, 0, 1),
                _ => new EffectiveLightingSummary(1, 0, 0),
            };
        }

        return new EffectiveLightingSummary(sync, solid, scene, gradient, hardware, deviceScene);
    }

    internal void NotifyGoveeApiKeyChanged()
    {
        AmbientPage.OnGoveeApiKeyChanged();
        LightsPage.OnGoveeApiKeyChanged();
    }

    public EffectiveLightingSummary EffectiveLightingSummary => CountEffectiveModes();

    public bool HasAnyLightingOverrides => Devices.Any(static d => d.HasLightingOverride);

    public int LightingOverrideCount => Devices.Count(static d => d.HasLightingOverride);

    public bool HasScreenSyncLights => EffectiveLightingSummary.ScreenSyncCount > 0;

    public bool HasAmbientLights => EffectiveLightingSummary.AmbientCount > 0;

    public bool IsMixedMode => EffectiveLightingSummary.IsMixed;

    /// <summary>
    /// True when the engine is running with both screen sync and ambient lights active. Unlike <see cref="IsMixedMode"/>,
    /// solid colour lights next to scene lights don't count: the Live sync button still switches those to sync.
    /// </summary>
    public bool IsMixedActive => IsScreenSyncActive && IsAmbientActive;

    public string FormatOverrideClearMessage(string targetAction)
    {
        var overridden = new List<string>();
        foreach (var device in Devices)
        {
            if (device.HasLightingOverride)
            {
                overridden.Add(device.Title);
            }
        }

        return overridden.Count switch
        {
            0 => $"{targetAction}.",
            1 => $"{targetAction} will clear 1 custom override ({overridden[0]}).",
            2 => $"{targetAction} will clear 2 custom overrides ({overridden[0]}, {overridden[1]}).",
            _ => $"{targetAction} will clear {overridden.Count} custom overrides.",
        };
    }

    public LightingMode? ActiveLightingMode
    {
        get
        {
            if (!IsSyncing)
            {
                return null;
            }

            var summary = EffectiveLightingSummary;
            if (summary.UniformMode is { } uniform)
            {
                return uniform;
            }

            if (summary.AmbientCount > 0 && summary.ScreenSyncCount == 0)
            {
                var firstAmbient = Devices.FirstOrDefault(d => d.Enabled && !string.IsNullOrWhiteSpace(d.Address));
                return firstAmbient?.EffectiveLightingMode ?? Host.Config.Lighting.Mode;
            }

            return Host.Config.Lighting.Mode;
        }
    }

    /// <summary>True when the engine is running and at least one active light uses screen sync.</summary>
    public bool IsScreenSyncActive => IsSyncing && HasScreenSyncLights;

    /// <summary>True when the engine is running and at least one active light uses an ambient mode (solid colour or scene).</summary>
    public bool IsAmbientActive => IsSyncing && HasAmbientLights;

    /// <summary>True when the engine is running with ambient lighting only (no active light in screen sync).</summary>
    public bool IsAmbientOnlyActive => IsSyncing && HasAmbientLights && !HasScreenSyncLights;

    [ObservableProperty]
    public partial bool IsBusy { get; private set; }

    partial void OnIsBusyChanged(bool value) => RefreshPowerOffStates();

    /// <summary>Maximum time to wait for a single light's hardware power-off command (overridable in tests).</summary>
    internal TimeSpan PowerOffTimeout
    {
        get => _powerOffTimeout;
        set
        {
            _powerOffTimeout = value;
            _hasCustomPowerOffTimeout = true;
            Host.Engine.PowerOffTimeout = value;
        }
    }

    public bool HasAddressableLights => Devices.Any(d => d.HasAddress);

    public bool IsPoweringOffAny => Devices.Any(d => d.IsPoweringOff);

    public bool CanPowerOffAllLights => !IsBusy && !IsPoweringOffAny && HasAddressableLights;

    public string PowerOffAllToolTip => IsPoweringOffAny
        ? "Powering off lights…"
        : !HasAddressableLights
            ? "Add a light with an address to power off"
            : IsBusy
                ? "Available once Sparkie has finished starting or stopping"
                : "Stop lighting and turn all lights physically off";

    /// <summary>Native tray menu action label reflecting the active lighting mode.</summary>
    public string SyncButtonText => !IsSyncing ? "Start sync"
        : IsMixedMode ? "Stop lighting"
        : IsScreenSyncActive ? "Stop sync"
        : "Stop ambient";

    /// <summary>The Live sync power button's label: "Mixed on" when sync and ambient lights run together, "Sync on" when screen sync is active, "Switch to sync" during ambient-only lighting, or "Sync off" when idle.</summary>
    public string PowerButtonText => !IsSyncing ? "Sync off"
        : IsMixedActive ? "Mixed on"
        : IsScreenSyncActive ? "Sync on"
        : "Switch to sync";

    /// <summary>Tooltip for <see cref="Controls.SyncPowerButton"/> reflecting the exact action across idle, screen-sync, ambient-only, and mixed states.</summary>
    public string PowerButtonToolTip => !IsSyncing
        ? (HasScreenSyncLights && HasAmbientLights
            ? "Turn lighting on. (Ctrl+Shift+S)"
            : "Turn screen sync on. (Ctrl+Shift+S)")
        : IsMixedActive
            ? "Turn all active lights off and return them to normal. (Ctrl+Shift+S)"
            : IsAmbientOnlyActive
                ? "Switch your lights from ambient lighting back to live screen sync. (Ctrl+Shift+S)"
                : "Turn screen sync off and return your lights to normal. (Ctrl+Shift+S)";

    /// <summary>System tray icon tooltip reflecting whether screen sync, ambient, or mixed lighting is running, or whether capture is interrupted.</summary>
    public string TrayToolTipText => !IsSyncing ? "Sparkie · Off"
        : IsCaptureError ? (IsMixedMode ? "Sparkie · Mixed · Screen capture problem" : "Sparkie · Screen capture problem")
        : IsCapturePaused ? (IsMixedMode ? "Sparkie · Mixed · Capture paused" : "Sparkie · Capture paused")
        : IsMixedMode ? "Sparkie · Mixed lighting on"
        : IsScreenSyncActive ? "Sparkie · Screen sync on"
        : "Sparkie · Ambient on";

    /// <summary>Accessible name for the Sync navigation-rail dot reflecting active, paused, or errored capture.</summary>
    public string SyncActiveDotAutomationName => IsCaptureError ? "Screen sync error"
        : IsCapturePaused ? "Screen sync paused"
        : "Screen sync active";

    public string SyncPreviewOverlayTitle => IsAmbientOnlyActive
        ? "Ambient lighting is active"
        : "Sync is off";

    public string SyncPreviewOverlayCaption => IsAmbientOnlyActive
        ? "Turn sync on to switch lights back to your screen."
        : "Turn sync on to see your screen here.";

    /// <summary>Overlay explanation shown over Live preview when ambient lighting is driving all lights.</summary>
    public string AmbientPreviewOverlayText => ActiveLightingMode switch
    {
        LightingMode.Scene => "Your lights are playing an ambient scene. Switch to live sync to follow your screen.",
        LightingMode.Gradient => "Your lights are showing a static gradient. Switch to live sync to follow your screen.",
        LightingMode.DeviceScene => "Your lights are playing their own scene. Switch to live sync to follow your screen.",
        LightingMode.HardwareMetric => $"Your lights are showing {DescribeActiveHardwareMetric()}. Switch to live sync to follow your screen.",
        _ => "Your lights are showing a solid colour. Switch to live sync to follow your screen.",
    };

    /// <summary>The sensor the active lights show, which per-light overrides can make a different one than the shared setting.</summary>
    private string DescribeActiveHardwareMetric()
    {
        HardwareMetricKind? shown = null;
        foreach (var device in Devices)
        {
            if (!device.Enabled || device.IsSessionPoweredOff || !device.HasAddress || device.EffectiveLightingMode != LightingMode.HardwareMetric)
            {
                continue;
            }

            var metric = (device.EffectiveLighting.HardwareMetric ?? new HardwareMetricSettings()).Metric;
            if (shown is { } other && other != metric)
            {
                return "hardware sensors";
            }

            shown = metric;
        }

        return HardwareMetricSettings.GetDisplayName(shown ?? (Host.Config.Lighting.HardwareMetric ?? new HardwareMetricSettings()).Metric);
    }

    /// <summary>Software brightness for the active mode: ambient brightness during ambient-only lighting, screen sync brightness otherwise.</summary>
    public double ActiveBrightnessPercent
    {
        get => IsAmbientOnlyActive ? AmbientPage.BrightnessPercent : SettingsPage.BrightnessPercent;
        set
        {
            if (IsAmbientOnlyActive)
            {
                AmbientPage.BrightnessPercent = value;
            }
            else
            {
                SettingsPage.BrightnessPercent = value;
            }
        }
    }

    /// <summary>The global lighting mode (Live sync, Solid colour, or Scenes).</summary>
    public LightingMode LightingMode => Host.Config.Lighting.Mode;

    public bool ClearAllLightingOverrides(bool notify = true)
    {
        var any = false;
        foreach (var device in Devices)
        {
            if (device.ClearLightingOverride(notify: false))
            {
                any = true;
            }
        }

        if (any && notify)
        {
            ConfigChanged();
            if (IsSyncing)
            {
                Host.Engine.UpdateConfig(BuildEngineConfigSnapshot());
            }

            RefreshLightingStatus();
        }

        return any;
    }

    /// <summary>Monotonically incremented whenever a new undo snapshot is recorded, so auto-dismiss timers restart.</summary>
    public int OverrideUndoVersion => _overrideUndoVersion;

    /// <summary>True when a recently cleared set of per-light overrides can be restored via Undo.</summary>
    public bool IsOverrideUndoVisible => _clearedOverridesSnapshot is { Overrides.Count: > 0 };

    /// <summary>Plain-language summary of the cleared per-light overrides available to undo.</summary>
    public string OverrideUndoText
    {
        get
        {
            var snapshot = _clearedOverridesSnapshot;
            if (snapshot is null || snapshot.Overrides.Count == 0)
            {
                return string.Empty;
            }

            var names = new List<string>(snapshot.Overrides.Count);
            foreach (var entry in snapshot.Overrides)
            {
                var device = Devices.FirstOrDefault(d => string.Equals(d.Id, entry.DeviceId, StringComparison.Ordinal));
                names.Add(device?.Title ?? entry.FallbackTitle);
            }

            var clearedDetail = names.Count == 1
                ? $"Cleared 1 custom override ({names[0]})."
                : $"Cleared {names.Count} custom overrides ({string.Join(", ", names)}).";

            return string.IsNullOrWhiteSpace(snapshot.ActionSummary)
                ? clearedDetail
                : $"{snapshot.ActionSummary} {clearedDetail}";
        }
    }

    /// <summary>Captures a deep snapshot of all current per-light overrides, optional shared lighting settings, and running state before they are cleared.</summary>
    public ClearedOverridesSnapshot? CaptureOverridesSnapshot(
        LightingMode? previousSharedMode = null,
        string? actionSummary = null,
        bool captureSharedLighting = true) =>
        CaptureOverridesSnapshot(Devices, previousSharedMode, actionSummary, captureSharedLighting);

    /// <summary>Captures a deep snapshot of the specified per-light overrides, optional shared lighting settings, and running state before they are cleared.</summary>
    public ClearedOverridesSnapshot? CaptureOverridesSnapshot(
        IEnumerable<DeviceViewModel> devices,
        LightingMode? previousSharedMode = null,
        string? actionSummary = null,
        bool captureSharedLighting = true)
    {
        var entries = new List<ClearedOverrideEntry>();
        foreach (var device in devices)
        {
            if (device.Model.LightingOverride is { } lightingOverride)
            {
                entries.Add(new ClearedOverrideEntry(device.Id, device.Title, lightingOverride.Clone()));
            }
        }

        return entries.Count > 0
            ? new ClearedOverridesSnapshot(
                entries,
                previousSharedMode,
                captureSharedLighting ? Host.Config.Lighting.Clone() : null,
                IsSyncing,
                actionSummary)
            : null;
    }

    /// <summary>Records an active override-clear undo snapshot shared across the main window and tray flyout.</summary>
    public void SetOverrideUndoSnapshot(ClearedOverridesSnapshot? snapshot)
    {
        _clearedOverridesSnapshot = snapshot is { Overrides.Count: > 0 } ? snapshot : null;
        if (_clearedOverridesSnapshot is not null)
        {
            _overrideUndoVersion++;
            OnPropertyChanged(nameof(OverrideUndoVersion));
        }

        NotifyOverrideUndoChanged();
    }

    /// <summary>Discards any active override-clear undo snapshot.</summary>
    [RelayCommand]
    public void DismissOverrideUndo() => ClearOverrideUndoSnapshot();

    /// <summary>Discards any active override-clear undo snapshot.</summary>
    public void ClearOverrideUndoSnapshot()
    {
        if (_clearedOverridesSnapshot is null)
        {
            return;
        }

        _clearedOverridesSnapshot = null;
        NotifyOverrideUndoChanged();
    }

    /// <summary>Removes entries for devices that no longer exist from the active override undo snapshot.</summary>
    public void PruneOverrideUndoSnapshot()
    {
        var snapshot = _clearedOverridesSnapshot;
        if (snapshot is null)
        {
            return;
        }

        var remaining = new List<ClearedOverrideEntry>(snapshot.Overrides.Count);
        foreach (var entry in snapshot.Overrides)
        {
            if (Devices.Any(d => string.Equals(d.Id, entry.DeviceId, StringComparison.Ordinal)))
            {
                remaining.Add(entry);
            }
        }

        if (remaining.Count == 0)
        {
            ClearOverrideUndoSnapshot();
            return;
        }

        if (remaining.Count != snapshot.Overrides.Count)
        {
            _clearedOverridesSnapshot = snapshot with { Overrides = remaining };
        }

        NotifyOverrideUndoChanged();
    }

    /// <summary>
    /// Captures a full undo snapshot before clearing all per-light overrides, applies the requested
    /// shared lighting mode and optional shared lighting edits, starts or updates the engine, and
    /// records the undo snapshot if any overrides were cleared.
    /// </summary>
    public Task ApplySharedLightingClearingOverridesAsync(
        LightingMode mode,
        bool startIfStopped,
        Action<LightingSettings>? mutateSharedLighting = null,
        string? actionSummary = null)
    {
        if (_disposed)
        {
            return Task.CompletedTask;
        }

        var lighting = Host.Config.Lighting;
        var previousMode = lighting.Mode;
        var snapshot = CaptureOverridesSnapshot(
            previousSharedMode: previousMode != mode ? previousMode : null,
            actionSummary: actionSummary,
            captureSharedLighting: true);
        var cleared = ClearAllLightingOverrides(notify: false);
        var modeChanged = cleared || lighting.Mode != mode;
        if (!modeChanged && mutateSharedLighting is null && !startIfStopped)
        {
            return Task.CompletedTask;
        }

        lighting.Mode = mode;
        mutateSharedLighting?.Invoke(lighting);
        ConfigChanged();

        Task task;
        if (IsSyncing)
        {
            Host.Engine.UpdateConfig(BuildEngineConfigSnapshot());
            RefreshLightingStatus();
            if (modeChanged)
            {
                SyncStateChanged?.Invoke();
            }

            task = Task.CompletedTask;
        }
        else
        {
            RefreshLightingStatus();
            task = startIfStopped ? StartSyncAsync() : Task.CompletedTask;
        }

        if (cleared && snapshot is not null)
        {
            SetOverrideUndoSnapshot(snapshot);
        }
        else if (modeChanged || mutateSharedLighting is not null)
        {
            ClearOverrideUndoSnapshot();
        }

        return task;
    }

    /// <summary>Restores the prior shared lighting settings, every cleared per-light override, and prior running state.</summary>
    public bool UndoClearedOverrides()
    {
        // While sync is starting or stopping, the running state can't be put back yet: keep the undo for afterwards.
        var snapshot = _clearedOverridesSnapshot;
        if (_disposed || IsBusy || snapshot is null)
        {
            return false;
        }

        var (restored, targetRunning) = RestoreOverridesSnapshotCore(snapshot);
        if (!restored)
        {
            return false;
        }

        if (targetRunning is bool shouldRun && shouldRun != IsSyncing)
        {
            _ = shouldRun ? StartSyncAsync() : StopSyncAsync();
        }

        return true;
    }

    /// <summary>Async command used by <see cref="Controls.UndoBar"/> to restore overrides, shared lighting, and running state.</summary>
    [RelayCommand]
    public async Task UndoClearedOverridesAsync()
    {
        if (_disposed || IsBusy || _clearedOverridesSnapshot is null)
        {
            return;
        }

        if (!await TryEnterGateAsync(_syncGate))
        {
            return;
        }

        bool restored;
        bool? targetRunning;
        var shouldNotifySyncState = false;
        try
        {
            var snapshot = _clearedOverridesSnapshot;
            if (_disposed || IsBusy || snapshot is null)
            {
                return;
            }

            (restored, targetRunning) = RestoreOverridesSnapshotCore(snapshot);
            if (!restored)
            {
                return;
            }

            shouldNotifySyncState = IsSyncing && targetRunning != false;
        }
        finally
        {
            ReleaseGate(_syncGate);
        }

        if (targetRunning is bool shouldRun && shouldRun != IsSyncing)
        {
            if (shouldRun)
            {
                await StartSyncAsync();
            }
            else
            {
                await StopSyncAsync();
            }

            RefreshLightingStatus();
            AmbientPage?.SyncControlsFromTarget();
        }
        else if (shouldNotifySyncState)
        {
            NotifySyncStateChanged();
        }
    }

    private (bool Restored, bool? TargetRunning) RestoreOverridesSnapshotCore(ClearedOverridesSnapshot snapshot)
    {
        ClearOverrideUndoSnapshot();

        var sharedChanged = false;
        if (snapshot.PreviousSharedLighting is { } previousShared)
        {
            Host.Config.Lighting = previousShared.Clone();
            sharedChanged = true;
        }
        else if (snapshot.PreviousSharedMode is { } previousMode && Host.Config.Lighting.Mode != previousMode)
        {
            Host.Config.Lighting.Mode = previousMode;
            sharedChanged = true;
        }

        var restoredAny = false;
        foreach (var entry in snapshot.Overrides)
        {
            var device = Devices.FirstOrDefault(d => string.Equals(d.Id, entry.DeviceId, StringComparison.Ordinal));
            if (device is null)
            {
                continue;
            }

            device.SetLightingOverride(entry.Override.Clone(), notify: false);
            restoredAny = true;
        }

        var runningWillChange = snapshot.WasRunning is bool shouldRun && shouldRun != IsSyncing;
        if (!restoredAny && !sharedChanged && !runningWillChange)
        {
            return (false, null);
        }

        ConfigChanged();
        if (IsSyncing && snapshot.WasRunning != false)
        {
            Host.Engine.UpdateConfig(BuildEngineConfigSnapshot());
        }

        RefreshLightingStatus();
        AmbientPage?.SyncControlsFromTarget();
        return (true, snapshot.WasRunning);
    }

    private void NotifyOverrideUndoChanged()
    {
        OnPropertyChanged(nameof(IsOverrideUndoVisible));
        OnPropertyChanged(nameof(OverrideUndoText));
        SyncPage?.NotifyOverrideUndoChanged();
        AmbientPage?.NotifyOverrideUndoChanged();
    }

    /// <summary>Plain-language status for the Live sync header, such as "3 lights following your screen".</summary>
    [ObservableProperty]
    public partial string SyncHeadline { get; private set; }
    /// <summary>The tray flyout's status line: "On · 3 lights following your screen" or the off wording.</summary>
    [ObservableProperty]
    public partial string TrayHeadline { get; private set; }

    /// <summary>Highest-priority active warning or notice shown at the top of the window.</summary>
    public string? Notice
    {
        get => _notice;
        set
        {
            _generalNotice = value;
            RefreshNotice();
        }
    }

    public bool HasNotice => !string.IsNullOrEmpty(Notice);

    /// <summary>True when any global banner (update or runtime notice) is active at the top of the window.</summary>
    public bool HasBanner => _activeNoticeKind != NoticeKind.None;

    /// <summary>True when the active top banner is the update availability/progress banner.</summary>
    public bool IsUpdateBannerActive => _activeNoticeKind is NoticeKind.UpdateInProgress or NoticeKind.UpdateAvailable;

    /// <summary>True when the active top banner is a runtime notice or update outcome banner.</summary>
    public bool IsNoticeBannerActive => HasBanner && !IsUpdateBannerActive;

    /// <summary>Semantic severity of the active global banner.</summary>
    public BannerSeverity BannerSeverity => _bannerSeverity;

    public bool IsBannerInfo => _bannerSeverity == BannerSeverity.Info;

    public bool IsBannerSuccess => _bannerSeverity == BannerSeverity.Success;

    public bool IsBannerWarning => _bannerSeverity == BannerSeverity.Warning;

    public bool IsBannerError => _bannerSeverity == BannerSeverity.Error;

    /// <summary>Number of additional undismissed banners waiting behind the active banner.</summary>
    public int QueuedBannerCount => _queuedBannerCount;

    public bool HasQueuedBanners => _queuedBannerCount > 0;

    public string QueuedBannersText => _queuedBannerCount > 0 ? $"+{_queuedBannerCount} more" : string.Empty;

    public string QueuedBannersWaitingText => _queuedBannerCount == 1 ? "1 waiting" : $"{_queuedBannerCount} waiting";

    public string QueuedBannersAutomationName => _queuedBannerCount == 1
        ? "Show 1 queued notice"
        : $"Show {_queuedBannerCount} queued notices";

    /// <summary>Ordered lower-priority active notices waiting behind the top banner.</summary>
    public ObservableCollection<QueuedBannerItem> QueuedBanners { get; } = [];

    /// <summary>True when the active warning supports a direct Retry action (config save failure, contested UDP 4002, or failed/retryable update outcome).</summary>
    public bool CanRetryNotice => CanRetryNoticeKind(_activeNoticeKind);

    /// <summary>Label for the banner's retry button.</summary>
    public string NoticeRetryText => GetNoticeRetryText(_activeNoticeKind);

    /// <summary>True when the active notice is an update outcome and there is an update error to show inline.</summary>
    public bool ShowNoticeUpdateError => ShowsNoticeUpdateError(_activeNoticeKind);

    /// <summary>True while a banner retry action is running in the background.</summary>
    [ObservableProperty]
    public partial bool IsRetryingNotice { get; private set; }

    partial void OnIsRetryingNoticeChanged(bool value)
    {
        foreach (var item in QueuedBanners)
        {
            item.IsRetrying = value;
        }

        RefreshPowerOffRetryState();
    }

    /// <summary>Re-evaluates Retry on the power-off failure banner, whether it is on top or queued.</summary>
    private void RefreshPowerOffRetryState()
    {
        if (_activeNoticeKind == NoticeKind.PowerOffFailed)
        {
            OnPropertyChanged(nameof(CanRetryNotice));
        }

        foreach (var item in QueuedBanners)
        {
            if (item.Kind == NoticeKind.PowerOffFailed)
            {
                item.CanRetry = CanRetryNoticeKind(item.Kind);
            }
        }
    }

    /// <summary>True when the active notice offers a direct shortcut to the Lights page.</summary>
    public bool ShowNoticeOpenLightsAction => ShowsOpenLightsAction(_activeNoticeKind);

    /// <summary>True when the active notice offers a one-click action to re-enable all disabled lights and start syncing.</summary>
    public bool ShowNoticeReenableLightsAction => ShowsReenableLightsAction(_activeNoticeKind);

    /// <summary>True when the active notice is an operational warning or update failure that has details in the Log page.</summary>
    public bool ShowNoticeLogAction => ShowsLogAction(_activeNoticeKind);

    /// <summary>True when the active notice is a capture pause or error that supports jumping straight to Settings -> Screen capture.</summary>
    public bool ShowNoticeChooseTargetAction => ShowsChooseTargetAction(_activeNoticeKind);

    private bool CanRetryNoticeKind(NoticeKind kind) => kind switch
    {
        NoticeKind.ConfigSave => true,
        // While the retry itself runs the button stays in place (disabled) instead of disappearing.
        NoticeKind.PowerOffFailed => !IsBusy && (IsRetryingNotice || !IsPoweringOffAny) && _failedPowerOffDeviceIds.Any(id => Devices.Any(d => string.Equals(d.Id, id, StringComparison.Ordinal) && d.HasAddress)),
        NoticeKind.SyncStartError => true,
        NoticeKind.CaptureError or NoticeKind.CapturePaused => IsSyncing && HasScreenSyncLights,
        NoticeKind.LanListen => Host.LanProblem is null && (Host.Lan.IsListenPortContested || Host.Lan.ListenWarning is not null),
        NoticeKind.UpdateOutcomeFailed or NoticeKind.UpdateOutcomeRetryable => CanInstallUpdates,
        _ => false,
    };

    private static string GetNoticeRetryText(NoticeKind kind) => kind switch
    {
        NoticeKind.SyncStartError => "Retry sync",
        NoticeKind.CaptureError or NoticeKind.CapturePaused => "Retry capture",
        NoticeKind.LanListen => "Retry now",
        NoticeKind.UpdateOutcomeFailed or NoticeKind.UpdateOutcomeRetryable => "Retry update",
        _ => "Retry",
    };

    private bool ShowsNoticeUpdateError(NoticeKind kind) =>
        HasUpdateError && kind is NoticeKind.UpdateOutcomeFailed
            or NoticeKind.UpdateOutcomeRetryable
            or NoticeKind.UpdateOutcomeInstalled;

    private static bool ShowsOpenLightsAction(NoticeKind kind) => kind is NoticeKind.NoLightsConfigured or NoticeKind.AllLightsDisabled;

    private static bool ShowsReenableLightsAction(NoticeKind kind) => kind == NoticeKind.AllLightsDisabled;

    private static bool ShowsLogAction(NoticeKind kind) => kind is NoticeKind.ConfigSave
        or NoticeKind.UiException
        or NoticeKind.SyncStartError
        or NoticeKind.CaptureError
        or NoticeKind.UpdateOutcomeFailed
        or NoticeKind.PowerOffFailed
        or NoticeKind.LanListen
        or NoticeKind.ConfigLoad
        or NoticeKind.UpdateOutcomeRetryable;

    private static bool ShowsChooseTargetAction(NoticeKind kind) => kind is NoticeKind.CaptureError
        or NoticeKind.CapturePaused;

    /// <summary>Clock source for UI exception rate limiting (overridable in tests).</summary>
    internal Func<DateTimeOffset> UtcNow { get; set; } = static () => DateTimeOffset.UtcNow;

    /// <summary>Optional test seam overriding <see cref="SyncEngine.Start"/> when exercising sync startup failures.</summary>
    internal Action<Sparkie.Core.Config.AppConfig>? StartEngineForTesting { get; set; }

    /// <summary>
    /// Surfaces a handled UI thread exception in the banner, rate-limited so repeated errors do not flood the UI.
    /// Returns true when the banner was updated.
    /// </summary>
    public bool ReportUiException(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (_disposed)
        {
            return false;
        }

        var nowTicks = UtcNow().UtcTicks;
        var lastTicks = Volatile.Read(ref _lastUiExceptionTimestamp);
        if (lastTicks != long.MinValue && TimeSpan.FromTicks(nowTicks - lastTicks) < UiExceptionCooldown)
        {
            return false;
        }

        Volatile.Write(ref _lastUiExceptionTimestamp, nowTicks);
        var message = FormatUiExceptionMessage(exception);
        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplyUiExceptionWarning(message);
        }
        else
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed)
                {
                    ApplyUiExceptionWarning(message);
                }
            });
        }

        return true;
    }

    /// <summary>
    /// The technical facts behind Live sync's Details chips: the capture facts, then the screen and light rates, the
    /// colour work time and the black-bar state. Only measured values: no delay is shown because none is measured.
    /// Empty when not syncing.
    /// </summary>
    [ObservableProperty]
    public partial IReadOnlyList<string> DetailFacts { get; private set; }

    /// <summary>Explicit health state of screen capture (Active, Paused, or Error).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsCapturePaused),
        nameof(IsCaptureError),
        nameof(IsCaptureInterrupted),
        nameof(IsPreviewDimmed),
        nameof(HasInformationalCaptureNotice),
        nameof(CapturePreviewOverlayTitle),
        nameof(CapturePreviewOverlayCaption),
        nameof(TrayToolTipText),
        nameof(SyncActiveDotAutomationName))]
    public partial CaptureHealthState CaptureState { get; private set; } = CaptureHealthState.Active;

    /// <summary>Something about the captured picture worth knowing, such as protected video being blacked out.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(HasCaptureNotice),
        nameof(HasInformationalCaptureNotice),
        nameof(CapturePreviewOverlayCaption))]
    public partial string? CaptureNotice { get; private set; }

    public bool HasCaptureNotice => !string.IsNullOrEmpty(CaptureNotice);

    /// <summary>True for informational notices (such as DRM blackouts) while capture remains active.</summary>
    public bool HasInformationalCaptureNotice =>
        IsScreenSyncActive && CaptureState == CaptureHealthState.Active && !string.IsNullOrEmpty(CaptureNotice);

    /// <summary>True when screen sync is running and capture is paused (for example, a minimized or closed target window).</summary>
    public bool IsCapturePaused => IsScreenSyncActive && CaptureState == CaptureHealthState.Paused;

    /// <summary>True when screen sync is running and capture is in an error state.</summary>
    public bool IsCaptureError => IsScreenSyncActive && CaptureState == CaptureHealthState.Error;

    /// <summary>True when screen sync is running but capture is currently paused or failed.</summary>
    public bool IsCaptureInterrupted => IsCapturePaused || IsCaptureError;

    /// <summary>True when Live preview should be dimmed (inactive screen sync, paused capture, or capture error).</summary>
    public bool IsPreviewDimmed => !IsScreenSyncActive || IsCaptureInterrupted;

    public string CapturePreviewOverlayTitle => IsCaptureError
        ? "Screen capture problem"
        : "Capture paused";

    public string CapturePreviewOverlayCaption => IsCaptureError
        ? (!string.IsNullOrWhiteSpace(CaptureError)
            ? CaptureError
            : "Screen capture stopped unexpectedly. Retry capture or pick another capture source.")
        : FormatPausedOverlayCaption(CaptureNotice);

    /// <summary>Draw each light's zones over the live preview (off shows the captured picture alone).</summary>
    [ObservableProperty]
    public partial bool ShowZones { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(HasCaptureError),
        nameof(IsCaptureError),
        nameof(IsCaptureInterrupted),
        nameof(IsPreviewDimmed),
        nameof(CapturePreviewOverlayTitle),
        nameof(CapturePreviewOverlayCaption))]
    public partial string? CaptureError { get; private set; }

    public bool HasCaptureError => !string.IsNullOrEmpty(CaptureError);

    [ObservableProperty]
    public partial DeviceViewModel? TestingDevice { get; private set; }

    /// <summary>The pattern <see cref="TestingDevice"/> is showing, or null (also while a static frame is driven).</summary>
    [ObservableProperty]
    public partial TestPattern? ActiveTestPattern { get; private set; }

    [ObservableProperty]
    public partial string? TestDescription { get; private set; }

    /// <summary>Set by the window: previews aren't updated while it is hidden in the tray.</summary>
    [ObservableProperty]
    public partial bool IsWindowVisible { get; set; }

    partial void OnIsWindowVisibleChanged(bool value)
    {
        UpdatePreviewDemand();
        UpdateLogPageActive();
        UpdateAmbientPageActive();
        if (!value)
        {
            // The orientation walk loops on the real light until stopped: hiding the window to the tray (or
            // minimising it) is an exit path too, so nothing keeps walking out of sight.
            LayoutPage.ClearIdleSnapshot();
            _ = LayoutPage.StopWalkAsync();
            _ = LayoutPage.StopSelectionLightAsync();
            LightsPage.CommitPendingRoomDraft();
            _ = LightsPage.CloseSegmentFinderAsync();
            _ = LightsPage.CloseCalibrationAsync();
        }
        else
        {
            LayoutPage.RequestSelectionLight();
            LayoutPage.RequestIdleSnapshot();
        }
    }

    /// <summary>Set by the tray flyout while it is open: keeps its colour strip and light rows current even with the
    /// main window hidden. It never asks the engine for screen copies (Engine.PreviewFrames).</summary>
    [ObservableProperty]
    public partial bool IsTrayFlyoutVisible { get; set; }

    partial void OnIsTrayFlyoutVisibleChanged(bool value)
    {
        if (value)
        {
            // Refresh the status and colours on the very next snapshot rather than up to 250 ms later.
            _lastStatusUpdate = -StatusIntervalMs;
        }
    }

    /// <summary>The tray flyout's live strip: the screen's average in All mode, otherwise every used light's segment
    /// colours in order (at most <see cref="MaxScreenStripColors"/>). Empty while sync is off.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<Rgb> ScreenStripColors { get; private set; }

    public event Action? SyncStateChanged;

    /// <summary>A light's mode menu went to the Ambient page to pick a device scene; the tray then shows the window.</summary>
    public event Action? DeviceScenePickerOpened;

    public event Action? VisualColorsChanged;

    internal event Action? NoticeNavigationRequested;

    public IReadOnlyList<Rgb>? GetVisualColors(string? deviceId) =>
        deviceId is not null && _visualColors.TryGetValue(deviceId, out var colors) ? colors : null;

    /// <summary>Updates the active lighting mode, applies it to the running engine if active, and refreshes all views.</summary>
    public Task SetLightingModeAsync(LightingMode mode, bool startIfStopped = false, bool clearOverrides = false)
    {
        if (_disposed)
        {
            return Task.CompletedTask;
        }

        var cleared = clearOverrides && ClearAllLightingOverrides(notify: false);
        var modeChanged = cleared || Host.Config.Lighting.Mode != mode;
        if (!modeChanged && !startIfStopped)
        {
            return Task.CompletedTask;
        }

        Host.Config.Lighting.Mode = mode;
        ConfigChanged();
        if (IsSyncing)
        {
            Host.Engine.UpdateConfig(BuildEngineConfigSnapshot());
            RefreshLightingStatus();
            if (modeChanged)
            {
                SyncStateChanged?.Invoke();
            }

            return Task.CompletedTask;
        }

        RefreshLightingStatus();
        return startIfStopped ? StartSyncAsync() : Task.CompletedTask;
    }

    public Task ActivateLightingModeAsync(LightingMode mode) =>
        SetLightingModeAsync(mode, startIfStopped: true, clearOverrides: true);

    internal void NotifySyncStateChanged() => SyncStateChanged?.Invoke();

    [RelayCommand]
    private async Task ToggleSyncAsync()
    {
        if (IsScreenSyncActive)
        {
            await StopSyncAsync();
            return;
        }

        if (!HasScreenSyncLights)
        {
            var previousMode = Host.Config.Lighting.Mode;
            var snapshot = HasAnyLightingOverrides
                ? CaptureOverridesSnapshot(
                    previousSharedMode: previousMode != LightingMode.ScreenSync ? previousMode : null,
                    actionSummary: "All lights switched to Live sync.")
                : null;
            await ActivateLightingModeAsync(LightingMode.ScreenSync);
            if (snapshot is not null && !HasAnyLightingOverrides)
            {
                SetOverrideUndoSnapshot(snapshot);
            }

            return;
        }

        if (IsSyncing)
        {
            Host.Engine.UpdateConfig(BuildEngineConfigSnapshot());
            RefreshLightingStatus();
            return;
        }

        await StartSyncAsync();
    }

    /// <summary>Stops all active lighting (screen sync or ambient) and returns lights to normal.</summary>
    [RelayCommand]
    private Task TurnOffAsync() => StopSyncAsync();

    /// <summary>Tray power action: turns active lighting off, or starts lighting when idle while preserving the current mode and per-light overrides.</summary>
    [RelayCommand]
    private Task ToggleLightingAsync()
    {
        if (IsSyncing)
        {
            return StopSyncAsync();
        }

        return StartSyncAsync();
    }

    [RelayCommand]
    private void DismissNotice() => DismissNoticeKind(_activeNoticeKind);

    [RelayCommand]
    private void DismissNoticeKind(NoticeKind kind)
    {
        switch (kind)
        {
            case NoticeKind.ConfigSave:
                _configSaveDismissed = true;
                break;
            case NoticeKind.UiException:
                _uiExceptionDismissed = true;
                break;
            case NoticeKind.SyncStartError:
                _syncStartError = null;
                break;
            case NoticeKind.CaptureError:
                _captureErrorDismissed = true;
                break;
            case NoticeKind.CapturePaused:
                _capturePausedDismissed = true;
                break;
            case NoticeKind.UpdateInProgress:
            case NoticeKind.UpdateAvailable:
                DismissUpdateBanner();
                return;
            case NoticeKind.UpdateOutcomeFailed:
            case NoticeKind.UpdateOutcomeRetryable:
            case NoticeKind.UpdateOutcomeInstalled:
                _updateOutcomeDismissed = true;
                break;
            case NoticeKind.PowerOffFailed:
                _powerOffWarningDismissed = true;
                break;
            case NoticeKind.LanListen:
                _lanWarningDismissed = true;
                break;
            case NoticeKind.ConfigLoad:
                _configLoadDismissed = true;
                break;
            case NoticeKind.AllLightsDisabled:
                _allLightsDisabledNotice = null;
                break;
            case NoticeKind.NoLightsConfigured:
                _noLightsNotice = null;
                break;
            case NoticeKind.General:
                _generalNotice = null;
                break;
            default:
                return;
        }

        RefreshNotice();
    }

    [RelayCommand]
    private void OpenLightsFromNotice()
    {
        CurrentPage = AppPage.Lights;
        NoticeNavigationRequested?.Invoke();
    }

    [RelayCommand]
    private void OpenLightsFromNoticeKind(NoticeKind kind)
    {
        if (kind != NoticeKind.None)
        {
            CurrentPage = AppPage.Lights;
            NoticeNavigationRequested?.Invoke();
        }
    }

    [RelayCommand]
    private async Task ReenableAllLightsAndStartAsync()
    {
        if (_disposed || IsBusy)
        {
            return;
        }

        var targets = Devices.Where(d => d.HasAddress && !d.Enabled).ToList();
        if (targets.Count > 0)
        {
            SetDevicesEnabled(targets, true);
        }

        ClearAllSessionPoweredOff();
        _allLightsDisabledNotice = null;
        RefreshNotice();
        NoticeNavigationRequested?.Invoke();

        if (IsSyncing)
        {
            Host.Engine.UpdateConfig(BuildEngineConfigSnapshot());
            RefreshLightingStatus();
            UpdateSyncSummary();
            return;
        }

        await StartSyncAsync();
    }

    [RelayCommand]
    private Task ReenableAllLightsAndStartFromNoticeKindAsync(NoticeKind kind) =>
        kind == NoticeKind.AllLightsDisabled ? ReenableAllLightsAndStartAsync() : Task.CompletedTask;

    [RelayCommand]
    private void ViewLogFromNotice()
    {
        CurrentPage = AppPage.Log;
        NoticeNavigationRequested?.Invoke();
    }

    [RelayCommand]
    private void ViewLogFromNoticeKind(NoticeKind kind)
    {
        if (kind != NoticeKind.None)
        {
            CurrentPage = AppPage.Log;
            NoticeNavigationRequested?.Invoke();
        }
    }

    /// <summary>Focuses the inline Capture source bar when already on Sync, or navigates to Settings at the Screen capture section from other pages.</summary>
    [RelayCommand]
    private void ChooseCaptureTarget()
    {
        if (CurrentPage == AppPage.Sync)
        {
            SyncPage.RequestFocusCaptureSource();
            return;
        }

        OpenCaptureTargetSettings();
    }

    /// <summary>Navigates to Settings at the Screen capture section so the user can choose a new display or window.</summary>
    internal void OpenCaptureTargetSettings()
    {
        CurrentPage = AppPage.Settings;
        SettingsPage.RequestScrollToCapture();
    }

    [RelayCommand]
    private void ChooseCaptureTargetFromNoticeKind(NoticeKind kind)
    {
        if (kind != NoticeKind.None)
        {
            NoticeNavigationRequested?.Invoke();
            ChooseCaptureTarget();
        }
    }

    /// <summary>Triggers immediate capture recreation in the running SyncEngine without waiting for retry backoff.</summary>
    [RelayCommand]
    private void RetryCapture()
    {
        if (!IsSyncing || _disposed)
        {
            return;
        }

        _captureErrorDismissed = false;
        _capturePausedDismissed = false;
        _lastStatusUpdate = -StatusIntervalMs;
        Host.Engine.RetryCapture();
    }

    [RelayCommand]
    private Task RetryNoticeAsync() => RetryNoticeKindAsync(_activeNoticeKind);

    [RelayCommand]
    private async Task RetryNoticeKindAsync(NoticeKind kind)
    {
        if (IsRetryingNotice || _disposed || !CanRetryNoticeKind(kind))
        {
            return;
        }

        if (kind is NoticeKind.CaptureError or NoticeKind.CapturePaused)
        {
            RetryCapture();
            return;
        }

        if (kind == NoticeKind.ConfigSave)
        {
            IsRetryingNotice = true;
            try
            {
                await SaveConfigInBackgroundAsync();
            }
            finally
            {
                IsRetryingNotice = false;
            }
        }
        else if (kind == NoticeKind.SyncStartError)
        {
            IsRetryingNotice = true;
            try
            {
                await StartSyncAsync();
            }
            finally
            {
                IsRetryingNotice = false;
            }
        }
        else if (kind == NoticeKind.LanListen)
        {
            IsRetryingNotice = true;
            try
            {
                await Task.Run(() => Host.Lan.RetryListen());
                if (!_disposed)
                {
                    OnLanListenStateChanged();
                }
            }
            finally
            {
                IsRetryingNotice = false;
            }
        }
        else if (kind is NoticeKind.UpdateOutcomeFailed or NoticeKind.UpdateOutcomeRetryable)
        {
            IsRetryingNotice = true;
            try
            {
                await RetryUpdateOutcomeAsync();
            }
            finally
            {
                IsRetryingNotice = false;
            }
        }
        else if (kind == NoticeKind.PowerOffFailed)
        {
            var failedTargets = _failedPowerOffDeviceIds
                .Select(id => Devices.FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.Ordinal)))
                .Where(d => d is not null && d.HasAddress)
                .Cast<DeviceViewModel>()
                .ToList();
            if (failedTargets.Count == 0)
            {
                _failedPowerOffDeviceIds.Clear();
                _failedPowerOffResults.Clear();
                _failedPowerOffEndpoints.Clear();
                _powerOffWarning = null;
                _powerOffWarningDismissed = false;
                RefreshNotice();
                return;
            }

            IsRetryingNotice = true;
            try
            {
                await PowerOffDevicesAsync(failedTargets);
            }
            finally
            {
                IsRetryingNotice = false;
            }
        }
    }

    [RelayCommand]
    private void Navigate(AppPage page) => CurrentPage = page;

    /// <summary>Opens Settings with Advanced colour tuning expanded.</summary>
    [RelayCommand]
    private void OpenAdvancedColourSettings()
    {
        SettingsPage.ShowAdvancedColour = true;
        CurrentPage = AppPage.Settings;
    }

    /// <summary>Opens a light's settings on the Lights page.</summary>
    [RelayCommand]
    private void OpenLight(DeviceViewModel? device)
    {
        if (device is null)
        {
            return;
        }

        LightsPage.RevealAndSelectDevice(device);
        CurrentPage = AppPage.Lights;
    }

    public async Task StartSyncAsync()
    {
        if (IsSyncing || IsBusy || _disposed)
        {
            return;
        }

        if (!await TryEnterGateAsync(_syncGate))
        {
            return;
        }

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

                if (Devices.Any(d => d.Enabled && d.HasAddress)
                    && Devices.Where(d => d.Enabled && d.HasAddress).All(d => d.IsSessionPoweredOff))
                {
                    ClearAllSessionPoweredOff();
                }

                var config = BuildEngineConfigSnapshot();
                if (StartEngineForTesting is { } startEngine)
                {
                    startEngine(config);
                }
                else
                {
                    Host.Engine.Start(config);
                }

                IsSyncing = true;
                foreach (var device in Devices)
                {
                    device.ClearRuntime(device.IsSessionPoweredOff ? "Powered off for this session"
                        : !device.Enabled ? "Turned off in Sparkie"
                        : string.IsNullOrWhiteSpace(device.Address) ? "Needs an address" : "Starting...");
                }

                _lastStatusUpdate = -StatusIntervalMs;
                UpdateSyncSummary();

                _syncStartError = null;
                _generalNotice = null;
                if (!Devices.Any(d => d.HasAddress))
                {
                    _allLightsDisabledNotice = null;
                    _noLightsNotice = "No lights are set up yet. Add one on the Lights page; the preview shows what would be sent.";
                }
                else if (!HasEnabledAddressedLight())
                {
                    _noLightsNotice = null;
                    _allLightsDisabledNotice = "All your lights are turned off in Sparkie.";
                }
                else
                {
                    _noLightsNotice = null;
                    _allLightsDisabledNotice = null;
                }

                RefreshNotice();
            }
            catch (Exception ex)
            {
                Host.Log.Error(Source, "Couldn't start sync", ex);
                _syncStartError = $"Couldn't start sync: {ex.Message}";
                RefreshNotice();
            }
            finally
            {
                IsBusy = false;
            }
        }
        finally
        {
            ReleaseGate(_syncGate);
        }

        AmbientPage.ReconcileDeviceScenes(restart: true);
        SyncStateChanged?.Invoke();
    }

    public Task StopSyncAsync() => StopSyncCoreAsync(powerOffOutputs: false, CancellationToken.None);

    private async Task<IReadOnlyList<PowerOffResult>> StopSyncCoreAsync(bool powerOffOutputs, CancellationToken ct, bool manageBusy = true)
    {
        _stopPending = true;
        _applyTimer.Stop();
        ClearSyncNotices();
        if (!IsSyncing && (!manageBusy || !IsBusy) && !Host.Engine.IsRunning)
        {
            return [];
        }

        if (!await TryEnterGateAsync(_syncGate))
        {
            return [];
        }

        IReadOnlyList<PowerOffResult> results = [];
        try
        {
            if (!IsSyncing && !Host.Engine.IsRunning)
            {
                ClearSyncNotices();
                return [];
            }

            if (manageBusy)
            {
                IsBusy = true;
            }

            try
            {
                if (powerOffOutputs)
                {
                    results = await Host.Engine.StopAndPowerOffAsync(ct);
                }
                else
                {
                    await Host.Engine.StopAsync();
                }
            }
            finally
            {
                IsSyncing = false;
                if (manageBusy)
                {
                    IsBusy = false;
                }

                TestingDevice = null;
                ActiveTestPattern = null;
                TestDescription = null;
                DetailFacts = [];
                CaptureState = CaptureHealthState.Active;
                CaptureError = null;
                CaptureNotice = null;
                _captureErrorDismissed = false;
                _capturePausedDismissed = false;
                RefreshNotice();
                _visualColors.Clear();
                Preview.Frame = null;
                Preview.Content = RectN.Full;
                Preview.ScreenAverage = null;
                ScreenStripColors = [];
                ClearAllSessionPoweredOff();
                foreach (var device in Devices)
                {
                    device.ClearRuntime("Not syncing");
                }

                ClearSyncNotices();
                VisualColorsChanged?.Invoke();
                RebuildLayers();
                UpdateSyncSummary();
            }
        }
        finally
        {
            ReleaseGate(_syncGate);
        }

        SyncStateChanged?.Invoke();
        return results;
    }

    internal AppConfig BuildEngineConfigSnapshot()
    {
        var snapshot = Host.Config.Clone();
        if (_sessionPoweredOffDeviceIds.Count == 0)
        {
            return snapshot;
        }

        for (var i = 0; i < snapshot.Devices.Count; i++)
        {
            if (_sessionPoweredOffDeviceIds.Contains(snapshot.Devices[i].Id))
            {
                snapshot.Devices[i].Enabled = false;
            }
        }

        return snapshot;
    }

    private void SetDevicesSessionPoweredOff(IEnumerable<DeviceViewModel> devices, bool poweredOff)
    {
        var changed = false;
        foreach (var device in devices)
        {
            if (poweredOff)
            {
                if (_sessionPoweredOffDeviceIds.Add(device.Id))
                {
                    device.IsSessionPoweredOff = true;
                    device.ClearRuntime("Powered off for this session");
                    AmbientPage.ForgetDeviceScene(device);
                    changed = true;
                }
            }
            else if (_sessionPoweredOffDeviceIds.Remove(device.Id))
            {
                device.IsSessionPoweredOff = false;
                changed = true;
            }
        }

        if (changed)
        {
            RefreshLightingStatus();
            UpdateSyncSummary();
            RebuildLayers();
        }
    }

    private void ClearAllSessionPoweredOff()
    {
        if (_sessionPoweredOffDeviceIds.Count == 0)
        {
            return;
        }

        _sessionPoweredOffDeviceIds.Clear();
        foreach (var device in Devices)
        {
            device.IsSessionPoweredOff = false;
        }
    }

    /// <summary>Wakes a light that was powered off during the current sync session without changing its persisted Enabled flag.</summary>
    public Task WakeLightAsync(DeviceViewModel? device)
    {
        if (_disposed || device is null || !device.IsSessionPoweredOff || !Devices.Contains(device))
        {
            return Task.CompletedTask;
        }

        _sessionPoweredOffDeviceIds.Remove(device.Id);
        device.IsSessionPoweredOff = false;
        device.ClearPowerOffError();
        if (IsSyncing)
        {
            device.ClearRuntime("Starting...");
            Host.Engine.UpdateConfig(BuildEngineConfigSnapshot());
            AmbientPage.ReconcileDeviceScenes();
        }

        RefreshLightingStatus();
        UpdateSyncSummary();
        RebuildLayers();
        return Task.CompletedTask;
    }

    private bool HasEnabledAddressedLight() =>
        Devices.Any(d => d.Enabled && !string.IsNullOrWhiteSpace(d.Address));

    private void ClearSyncNotices()
    {
        if (_syncStartError is null && _noLightsNotice is null && _allLightsDisabledNotice is null && _generalNotice is null)
        {
            return;
        }

        _syncStartError = null;
        _noLightsNotice = null;
        _allLightsDisabledNotice = null;
        _generalNotice = null;
        RefreshNotice();
    }

    /// <summary>Stops active sync (if running) using hardware power-off teardown and powers off all configured lights.</summary>
    [RelayCommand]
    public async Task PowerOffAllLightsAsync(CancellationToken ct = default)
    {
        if (_disposed || IsBusy || !CanPowerOffAllLights)
        {
            return;
        }

        ct.ThrowIfCancellationRequested();

        // Claim every light before the first await: a second click during test teardown must find them busy.
        var claimed = Devices.Where(d => d.HasAddress).ToList();
        IsBusy = true;
        ClaimForPowerOff(claimed);

        try
        {
            await StopActiveTestsAndCalibrationAsync();
            if (_disposed)
            {
                return;
            }

            ct.ThrowIfCancellationRequested();

            var targets = claimed.Where(d => Devices.Contains(d) && d.HasAddress).ToList();
            if (targets.Count == 0)
            {
                return;
            }

            var results = new List<PowerOffResult>(targets.Count);
            HashSet<string> activeEndpoints = [];
            if (IsSyncing || Host.Engine.IsRunning)
            {
                var activeOutputs = Host.Engine.Outputs;
                var activeIds = activeOutputs
                    .Select(o => o.Device.Id)
                    .ToHashSet(StringComparer.Ordinal);
                activeEndpoints = ActiveEndpointKeys(activeOutputs);

                var idleLanTargets = targets
                    .Where(d => d.Model.Transport == TransportKind.Lan
                        && !activeIds.Contains(d.Id)
                        && !MatchesEndpointKey(d.Model, activeEndpoints))
                    .Select(d => d.Model.Clone())
                    .ToList();

                var idleLanTask = idleLanTargets.Count > 0
                    ? PowerOffIdleDevicesAsync(idleLanTargets, ct)
                    : Task.FromResult(Array.Empty<PowerOffResult>());
                var stopTask = StopSyncCoreAsync(powerOffOutputs: true, ct, manageBusy: false);

                await Task.WhenAll(stopTask, idleLanTask);
                results.AddRange(await stopTask);
                results.AddRange(await idleLanTask);
            }

            if (_disposed)
            {
                return;
            }

            ct.ThrowIfCancellationRequested();

            var handledIds = results.Select(r => r.DeviceId).ToHashSet(StringComparer.Ordinal);
            var idleTargets = targets
                .Where(d => !handledIds.Contains(d.Id) && !MatchesEndpointKey(d.Model, activeEndpoints))
                .Select(d => d.Model.Clone())
                .ToList();

            if (idleTargets.Count > 0)
            {
                var idleResults = await PowerOffIdleDevicesAsync(idleTargets, ct);
                results.AddRange(idleResults);
            }

            ApplyPowerOffResults(results);
        }
        finally
        {
            foreach (var device in claimed)
            {
                device.IsPoweringOff = false;
            }

            IsBusy = false;
            RefreshPowerOffStates();
        }
    }

    /// <summary>Sends hardware power-off to a single light, disabling it from active sync first if needed.</summary>
    public Task PowerOffLightAsync(DeviceViewModel? device, CancellationToken ct = default)
    {
        if (_disposed || device is null || !Devices.Contains(device))
        {
            return Task.CompletedTask;
        }

        return PowerOffDevicesAsync([device], ct);
    }

    /// <summary>Sends hardware power-off to every light in the given room, disabling them from active sync first if needed.</summary>
    public Task PowerOffRoomAsync(string roomKey, CancellationToken ct = default)
    {
        if (_disposed)
        {
            return Task.CompletedTask;
        }

        var normalizedKey = NormalizeRoomKey(roomKey);
        var targets = Devices
            .Where(device => string.Equals(NormalizeRoomKey(device.Room), normalizedKey, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return PowerOffDevicesAsync(targets, ct);
    }

    /// <summary>Sends hardware power-off to the specified lights, disabling them from active sync first if needed.</summary>
    public async Task PowerOffDevicesAsync(IEnumerable<DeviceViewModel> devices, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(devices);
        if (_disposed || IsBusy)
        {
            return;
        }

        ct.ThrowIfCancellationRequested();

        var claimed = devices
            .Where(d => Devices.Contains(d) && d.HasAddress && !d.IsPoweringOff)
            .Distinct()
            .ToList();
        if (claimed.Count == 0)
        {
            return;
        }

        // Claim the lights before the first await: a second click during test teardown must find them busy.
        ClaimForPowerOff(claimed);

        try
        {
            await StopActiveTestsAndCalibrationAsync(claimed);
            if (_disposed)
            {
                return;
            }

            ct.ThrowIfCancellationRequested();

            var targets = claimed.Where(d => Devices.Contains(d) && d.HasAddress).ToList();
            if (targets.Count == 0)
            {
                return;
            }

            var results = new List<PowerOffResult>(targets.Count);
            HashSet<string> activeEndpoints = [];
            if (IsSyncing || Host.Engine.IsRunning)
            {
                var activeOutputs = Host.Engine.Outputs;
                var activeIds = activeOutputs
                    .Select(o => o.Device.Id)
                    .ToHashSet(StringComparer.Ordinal);
                activeEndpoints = ActiveEndpointKeys(activeOutputs);

                var overlappedLanTargets = targets
                    .Where(d => d.Model.Transport == TransportKind.Lan
                        && !activeIds.Contains(d.Id)
                        && !MatchesEndpointKey(d.Model, activeEndpoints))
                    .Select(d => d.Model.Clone())
                    .ToList();

                var targetSet = targets.ToHashSet();
                var willLeaveNoEnabledAddressable = !Devices.Any(d => !targetSet.Contains(d) && d.Enabled && !d.IsSessionPoweredOff && d.HasAddress);
                if (willLeaveNoEnabledAddressable)
                {
                    var idleLanTask = overlappedLanTargets.Count > 0
                        ? PowerOffIdleDevicesAsync(overlappedLanTargets, ct)
                        : Task.FromResult(Array.Empty<PowerOffResult>());
                    var stopTask = StopSyncCoreAsync(powerOffOutputs: true, ct);

                    await Task.WhenAll(stopTask, idleLanTask);
                    results.AddRange(await stopTask);
                    results.AddRange(await idleLanTask);
                }
                else
                {
                    SetDevicesSessionPoweredOff(targets, true);
                    _applyTimer.Stop();
                    var targetIds = targets.Select(d => d.Id).ToArray();

                    var idleLanTask = overlappedLanTargets.Count > 0
                        ? PowerOffIdleDevicesAsync(overlappedLanTargets, ct)
                        : Task.FromResult(Array.Empty<PowerOffResult>());
                    var engineTask = Host.Engine.PowerOffDevicesAsync(targetIds, BuildEngineConfigSnapshot(), ct);

                    await Task.WhenAll(engineTask, idleLanTask);
                    results.AddRange(await engineTask);
                    results.AddRange(await idleLanTask);
                }
            }

            if (_disposed)
            {
                return;
            }

            ct.ThrowIfCancellationRequested();

            var handledIds = results.Select(r => r.DeviceId).ToHashSet(StringComparer.Ordinal);
            var idleTargets = targets
                .Where(d => !handledIds.Contains(d.Id) && !MatchesEndpointKey(d.Model, activeEndpoints))
                .Select(d => d.Model.Clone())
                .ToList();

            if (idleTargets.Count > 0)
            {
                var idleResults = await PowerOffIdleDevicesAsync(idleTargets, ct);
                results.AddRange(idleResults);
            }

            ApplyPowerOffResults(results);
        }
        finally
        {
            foreach (var device in claimed)
            {
                device.IsPoweringOff = false;
            }

            RefreshPowerOffStates();
        }
    }

    /// <summary>Marks lights as powering off, so every power-off and retry button treats them as busy at once.</summary>
    private void ClaimForPowerOff(List<DeviceViewModel> devices)
    {
        foreach (var device in devices)
        {
            device.IsPoweringOff = true;
            device.ClearPowerOffError();
        }

        RefreshPowerOffStates();
    }

    private static HashSet<string> ActiveEndpointKeys(IReadOnlyList<ILightOutput> activeOutputs)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var output in activeOutputs)
        {
            foreach (var key in LightOutputFactory.EndpointKeys(output.Device))
            {
                keys.Add(key);
            }
        }

        return keys;
    }

    private static bool MatchesEndpointKey(DeviceConfig device, HashSet<string> endpointKeys)
    {
        if (endpointKeys.Count == 0)
        {
            return false;
        }

        foreach (var key in LightOutputFactory.EndpointKeys(device))
        {
            if (endpointKeys.Contains(key))
            {
                return true;
            }
        }

        return false;
    }

    private async Task StopActiveTestsAndCalibrationAsync(List<DeviceViewModel>? targets = null)
    {
        if (targets is null)
        {
            await LayoutPage.CancelSegmentCalibrationAsync();
            await LightsPage.CloseCalibrationAsync();
            await LightsPage.CloseSegmentFinderAsync();
            await StopTestAsync();
            await StopCalibrationAsync();
            return;
        }

        if (targets.Count == 0)
        {
            return;
        }

        var targetIds = targets.Select(d => d.Id).ToHashSet(StringComparer.Ordinal);

        if (targets.Any(LayoutPage.OwnsStaticFrame))
        {
            // Closes the identify wizard, stops the orientation walk, or releases selection highlight on any target light.
            await LayoutPage.CancelSegmentCalibrationAsync();
        }

        if (LightsPage.Calibration is { } calibration && targets.Contains(calibration.Device))
        {
            await LightsPage.CloseCalibrationAsync();
        }

        if (targets.Any(LightsPage.OwnsStaticFrame))
        {
            await LightsPage.CloseSegmentFinderAsync();
        }

        if ((TestingDevice is { } testingDevice && targets.Contains(testingDevice))
            || (Host.Tests.DeviceId is { } testDeviceId && targetIds.Contains(testDeviceId)))
        {
            await StopTestAsync();
        }

        if ((_calibrationDevice is { } calibrationDevice && targets.Contains(calibrationDevice))
            || (_calibrationOutput?.Device.Id is { } calibrationDeviceId && targetIds.Contains(calibrationDeviceId)))
        {
            await StopCalibrationAsync();
        }
    }

    private async Task<PowerOffResult[]> PowerOffIdleDevicesAsync(List<DeviceConfig> devices, CancellationToken ct)
    {
        var tasks = new List<Task<PowerOffResult>>(devices.Count);
        foreach (var device in devices)
        {
            tasks.Add(PowerOffSingleIdleDeviceAsync(device, ct));
        }

        return await Task.WhenAll(tasks);
    }

    private async Task<PowerOffResult> PowerOffSingleIdleDeviceAsync(DeviceConfig device, CancellationToken ct)
    {
        try
        {
            if (device.Transport == TransportKind.Lan || _hasCustomPowerOffTimeout)
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(_powerOffTimeout);
                await Host.Factory.PowerOffAsync(device, timeoutCts.Token).ConfigureAwait(false);
            }
            else
            {
                await Host.Factory.PowerOffAsync(device, ct).ConfigureAwait(false);
            }

            return new PowerOffResult(device.Id, device.Name, device.Transport, Succeeded: true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            Host.Log.Warn(Source, $"Couldn't power off {device.Name}: timed out", ex);
            return new PowerOffResult(device.Id, device.Name, device.Transport, Succeeded: false, TimedOut: true, ErrorMessage: "Timed out");
        }
        catch (TimeoutException ex)
        {
            Host.Log.Warn(Source, $"Couldn't power off {device.Name}: timed out", ex);
            return new PowerOffResult(device.Id, device.Name, device.Transport, Succeeded: false, TimedOut: true, ErrorMessage: ex.Message);
        }
        catch (Exception ex)
        {
            Host.Log.Warn(Source, $"Couldn't power off {device.Name}: {ex.Message}", ex);
            return new PowerOffResult(device.Id, device.Name, device.Transport, Succeeded: false, TimedOut: false, ErrorMessage: ex.Message);
        }
    }

    private void ApplyPowerOffResults(List<PowerOffResult> results)
    {
        if (_disposed || results.Count == 0)
        {
            return;
        }

        var hadNewFailure = false;
        foreach (var result in results)
        {
            var device = Devices.FirstOrDefault(d => string.Equals(d.Id, result.DeviceId, StringComparison.Ordinal));
            if (result.Succeeded)
            {
                device?.ClearPowerOffError();
                _failedPowerOffDeviceIds.Remove(result.DeviceId);
                _failedPowerOffResults.Remove(result.DeviceId);
                _failedPowerOffEndpoints.Remove(result.DeviceId);
            }
            else
            {
                hadNewFailure = true;
                device?.SetPowerOffError(FormatDevicePowerOffError(result));
                if (!_failedPowerOffDeviceIds.Contains(result.DeviceId))
                {
                    _failedPowerOffDeviceIds.Add(result.DeviceId);
                }

                _failedPowerOffResults[result.DeviceId] = result;
                if (device is not null)
                {
                    _failedPowerOffEndpoints[result.DeviceId] = (device.Model.Transport, device.Model.Address.Trim());
                }
            }
        }

        RebuildPowerOffWarning(unDismiss: hadNewFailure);
    }

    private void RebuildPowerOffWarning(bool unDismiss)
    {
        // Drop any stale IDs whose devices no longer exist, lost their address, or changed transport/address.
        _failedPowerOffDeviceIds.RemoveAll(id =>
        {
            var device = Devices.FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.Ordinal));
            if (device is null || !device.HasAddress)
            {
                device?.ClearPowerOffError();
                return true;
            }

            if (_failedPowerOffEndpoints.TryGetValue(id, out var recorded)
                && (recorded.Transport != device.Model.Transport
                    || !string.Equals(recorded.Address, device.Model.Address.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                device.ClearPowerOffError();
                return true;
            }

            return false;
        });
        foreach (var staleId in _failedPowerOffResults.Keys.Where(id => !_failedPowerOffDeviceIds.Contains(id)).ToArray())
        {
            _failedPowerOffResults.Remove(staleId);
            _failedPowerOffEndpoints.Remove(staleId);
        }

        if (_failedPowerOffDeviceIds.Count == 0)
        {
            _powerOffWarning = null;
            _powerOffWarningDismissed = false;
            RefreshNotice();
            return;
        }

        if (unDismiss)
        {
            _powerOffWarningDismissed = false;
        }

        if (_failedPowerOffDeviceIds.Count == 1)
        {
            var id = _failedPowerOffDeviceIds[0];
            var result = _failedPowerOffResults[id];
            var name = Devices.FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.Ordinal))?.Title
                ?? (string.IsNullOrWhiteSpace(result.DeviceName) ? "Unnamed light" : result.DeviceName);
            var transport = result.Transport == TransportKind.Lan ? "Wi-Fi" : "Bluetooth";
            _powerOffWarning = result.TimedOut
                ? $"Couldn't power off {name} ({transport} timed out after {FormatTimeoutDuration(_powerOffTimeout)})."
                : $"Couldn't power off {name} ({FormatPowerOffReason(result.ErrorMessage)}).";
        }
        else
        {
            var names = _failedPowerOffDeviceIds
                .Select(id => Devices.FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.Ordinal))?.Title
                    ?? (_failedPowerOffResults.TryGetValue(id, out var r) && !string.IsNullOrWhiteSpace(r.DeviceName) ? r.DeviceName : "Unnamed light"))
                .ToList();
            _powerOffWarning = names.Count == 2
                ? $"Couldn't power off {names[0]} and {names[1]}."
                : $"Couldn't power off {names.Count} lights ({names[0]}, {names[1]}, and {names.Count - 2} more).";
        }

        RefreshNotice();
    }

    private string FormatDevicePowerOffError(PowerOffResult result) => result.TimedOut
        ? $"Couldn't power off: timed out after {FormatTimeoutDuration(_powerOffTimeout)}"
        : $"Couldn't power off: {FormatPowerOffReason(result.ErrorMessage)}";

    private static string FormatTimeoutDuration(TimeSpan timeout)
    {
        var seconds = (int)Math.Max(1, Math.Round(timeout.TotalSeconds));
        return $"{seconds}s";
    }

    private static string FormatPowerOffReason(string? errorMessage) =>
        string.IsNullOrWhiteSpace(errorMessage) ? "command failed" : errorMessage.Trim().TrimEnd('.');

    private void RefreshPowerOffStates()
    {
        OnPropertyChanged(nameof(HasAddressableLights));
        OnPropertyChanged(nameof(IsPoweringOffAny));
        OnPropertyChanged(nameof(CanPowerOffAllLights));
        OnPropertyChanged(nameof(PowerOffAllToolTip));
        foreach (var device in Devices)
        {
            device.NotifyPowerOffStateChanged();
        }

        RoomGroupSync.RefreshStates(RoomGroups);
        LightsPage?.RefreshRoomGroupStates();
        RefreshPowerOffRetryState();
    }

    /// <summary>Shows a test pattern on one light (through the running sync when it is already connected there).</summary>
    public async Task RunTestAsync(DeviceViewModel device, TestPattern pattern)
    {
        if (_disposed)
        {
            return;
        }

        await LayoutPage.CancelSegmentCalibrationAsync();
        await LightsPage.CloseCalibrationAsync();
        await LightsPage.CloseSegmentFinderAsync();
        if (!await TryEnterGateAsync(_testGate))
        {
            return;
        }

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
            ReleaseGate(_testGate);
        }
    }

    public async Task StopTestAsync()
    {
        if (!await TryEnterGateAsync(_testGate))
        {
            return;
        }

        try
        {
            await StopTestCoreAsync();
        }
        finally
        {
            ReleaseGate(_testGate);
        }
    }

    /// <summary>
    /// Stops the test only if <paramref name="device"/> is still showing <paramref name="pattern"/> once the test gate
    /// is held, so a pattern picked at the same moment is never stopped by a stale check. Returns whether it stopped.
    /// </summary>
    public async Task<bool> StopTestIfAsync(DeviceViewModel device, TestPattern pattern)
    {
        if (!await TryEnterGateAsync(_testGate))
        {
            return false;
        }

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
            ReleaseGate(_testGate);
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
        DeviceConfig? model = null,
        string? description = null,
        CancellationToken ct = default)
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

        if (!await TryEnterGateAsync(_testGate))
        {
            return;
        }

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
            ReleaseGate(_testGate);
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
        if (!await TryEnterGateAsync(_testGate))
        {
            return;
        }

        try
        {
            if (!_disposed && TestingDevice == device)
            {
                await StopTestCoreAsync();
            }
        }
        finally
        {
            ReleaseGate(_testGate);
        }
    }

    /// <summary>True while Guided Calibration is active for <paramref name="device"/>.</summary>
    public bool IsCalibrationOwned(DeviceViewModel device) => LightsPage.Calibration?.Device == device;

    /// <summary>
    /// Drives a single light with a calibrated solid reference colour during Guided Calibration.
    /// Applies global <see cref="ColorSettings"/> and the light's <see cref="DeviceConfig.ColorAdjust"/> live.
    /// </summary>
    public async Task RunCalibrationColorAsync(DeviceViewModel device, Rgb referenceColor, CancellationToken ct = default)
    {
        if (_disposed || ct.IsCancellationRequested || !IsCalibrationOwned(device))
        {
            return;
        }

        await LayoutPage.CancelSegmentCalibrationAsync();
        if (_disposed || ct.IsCancellationRequested || !IsCalibrationOwned(device))
        {
            return;
        }

        if (IsSyncing)
        {
            await StopSyncAsync();
        }

        if (_disposed || ct.IsCancellationRequested || !IsCalibrationOwned(device))
        {
            return;
        }

        if (!await TryEnterGateAsync(_testGate))
        {
            return;
        }
        try
        {
            if (_disposed || ct.IsCancellationRequested || !IsCalibrationOwned(device))
            {
                return;
            }

            await StopTestCoreAsync();
            if (_disposed || ct.IsCancellationRequested || !IsCalibrationOwned(device))
            {
                return;
            }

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
                if (_calibrationOutput is null || _calibrationKey != key || _calibrationOutput.State == OutputState.Unavailable || device.State == OutputState.Unavailable)
                {
                    await DisposeCalibrationOutputAsync();
                    if (_disposed || ct.IsCancellationRequested || !IsCalibrationOwned(device))
                    {
                        _calibrationDevice = null;
                        _calibrationReferenceColor = null;
                        return;
                    }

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
            ReleaseGate(_testGate);
        }
    }

    public async Task StopCalibrationAsync()
    {
        if (!await TryEnterGateAsync(_testGate))
        {
            return;
        }

        try
        {
            await StopCalibrationCoreAsync();
        }
        finally
        {
            ReleaseGate(_testGate);
        }
    }

    private async Task StopTestCoreAsync()
    {
        _testUpdateTimer.Stop();
        if (_calibrationOutput is null)
        {
            _testStatusTimer.Stop();
        }

        var previous = TestingDevice;
        if (IsSyncing && previous is { } device)
        {
            Host.Engine.SetTestPattern(device.Id, null);
        }

        TestingDevice = null;
        ActiveTestPattern = null;
        TestDescription = null;

        await Host.Tests.StopAsync();
        if (!IsSyncing)
        {
            previous?.ClearRuntime("Not syncing");
        }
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
        var deviceAdjust = device.Model.ColorAdjust;
        if (LightsPage.Calibration?.StepIndex is 0 or 1)
        {
            if (colorSettings.RelativeBrightness > 0f)
            {
                colorSettings = colorSettings.Clone();
                colorSettings.RelativeBrightness = 0f;
            }

            deviceAdjust = deviceAdjust with { RelativeBrightness = 0f };
        }

        ReadOnlySpan<Rgb> input = [referenceColor];
        Span<Rgb> processed = stackalloc Rgb[1];
        _calibrationProcessor.Reset();
        _calibrationProcessor.Process(input, processed, colorSettings, deviceAdjust, 0);

        var buffer = new Rgb[device.Model.EffectiveSegmentCount];
        Array.Fill(buffer, processed[0]);
        output.Submit(buffer);
    }

    private DeviceViewModel CreateDeviceViewModel(DeviceConfig device) =>
        new(device, OnDeviceChanged, () => Host.Config.Lighting, d => PowerOffLightAsync(d), () => IsBusy, d => WakeLightAsync(d), PickDeviceScene);

    private void PickDeviceScene(DeviceViewModel device)
    {
        AmbientPage.ShowDeviceScenesFor(device);
        CurrentPage = AppPage.Ambient;
        DeviceScenePickerOpened?.Invoke();
    }

    public DeviceViewModel AddDevice(DeviceConfig device)
    {
        device.SortOrder = Devices.Count;
        Host.Config.Devices.Add(device);
        var vm = CreateDeviceViewModel(device);
        Devices.Add(vm);
        SyncRoomGroups();
        LightsPage?.RefreshProjection();
        AmbientPage.RefreshTargets();
        ConfigChanged();
        RefreshLightingStatus();
        RefreshPowerOffStates();
        return vm;
    }

    public DeviceViewModel RestoreDevice(DeviceConfig device, int index)
    {
        var configIndex = Math.Clamp(index, 0, Host.Config.Devices.Count);
        Host.Config.Devices.Insert(configIndex, device);
        var vm = CreateDeviceViewModel(device);
        var listIndex = Math.Clamp(index, 0, Devices.Count);
        Devices.Insert(listIndex, vm);
        SyncRoomGroups();
        LightsPage?.RefreshProjection();
        AmbientPage.RefreshTargets();
        ConfigChanged();
        RefreshLightingStatus();
        RefreshPowerOffStates();
        return vm;
    }

    public async Task RemoveDeviceAsync(DeviceViewModel device)
    {
        await StopActiveTestsAndCalibrationAsync([device]);

        _visualColors.Remove(device.Id);
        Host.Config.Devices.Remove(device.Model);
        Devices.Remove(device);
        NormalizeDeviceSortOrders();
        SyncRoomGroups();
        LightsPage?.RefreshProjection();
        PruneOverrideUndoSnapshot();
        AmbientPage.RefreshTargets();
        ConfigChanged();
        RefreshLightingStatus();
        RefreshPowerOffStates();
        if (_failedPowerOffDeviceIds.Contains(device.Id))
        {
            RebuildPowerOffWarning(unDismiss: false);
        }
    }

    /// <summary>Moves a light to <paramref name="targetIndex"/> in <see cref="Devices"/>, updates SortOrder, and triggers one save/sync update.</summary>
    public bool MoveDevice(DeviceViewModel device, int targetIndex)
    {
        var currentIndex = Devices.IndexOf(device);
        if (currentIndex < 0 || targetIndex < 0 || targetIndex >= Devices.Count || currentIndex == targetIndex)
        {
            return false;
        }

        Host.Config.Devices.RemoveAt(currentIndex);
        Host.Config.Devices.Insert(targetIndex, device.Model);
        Devices.Move(currentIndex, targetIndex);
        NormalizeDeviceSortOrders();
        SyncRoomGroups();
        LightsPage?.RefreshProjection();
        ConfigChanged();
        return true;
    }

    /// <summary>Updates <see cref="DeviceViewModel.Enabled"/> for every light in the given room in one batch.</summary>
    public void SetRoomEnabled(string roomKey, bool enabled)
    {
        var normalizedKey = (roomKey ?? string.Empty).Trim();
        SetDevicesEnabled(
            Devices.Where(device => string.Equals(NormalizeRoomKey(device.Room), normalizedKey, StringComparison.OrdinalIgnoreCase)),
            enabled);
    }

    /// <summary>Updates <see cref="DeviceViewModel.Enabled"/> for the specified lights in one batch.</summary>
    public void SetDevicesEnabled(IEnumerable<DeviceViewModel> devices, bool enabled)
    {
        ArgumentNullException.ThrowIfNull(devices);
        var changedDevices = new List<DeviceViewModel>();
        foreach (var device in devices)
        {
            if (Devices.Contains(device) && device.SetEnabledSilent(enabled))
            {
                changedDevices.Add(device);
            }
        }

        if (changedDevices.Count == 0)
        {
            return;
        }

        foreach (var device in changedDevices)
        {
            _zones.Remove(device.Id);
            LayoutPage.OnDeviceModelChanged(device);
            LightsPage.OnDeviceModelChanged(device);
            AmbientPage.OnDeviceModelChanged(device);
        }

        RoomGroupSync.RefreshStates(RoomGroups);
        LightsPage.RefreshRoomGroupStates();
        RefreshLightingStatus();
        ConfigChanged();
    }

    /// <summary>Updates <see cref="DeviceViewModel.BrightnessPercent"/> for the enabled lights in the given room in one batch.</summary>
    public void SetRoomBrightness(string roomKey, double brightnessPercent)
    {
        var normalizedKey = NormalizeRoomKey(roomKey);
        SetDevicesBrightness(
            Devices.Where(device => string.Equals(NormalizeRoomKey(device.Room), normalizedKey, StringComparison.OrdinalIgnoreCase)),
            brightnessPercent);
    }

    /// <summary>Updates <see cref="DeviceViewModel.BrightnessPercent"/> for the enabled lights among the specified devices in one batch.</summary>
    public void SetDevicesBrightness(IEnumerable<DeviceViewModel> devices, double brightnessPercent)
    {
        ArgumentNullException.ThrowIfNull(devices);
        if (!double.IsFinite(brightnessPercent))
        {
            return;
        }

        var brightness = Math.Clamp(Math.Round(brightnessPercent) / 100.0, 0.0, 1.0);
        var changed = false;
        foreach (var device in devices)
        {
            if (device.Enabled && _deviceLookup.Contains(device) && device.SetBrightnessSilent(brightness))
            {
                changed = true;
            }
        }

        if (!changed)
        {
            return;
        }

        RoomGroupSync.RefreshStates(RoomGroups);
        LightsPage.RefreshRoomGroupStates();
        AmbientPage.NotifyEffectiveBrightnessChanged();
        ConfigChanged(rebuildLayers: false);
    }

    private void OnDevicesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add:
                if (e.NewItems is not null)
                {
                    foreach (DeviceViewModel device in e.NewItems)
                    {
                        _deviceLookup.Add(device);
                    }
                }

                break;
            case NotifyCollectionChangedAction.Remove:
                if (e.OldItems is not null)
                {
                    foreach (DeviceViewModel device in e.OldItems)
                    {
                        _deviceLookup.Remove(device);
                    }
                }

                break;
            case NotifyCollectionChangedAction.Replace:
                if (e.OldItems is not null)
                {
                    foreach (DeviceViewModel device in e.OldItems)
                    {
                        _deviceLookup.Remove(device);
                    }
                }

                if (e.NewItems is not null)
                {
                    foreach (DeviceViewModel device in e.NewItems)
                    {
                        _deviceLookup.Add(device);
                    }
                }

                break;
            case NotifyCollectionChangedAction.Reset:
                _deviceLookup.Clear();
                foreach (var device in Devices)
                {
                    _deviceLookup.Add(device);
                }

                break;
        }

        if (e.Action is NotifyCollectionChangedAction.Remove or NotifyCollectionChangedAction.Replace or NotifyCollectionChangedAction.Reset
            && _failedPowerOffDeviceIds.Count > 0)
        {
            RebuildPowerOffWarning(unDismiss: false);
        }
    }

    internal static string NormalizeRoomKey(string? room) => RoomGroupSync.NormalizeRoomKey(room);

    private void NormalizeDeviceSortOrders()
    {
        for (var i = 0; i < Devices.Count; i++)
        {
            Devices[i].SetSortOrderSilent(i);
        }
    }

    private bool SyncRoomGroups()
    {
        var hasAnyRoom = Devices.Any(d => d.HasRoom);
        if (!hasAnyRoom)
        {
            var structureChanged = RoomGroups.Count > 0 || HasRoomGroups;
            if (RoomGroups.Count > 0)
            {
                RoomGroups.Clear();
            }

            SyncCollectionInPlace(FlatDevices, Devices);
            HasRoomGroups = false;
            OnPropertyChanged(nameof(ShowFlatDevices));
            return structureChanged;
        }

        if (FlatDevices.Count > 0)
        {
            FlatDevices.Clear();
        }

        var groupsChanged = RoomGroupSync.Sync(
            RoomGroups,
            Devices,
            (group, enabled) => SetRoomEnabled(group.Key, enabled),
            (group, brightness) => SetRoomBrightness(group.Key, brightness),
            powerOff: group => PowerOffRoomAsync(group.Key));
        HasRoomGroups = true;
        OnPropertyChanged(nameof(ShowFlatDevices));
        return groupsChanged;
    }

    internal static void SyncCollectionInPlace<T>(ObservableCollection<T> target, IReadOnlyList<T> desired)
    {
        for (var i = target.Count - 1; i >= 0; i--)
        {
            if (!desired.Contains(target[i]))
            {
                target.RemoveAt(i);
            }
        }

        for (var i = 0; i < desired.Count; i++)
        {
            var current = target.IndexOf(desired[i]);
            if (current < 0)
            {
                target.Insert(i, desired[i]);
            }
            else if (current != i)
            {
                target.Move(current, i);
            }
        }
    }

    /// <summary>True while a debounced auto-save is queued on the 1-second timer.</summary>
    [ObservableProperty]
    public partial bool IsSavePending { get; private set; }

    partial void OnIsSavePendingChanged(bool value) => SaveStateChanged?.Invoke();

    /// <summary>True when the last save failed, so the newest edits are not on disk (also after its banner is dismissed).</summary>
    public bool HasSaveError => _configSaveWarning is not null;

    /// <summary>Raised when <see cref="IsSavePending"/> or <see cref="HasSaveError"/> changes (an edit queued a save, or a save finished or failed).</summary>
    public event Action? SaveStateChanged;

    /// <summary>Call after any settings edit: applies it to the running sync shortly and saves.</summary>
    public void ConfigChanged(bool rebuildLayers = true)
    {
        if (_disposed)
        {
            return;
        }

        _applyTimer.Stop();
        _applyTimer.Start();
        _saveTimer.Stop();
        _saveTimer.Start();
        SetSavePending(true);
        if (_calibrationDevice is { } calDev && _calibrationReferenceColor is { } refColor)
        {
            SubmitCalibrationColor(calDev, refColor);
        }

        if (rebuildLayers)
        {
            RebuildLayers();
        }
    }

    /// <summary>True while an auto-save from <see cref="ConfigChanged"/> is pending.</summary>
    internal bool HasPendingSave => _saveTimer.IsEnabled;

    /// <summary>True while a debounced refresh of the active device test is pending.</summary>
    internal bool HasPendingTestUpdate => _testUpdateTimer.IsEnabled;

    public void FlushSave()
    {
        _saveTimer.Stop();
        Host.SaveConfig(out _);
        SetSavePending(false);
    }

    public Task<bool> FlushSaveAsync()
    {
        _saveTimer.Stop();
        if (_disposed)
        {
            return Task.FromResult(false);
        }

        return SaveConfigInBackgroundAsync();
    }

    /// <summary>
    /// Stops the auto-save timer and starts a serialized background save of a cloned snapshot without requiring
    /// the UI thread to complete, for bounded shutdown teardown.
    /// </summary>
    internal Task StartShutdownSaveAsync()
    {
        _saveTimer.Stop();
        if (_disposed)
        {
            return Task.CompletedTask;
        }

        var snapshot = Host.Config.Clone();
        var (saveTask, _) = EnqueueConfigSaveSnapshot(snapshot);
        return saveTask;
    }

    internal bool CancelPendingSave()
    {
        var wasPending = _saveTimer.IsEnabled;
        _saveTimer.Stop();
        return wasPending;
    }

    internal void ResumePendingSave()
    {
        if (!_disposed && !_saveTimer.IsEnabled)
        {
            _saveTimer.Start();
            SetSavePending(true);
        }
    }

    /// <summary>
    /// Reloads all UI state and running engine config after <see cref="AppHost.ImportConfig"/> replaces
    /// <see cref="AppHost.Config"/>. Cancels active tests/calibrations before rebuilding <see cref="Devices"/>.
    /// </summary>
    public async Task ReloadFromHostConfigAsync()
    {
        if (_disposed)
        {
            return;
        }

        await StopActiveTestsAndCalibrationAsync();

        _applyTimer.Stop();
        _saveTimer.Stop();
        SetSavePending(false);

        _zones.Clear();
        _visualColors.Clear();
        _snapshotDevices.Clear();
        _sessionPoweredOffDeviceIds.Clear();

        Devices.Clear();
        for (var i = 0; i < Host.Config.Devices.Count; i++)
        {
            var device = Host.Config.Devices[i];
            device.SortOrder = i;
            Devices.Add(CreateDeviceViewModel(device));
        }

        SyncRoomGroups();
        PruneOverrideUndoSnapshot();
        SettingsPage.ReloadFromConfig();
        AmbientPage.ReloadFromConfig();
        LightsPage.ReloadFromConfig();
        LayoutPage.ReloadFromConfig();
        SyncPage.NotifyState();

        RebuildLayers();
        RefreshLightingStatus();
        RefreshPowerOffStates();
        OnPropertyChanged(nameof(ActiveBrightnessPercent));
        OnPropertyChanged(nameof(LightingMode));
        NotifySyncStateChanged();

        _configLoadWarning = null;
        _configLoadDismissed = false;
        RefreshNotice();

        if (IsSyncing && !_stopPending && !_disposed)
        {
            Host.Engine.UpdateConfig(BuildEngineConfigSnapshot());
        }
    }

    private void SetSavePending(bool pending) => IsSavePending = pending;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
        {
            return;
        }

        var calOutput = DisposeCore();
        _disposeCts.Cancel();
        if (calOutput is not null)
        {
            _ = ObserveCalibrationDisposeAsync(calOutput.DisposeAsync().AsTask());
        }

        _syncGate.Dispose();
        _testGate.Dispose();
        _disposeCts.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
        {
            return;
        }

        var calOutput = DisposeCore();
        await _disposeCts.CancelAsync().ConfigureAwait(false);
        if (calOutput is not null)
        {
            try
            {
                await calOutput.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Host.Log.Warn(Source, "Error stopping calibration output", ex);
            }
        }

        await Task.WhenAll(
            DrainAndDisposeGateAsync(_syncGate),
            DrainAndDisposeGateAsync(_testGate)).ConfigureAwait(false);
        _disposeCts.Dispose();
    }

    private ILightOutput? DisposeCore()
    {
        _disposed = true;
        DisposeUpdates();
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
        Host.Lan.ListenStateChanged -= _lanListenStateChanged;
        Host.ConfigSaveResult -= _configSaveResult;
        Host.DisplaysChanged -= _displaysChanged;
        AmbientPage.Dispose();
        LayoutPage.Dispose();
        LightsPage.Dispose();
        LogPage.Dispose();
        SettingsPage.Dispose();
        var calOutput = _calibrationOutput;
        _calibrationOutput = null;
        _calibrationKey = null;
        _calibrationDevice = null;
        _calibrationReferenceColor = null;
        return calOutput;
    }

    private async Task<bool> TryEnterGateAsync(SemaphoreSlim gate)
    {
        if (_disposed)
        {
            return false;
        }

        try
        {
            await gate.WaitAsync(_disposeCts.Token);
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        catch (OperationCanceledException) when (_disposed)
        {
            return false;
        }

        if (_disposed)
        {
            ReleaseGate(gate);
            return false;
        }

        return true;
    }

    private static void ReleaseGate(SemaphoreSlim gate)
    {
        try
        {
            gate.Release();
        }
        catch (ObjectDisposedException)
        {
            // MainViewModel was disposed while an operation was still winding down.
        }
    }

    private static async Task DrainAndDisposeGateAsync(SemaphoreSlim gate)
    {
        try
        {
            _ = await gate.WaitAsync(GateDrainTimeout).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        finally
        {
            gate.Dispose();
        }
    }

    private async Task ObserveCalibrationDisposeAsync(Task disposeTask)
    {
        try
        {
            await disposeTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Host.Log.Warn(Source, "Error stopping calibration output", ex);
        }
    }

    internal ILightOutput? CalibrationOutputForTesting => _calibrationOutput;

    internal void SetCalibrationOutputForTesting(ILightOutput? output) => _calibrationOutput = output;

    /// <summary>Colours to draw for a light's zones, matched to segments (single-colour lights repeat one colour).</summary>
    internal static IReadOnlyList<Rgb>? ColorsForZones(IReadOnlyList<Rgb>? colors, int zoneCount, IReadOnlyList<Rgb>? existing = null)
    {
        if (colors is null || colors.Count == 0)
        {
            return null;
        }

        if (colors.Count == 1 && zoneCount > 1)
        {
            var single = colors[0];
            if (existing is not null && existing.Count == zoneCount && AllEqual(existing, single))
            {
                return existing;
            }

            var repeated = new Rgb[zoneCount];
            repeated.AsSpan().Fill(single);
            return repeated;
        }

        return colors;
    }

    private static bool AllEqual(IReadOnlyList<Rgb> colors, Rgb expected)
    {
        for (var i = 0; i < colors.Count; i++)
        {
            if (colors[i] != expected)
            {
                return false;
            }
        }

        return true;
    }

    private static string Describe(TestPattern pattern) => pattern switch
    {
        TestPattern.SegmentWalk => "Segment walk: one segment lights at a time, starting with segment 1 in red.",
        TestPattern.Rainbow => "Rainbow across all segments.",
        TestPattern.Identify => "Identify: the light blinks white for a few seconds.",
        _ => $"Solid {pattern.ToString().ToLowerInvariant()}.",
    };

    /// <summary>A light's settings or layout changed.</summary>
    public void NotifyDeviceChanged(DeviceViewModel device, DeviceChangeScope scope = DeviceChangeScope.All) => OnDeviceChanged(device, scope);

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
                    model.SetTransportAddress(TransportKind.Lan, address);
                    device.Refresh();
                    OnDeviceChanged(device, DeviceChangeScope.All);
                }
            }
            else if (string.IsNullOrWhiteSpace(model.LanDeviceId) && model.Address.Trim() == address &&
                     (string.IsNullOrWhiteSpace(model.Sku) || string.IsNullOrWhiteSpace(info.Sku) ||
                      string.Equals(model.Sku.Trim(), info.Sku.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                model.LanDeviceId = info.DeviceId;
                LightsPage.OnDeviceModelChanged(device);
                ConfigChanged();
            }
        }
    }

    private void OnApplyTick(object? sender, EventArgs e)
    {
        _applyTimer.Stop();
        if (_disposed)
        {
            return;
        }

        if (IsSyncing && !_stopPending)
        {
            Host.Engine.UpdateConfig(BuildEngineConfigSnapshot());
            AmbientPage.ReconcileDeviceScenes();
        }
        else if (!IsSyncing)
        {
            RebuildLayers();
        }
    }

    private void OnSaveTick(object? sender, EventArgs e)
    {
        _saveTimer.Stop();
        if (!_disposed)
        {
            _ = SaveConfigInBackgroundAsync();
        }
    }

    private async Task<bool> SaveConfigInBackgroundAsync()
    {
        var snapshot = Host.Config.Clone();
        var (saveTask, sequence) = EnqueueConfigSaveSnapshot(snapshot);
        var saveError = await saveTask;
        if (!_disposed)
        {
            ApplyConfigSaveResult(saveError);
            // A failed save is no longer pending either: HasSaveError tells the two apart.
            if (!_saveTimer.IsEnabled && IsLatestConfigSave(sequence))
            {
                SetSavePending(false);
            }
        }

        return saveError is null;
    }

    private (Task<string?> SaveTask, long Sequence) EnqueueConfigSaveSnapshot(AppConfig snapshot)
    {
        lock (_saveQueueLock)
        {
            var previous = _pendingSaveTask;
            var sequence = ++_saveSequence;
            var current = RunSerializedConfigSaveAsync(previous, snapshot);
            _pendingSaveTask = current;
            return (current, sequence);
        }
    }

    private bool IsLatestConfigSave(long sequence)
    {
        lock (_saveQueueLock)
        {
            return _saveSequence == sequence;
        }
    }

    private async Task<string?> RunSerializedConfigSaveAsync(Task previous, AppConfig snapshot)
    {
        try
        {
            await previous.ConfigureAwait(false);
        }
        catch
        {
            // Previous save errors are reported to their own caller; continue saving the newer snapshot.
        }

        return await Task.Run(() =>
        {
            Host.SaveConfigSnapshot(snapshot, out var err);
            return err;
        }).ConfigureAwait(false);
    }

    private void ApplyConfigSaveResult(string? error)
    {
        var hadSaveError = HasSaveError;
        if (error is null)
        {
            _configSaveWarning = null;
            _configSaveDismissed = false;
        }
        else
        {
            _configSaveWarning = error;
            _configSaveDismissed = false;
        }

        if (hadSaveError != HasSaveError)
        {
            OnPropertyChanged(nameof(HasSaveError));
            SaveStateChanged?.Invoke();
        }

        RefreshNotice();
    }

    private void OnLanListenStateChanged()
    {
        var next = Host.LanProblem ?? Host.Lan.ListenWarning;
        if (!string.Equals(_lanWarning, next, StringComparison.Ordinal))
        {
            _lanWarning = next;
            if (next is not null)
            {
                _lanWarningDismissed = false;
            }
        }
        else if (next is null)
        {
            _lanWarningDismissed = false;
        }

        RefreshNotice();
    }

    private void ApplyUiExceptionWarning(string message)
    {
        _uiExceptionWarning = message;
        _uiExceptionDismissed = false;
        RefreshNotice();
    }

    internal static string FormatUiExceptionMessage(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var unwrapped = UnwrapException(exception);
        return unwrapped switch
        {
            UnauthorizedAccessException => "Sparkie doesn't have permission to complete that action. Open the log for details.",
            IOException => "Sparkie couldn't read or write a required file. Open the log for details.",
            TimeoutException => "That operation timed out before it could finish. Open the log for details.",
            HttpRequestException or SocketException => "Sparkie couldn't complete a network request. Open the log for details.",
            OperationCanceledException => "That operation was cancelled before it finished. Open the log for details.",
            FormatException or JsonException => "Sparkie received unexpected data and couldn't process it. Open the log for details.",
            InvalidOperationException or NotSupportedException => "Sparkie couldn't complete that action right now. Open the log for details.",
            _ => "Something unexpected happened, but Sparkie is still running. Open the log for details.",
        };
    }

    private static Exception UnwrapException(Exception exception)
    {
        while (true)
        {
            if (exception is AggregateException aggregate)
            {
                var flattened = aggregate.Flatten();
                if (flattened.InnerExceptions.Count > 0)
                {
                    exception = flattened.InnerExceptions[0];
                    continue;
                }
            }
            else if (exception is TargetInvocationException { InnerException: { } inner })
            {
                exception = inner;
                continue;
            }

            return exception;
        }
    }

    private void RefreshNotice()
    {
        var candidates = new List<(NoticeKind Kind, BannerSeverity Severity, string? Text)>(capacity: 4);

        if (!_configSaveDismissed && !string.IsNullOrEmpty(_configSaveWarning))
        {
            candidates.Add((NoticeKind.ConfigSave, BannerSeverity.Error, _configSaveWarning));
        }

        if (!_uiExceptionDismissed && !string.IsNullOrEmpty(_uiExceptionWarning))
        {
            candidates.Add((NoticeKind.UiException, BannerSeverity.Error, _uiExceptionWarning));
        }

        if (!string.IsNullOrEmpty(_syncStartError))
        {
            candidates.Add((NoticeKind.SyncStartError, BannerSeverity.Error, _syncStartError));
        }

        if (!_captureErrorDismissed && IsCaptureError)
        {
            var errorMessage = !string.IsNullOrWhiteSpace(CaptureError)
                ? $"Screen capture problem: {CaptureError}"
                : "Screen capture problem: capture stopped unexpectedly.";
            candidates.Add((NoticeKind.CaptureError, BannerSeverity.Error, errorMessage));
        }

        if (ShowUpdateBanner && IsWaitingToInstall)
        {
            candidates.Add((NoticeKind.UpdateInProgress, BannerSeverity.Info, null));
        }

        if (!_updateOutcomeDismissed && _updateOutcome is { Status: UpdateInstallStatus.Failed } failedOutcome)
        {
            candidates.Add((NoticeKind.UpdateOutcomeFailed, BannerSeverity.Error, FormatUpdateOutcomeMessage(failedOutcome)));
        }

        if (!_powerOffWarningDismissed && !string.IsNullOrEmpty(_powerOffWarning))
        {
            candidates.Add((NoticeKind.PowerOffFailed, BannerSeverity.Error, _powerOffWarning));
        }

        if (!_capturePausedDismissed && IsCapturePaused)
        {
            candidates.Add((NoticeKind.CapturePaused, BannerSeverity.Warning, FormatPausedBannerMessage(CaptureNotice)));
        }

        if (!_lanWarningDismissed && !string.IsNullOrEmpty(_lanWarning))
        {
            candidates.Add((NoticeKind.LanListen, BannerSeverity.Warning, _lanWarning));
        }

        if (!_configLoadDismissed && !string.IsNullOrEmpty(_configLoadWarning))
        {
            candidates.Add((NoticeKind.ConfigLoad, BannerSeverity.Warning, _configLoadWarning));
        }

        if (!_updateOutcomeDismissed && _updateOutcome is { Status: UpdateInstallStatus.Cancelled or UpdateInstallStatus.NeedsPermission } retryableOutcome)
        {
            candidates.Add((NoticeKind.UpdateOutcomeRetryable, BannerSeverity.Warning, FormatUpdateOutcomeMessage(retryableOutcome)));
        }

        if (!string.IsNullOrEmpty(_allLightsDisabledNotice))
        {
            candidates.Add((NoticeKind.AllLightsDisabled, BannerSeverity.Warning, _allLightsDisabledNotice));
        }

        if (!string.IsNullOrEmpty(_noLightsNotice))
        {
            candidates.Add((NoticeKind.NoLightsConfigured, BannerSeverity.Info, _noLightsNotice));
        }

        if (ShowUpdateBanner && !IsWaitingToInstall)
        {
            var updateSeverity = HasUpdateError ? BannerSeverity.Error : BannerSeverity.Info;
            candidates.Add((NoticeKind.UpdateAvailable, updateSeverity, null));
        }

        if (!_updateOutcomeDismissed && _updateOutcome is { Status: UpdateInstallStatus.Installed } installedOutcome)
        {
            candidates.Add((NoticeKind.UpdateOutcomeInstalled, BannerSeverity.Success, FormatUpdateOutcomeMessage(installedOutcome)));
        }

        if (!string.IsNullOrEmpty(_generalNotice))
        {
            candidates.Add((NoticeKind.General, BannerSeverity.Info, _generalNotice));
        }

        var activeKind = candidates.Count > 0 ? candidates[0].Kind : NoticeKind.None;
        var activeSeverity = candidates.Count > 0 ? candidates[0].Severity : BannerSeverity.Info;
        var activeText = candidates.Count > 0 ? candidates[0].Text : null;

        SyncQueuedBanners(candidates);

        var kindChanged = _activeNoticeKind != activeKind;
        var severityChanged = _bannerSeverity != activeSeverity;
        var queuedCount = Math.Max(0, candidates.Count - 1);
        var queuedChanged = _queuedBannerCount != queuedCount;

        _activeNoticeKind = activeKind;
        _bannerSeverity = activeSeverity;
        _queuedBannerCount = queuedCount;

        var textChanged = SetProperty(ref _notice, activeText, nameof(Notice));
        if (textChanged)
        {
            OnPropertyChanged(nameof(HasNotice));
        }

        if (kindChanged)
        {
            OnPropertyChanged(nameof(HasBanner));
            OnPropertyChanged(nameof(IsUpdateBannerActive));
            OnPropertyChanged(nameof(IsNoticeBannerActive));
            OnPropertyChanged(nameof(ShowNoticeUpdateError));
        }

        if (severityChanged)
        {
            OnPropertyChanged(nameof(BannerSeverity));
            OnPropertyChanged(nameof(IsBannerInfo));
            OnPropertyChanged(nameof(IsBannerSuccess));
            OnPropertyChanged(nameof(IsBannerWarning));
            OnPropertyChanged(nameof(IsBannerError));
        }

        if (queuedChanged)
        {
            OnPropertyChanged(nameof(QueuedBannerCount));
            OnPropertyChanged(nameof(HasQueuedBanners));
            OnPropertyChanged(nameof(QueuedBannersText));
            OnPropertyChanged(nameof(QueuedBannersWaitingText));
            OnPropertyChanged(nameof(QueuedBannersAutomationName));
        }

        if (kindChanged || textChanged)
        {
            OnPropertyChanged(nameof(CanRetryNotice));
            OnPropertyChanged(nameof(NoticeRetryText));
            OnPropertyChanged(nameof(ShowNoticeOpenLightsAction));
            OnPropertyChanged(nameof(ShowNoticeReenableLightsAction));
            OnPropertyChanged(nameof(ShowNoticeLogAction));
            OnPropertyChanged(nameof(ShowNoticeChooseTargetAction));
        }
    }

    private void SyncQueuedBanners(List<(NoticeKind Kind, BannerSeverity Severity, string? Text)> candidates)
    {
        var queuedTargetCount = Math.Max(0, candidates.Count - 1);
        if (queuedTargetCount == 0)
        {
            if (QueuedBanners.Count > 0)
            {
                QueuedBanners.Clear();
            }

            return;
        }

        // Remove any existing queued items that are no longer in the queued tail.
        for (var i = QueuedBanners.Count - 1; i >= 0; i--)
        {
            var existingKind = QueuedBanners[i].Kind;
            var stillQueued = false;
            for (var c = 1; c < candidates.Count; c++)
            {
                if (candidates[c].Kind == existingKind)
                {
                    stillQueued = true;
                    break;
                }
            }

            if (!stillQueued)
            {
                QueuedBanners.RemoveAt(i);
            }
        }

        // Align order and update properties in place so open flyout items do not churn.
        for (var c = 1; c < candidates.Count; c++)
        {
            var targetIndex = c - 1;
            var (kind, severity, text) = candidates[c];

            var existingIndex = -1;
            for (var i = targetIndex; i < QueuedBanners.Count; i++)
            {
                if (QueuedBanners[i].Kind == kind)
                {
                    existingIndex = i;
                    break;
                }
            }

            QueuedBannerItem item;
            if (existingIndex >= 0)
            {
                item = QueuedBanners[existingIndex];
                if (existingIndex != targetIndex)
                {
                    QueuedBanners.Move(existingIndex, targetIndex);
                }
            }
            else
            {
                item = new QueuedBannerItem(this, kind);
                QueuedBanners.Insert(targetIndex, item);
            }

            var isUpdate = kind is NoticeKind.UpdateInProgress or NoticeKind.UpdateAvailable;
            var showUpdateError = isUpdate ? HasUpdateError : ShowsNoticeUpdateError(kind);
            item.Update(
                severity: severity,
                title: isUpdate ? UpdateBannerTitle : string.Empty,
                caption: isUpdate ? UpdateBannerCaption : string.Empty,
                message: text ?? string.Empty,
                canInstallUpdates: isUpdate && CanInstallUpdates,
                isWaitingToInstall: isUpdate && IsWaitingToInstall,
                hasReleaseNotes: isUpdate && HasReleaseNotes,
                downloadProgressPercent: isUpdate ? DownloadProgressPercent : 0,
                updateError: showUpdateError ? UpdateError : null,
                showUpdateError: showUpdateError,
                canRetry: !isUpdate && CanRetryNoticeKind(kind),
                retryText: !isUpdate ? GetNoticeRetryText(kind) : string.Empty,
                isRetrying: IsRetryingNotice,
                showOpenLightsAction: !isUpdate && ShowsOpenLightsAction(kind),
                showLogAction: !isUpdate && ShowsLogAction(kind),
                showChooseTargetAction: !isUpdate && ShowsChooseTargetAction(kind),
                showReenableLightsAction: !isUpdate && ShowsReenableLightsAction(kind));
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
        if (!await TryEnterGateAsync(_testGate))
        {
            return;
        }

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
            ReleaseGate(_testGate);
        }
    }

    private void OnDeviceChanged(DeviceViewModel device, DeviceChangeScope scope)
    {
        var geometryChanged = (scope & DeviceChangeScope.GeometryLayout) != 0;
        var identityChanged = (scope & DeviceChangeScope.IdentityRoom) != 0;
        var lightingChanged = (scope & DeviceChangeScope.LightingState) != 0;

        if (lightingChanged && _sessionPoweredOffDeviceIds.Remove(device.Id))
        {
            device.IsSessionPoweredOff = false;
        }

        if ((_noLightsNotice is not null || _allLightsDisabledNotice is not null) && HasEnabledAddressedLight())
        {
            _noLightsNotice = null;
            _allLightsDisabledNotice = null;
            RefreshNotice();
        }

        if (geometryChanged)
        {
            _zones.Remove(device.Id);
        }

        if (!identityChanged)
        {
            // One light's slider doesn't change room membership, but its room shows the average brightness.
            RoomGroupSync.RefreshBrightness(RoomGroups, device);
            RoomGroupSync.RefreshBrightness(LightsPage.FilteredRoomGroups, device);
        }
        else if (SyncRoomGroups())
        {
            AmbientPage.RefreshTargets();
        }

        ConfigChanged(rebuildLayers: geometryChanged);

        if (geometryChanged)
        {
            LayoutPage.OnDeviceModelChanged(device);
        }

        LightsPage.OnDeviceModelChanged(device, scope);
        if (identityChanged && IsOverrideUndoVisible)
        {
            NotifyOverrideUndoChanged();
        }

        if (lightingChanged && device.HasLightingOverride)
        {
            ClearOverrideUndoSnapshot();
        }

        AmbientPage.OnDeviceModelChanged(device, scope);

        if (lightingChanged)
        {
            RefreshLightingStatus();
        }

        if (identityChanged)
        {
            if (_failedPowerOffDeviceIds.Contains(device.Id))
            {
                RebuildPowerOffWarning(unDismiss: false);
            }

            RefreshPowerOffStates();
        }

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

    internal void DeliverSnapshotForTesting(EngineSnapshot snapshot) => OnSnapshot(snapshot);

    private void OnSnapshot(EngineSnapshot snapshot)
    {
        if (_disposed)
        {
            return;
        }

        // Preserve an unshown queued frame when a newer frame-less snapshot arrives before the UI drains;
        // return the displaced frame only when a newer frame or capture error replaces it.
        while (true)
        {
            var previous = Volatile.Read(ref _latest);
            var next = snapshot;
            Core.Capture.ScreenFrame? displacedFrame = null;

            if (previous?.Frame is { } pendingFrame)
            {
                if (snapshot.Frame is null && snapshot.CaptureError is null && snapshot.CaptureState == CaptureHealthState.Active)
                {
                    next = snapshot with { Frame = pendingFrame };
                }
                else
                {
                    displacedFrame = pendingFrame;
                }
            }

            if (ReferenceEquals(Interlocked.CompareExchange(ref _latest, next, previous), previous))
            {
                if (displacedFrame is not null)
                {
                    Host.Engine.ReturnPreviewFrame(displacedFrame);
                }

                break;
            }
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

        var effectiveCaptureError = IsScreenSyncActive ? snapshot.CaptureError : null;
        var effectiveCaptureState = !IsScreenSyncActive
            ? CaptureHealthState.Active
            : !string.IsNullOrEmpty(effectiveCaptureError)
                ? CaptureHealthState.Error
                : snapshot.CaptureState;
        var effectiveCaptureNotice = IsScreenSyncActive && effectiveCaptureError is null ? snapshot.CaptureNotice : null;
        var captureHealthChanged = effectiveCaptureState != CaptureState
            || !string.Equals(effectiveCaptureError, CaptureError, StringComparison.Ordinal)
            || !string.Equals(effectiveCaptureNotice, CaptureNotice, StringComparison.Ordinal);

        var showPreview = IsPreviewPageVisible;
        var trayVisible = IsTrayFlyoutVisible;
        var needVisualColors = showPreview || statusDue || captureHealthChanged || CurrentPage is AppPage.Lights or AppPage.Ambient || trayVisible;
        if (!statusDue && !needVisualColors)
        {
            Host.Engine.ReturnPreviewFrame(snapshot.Frame);
            return;
        }

        _snapshotDevices.Clear();
        var snapshotDevices = snapshot.Devices;
        for (var i = 0; i < snapshotDevices.Count; i++)
        {
            var deviceSnapshot = snapshotDevices[i];
            _snapshotDevices[deviceSnapshot.DeviceId] = deviceSnapshot;
        }

        var visualColorsChanged = false;
        var pushVisualColors = showPreview || CurrentPage is AppPage.Lights or AppPage.Ambient || trayVisible;
        foreach (var device in Devices)
        {
            if (_snapshotDevices.TryGetValue(device.Id, out var state))
            {
                if (!_visualColors.TryGetValue(device.Id, out var previousVisual) || !ReferenceEquals(previousVisual, state.VisualColors))
                {
                    _visualColors[device.Id] = state.VisualColors;
                    visualColorsChanged = true;
                }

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
                    : device.IsSessionPoweredOff ? null
                    : device.EffectiveLightingMode == LightingMode.DeviceScene ? DescribeDeviceSceneStatus(device)
                    : null;
                if (reason is not null && (device.StatusText != reason || device.State is not null || device.VisualColors.Count > 0))
                {
                    device.ClearRuntime(reason);
                    if (_visualColors.Remove(device.Id))
                    {
                        visualColorsChanged = true;
                    }
                }
            }
        }

        if (visualColorsChanged)
        {
            VisualColorsChanged?.Invoke();
        }

        if (trayVisible)
        {
            UpdateScreenStrip(snapshot, _snapshotDevices);
        }

        if (statusDue || captureHealthChanged)
        {
            ApplyCaptureHealth(effectiveCaptureState, effectiveCaptureError, effectiveCaptureNotice);
            if (statusDue)
            {
                var details = effectiveCaptureError is null
                    ? BuildDetailFacts(snapshot, SplitFacts(snapshot.CaptureDescription))
                    : [];
                if (!details.SequenceEqual(DetailFacts))
                {
                    DetailFacts = details;
                }
            }

            UpdateSyncSummary();
        }

        if (showPreview)
        {
            // Frames only come while a preview is on screen; keep the last one while active rather than blanking it.
            // Clear it immediately when screen sync stops or capture pauses/fails so the preview never freezes on a stale frame.
            var captureActive = IsScreenSyncActive && effectiveCaptureState == CaptureHealthState.Active;
            if (snapshot.Frame is not null || !captureActive)
            {
                var shown = Preview.Frame;
                Preview.Frame = captureActive ? snapshot.Frame : null;
                if (shown is not null && !ReferenceEquals(shown, Preview.Frame))
                {
                    Host.Engine.ReturnPreviewFrame(shown);
                }

                if (!captureActive && snapshot.Frame is not null)
                {
                    Host.Engine.ReturnPreviewFrame(snapshot.Frame);
                }
            }

            Preview.Content = captureActive ? snapshot.Content : RectN.Full;
            Preview.ScreenAverage = captureActive ? snapshot.ScreenAverage : null;
            RebuildLayers(_snapshotDevices);
        }
        else
        {
            Host.Engine.ReturnPreviewFrame(snapshot.Frame);
        }
    }

    private static string DescribeDeviceSceneStatus(DeviceViewModel device) => device.CanPlayDeviceScenes
        ? $"Playing {device.LightingModeBadge} on the light itself"
        : "Can't play device scenes — pick another mode for this light";

    private void UpdateScreenStrip(EngineSnapshot snapshot, Dictionary<string, DeviceSnapshot> byId)
    {
        if (IsScreenSyncActive && SettingsPage.SyncMode == SyncMode.All && snapshot.ScreenAverage is { } average)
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
        var useA = !ReferenceEquals(ScreenStripColors, _stripBufferA);
        ref var buffer = ref useA ? ref _stripBufferA : ref _stripBufferB;
        if (buffer is null || buffer.Length != length)
        {
            buffer = new Rgb[length];
        }

        return buffer;
    }

    private string[] BuildDetailFacts(EngineSnapshot snapshot, string[] captureFacts)
    {
        var details = new string[captureFacts.Length + 4];
        for (var i = 0; i < captureFacts.Length; i++)
        {
            details[i] = captureFacts[i];
        }

        var n = captureFacts.Length;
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

    public void RefreshLightingStatus()
    {
        foreach (var device in Devices)
        {
            device.NotifyLightingModeChanged();
        }

        if ((_noLightsNotice is not null || _allLightsDisabledNotice is not null) && HasEnabledAddressedLight())
        {
            _noLightsNotice = null;
            _allLightsDisabledNotice = null;
            RefreshNotice();
        }

        if (!IsScreenSyncActive && (CaptureState != CaptureHealthState.Active || CaptureError is not null || CaptureNotice is not null))
        {
            ApplyCaptureHealth(CaptureHealthState.Active, null, null);
        }

        NotifyModeStateChanged();
        UpdateSyncSummary();
    }

    private void ApplyCaptureHealth(CaptureHealthState nextState, string? nextError, string? nextNotice)
    {
        var errorChanged = !string.Equals(CaptureError, nextError, StringComparison.Ordinal);
        var noticeChanged = !string.Equals(CaptureNotice, nextNotice, StringComparison.Ordinal);
        var stateChanged = CaptureState != nextState;

        if (nextState != CaptureHealthState.Error || errorChanged)
        {
            _captureErrorDismissed = false;
        }

        if (nextState != CaptureHealthState.Paused || noticeChanged)
        {
            _capturePausedDismissed = false;
        }

        CaptureError = nextError;
        CaptureNotice = nextNotice;
        CaptureState = nextState;

        if (stateChanged || errorChanged || noticeChanged)
        {
            RefreshNotice();
        }
    }

    private static bool IsMinimizedNotice(string? notice) =>
        notice is not null && (notice.Contains("minimis", StringComparison.OrdinalIgnoreCase)
            || notice.Contains("minimiz", StringComparison.OrdinalIgnoreCase));

    private static bool IsClosedNotice(string? notice) =>
        notice is not null && notice.Contains("closed", StringComparison.OrdinalIgnoreCase);

    private static string FormatPausedBannerMessage(string? notice)
    {
        if (string.IsNullOrWhiteSpace(notice))
        {
            return "Capture paused: the selected window is unavailable. Lights are paused until it is restored.";
        }

        return notice.StartsWith("Capture paused", StringComparison.OrdinalIgnoreCase)
            ? notice
            : $"Capture paused: {notice}";
    }

    private static string FormatPausedOverlayCaption(string? notice)
    {
        if (IsMinimizedNotice(notice))
        {
            return "Restore the minimized window or pick another capture source.";
        }

        if (IsClosedNotice(notice))
        {
            return "Reopen the closed window or pick another capture source.";
        }

        return "Open the target window or pick another capture source.";
    }

    private static string FormatPausedReason(string? notice)
    {
        if (IsMinimizedNotice(notice))
        {
            return "target window is minimized";
        }

        if (IsClosedNotice(notice))
        {
            return "target window was closed";
        }

        return "waiting for target window";
    }

    private void NotifyModeStateChanged()
    {
        OnPropertyChanged(nameof(EffectiveLightingSummary));
        OnPropertyChanged(nameof(HasAnyLightingOverrides));
        OnPropertyChanged(nameof(LightingOverrideCount));
        OnPropertyChanged(nameof(HasScreenSyncLights));
        OnPropertyChanged(nameof(HasAmbientLights));
        OnPropertyChanged(nameof(IsMixedMode));
        OnPropertyChanged(nameof(IsMixedActive));
        OnPropertyChanged(nameof(ActiveLightingMode));
        OnPropertyChanged(nameof(IsScreenSyncActive));
        OnPropertyChanged(nameof(IsAmbientActive));
        OnPropertyChanged(nameof(IsAmbientOnlyActive));
        OnPropertyChanged(nameof(IsCapturePaused));
        OnPropertyChanged(nameof(IsCaptureError));
        OnPropertyChanged(nameof(IsCaptureInterrupted));
        OnPropertyChanged(nameof(IsPreviewDimmed));
        OnPropertyChanged(nameof(HasInformationalCaptureNotice));
        OnPropertyChanged(nameof(SyncButtonText));
        OnPropertyChanged(nameof(PowerButtonText));
        OnPropertyChanged(nameof(PowerButtonToolTip));
        OnPropertyChanged(nameof(TrayToolTipText));
        OnPropertyChanged(nameof(SyncActiveDotAutomationName));
        OnPropertyChanged(nameof(SyncPreviewOverlayTitle));
        OnPropertyChanged(nameof(SyncPreviewOverlayCaption));
        OnPropertyChanged(nameof(AmbientPreviewOverlayText));
        OnPropertyChanged(nameof(ActiveBrightnessPercent));
        SyncPage?.NotifyState();
    }

    private void UpdateSyncSummary()
    {
        if (!IsSyncing)
        {
            SyncHeadline = OffHeadline;
            TrayHeadline = TrayOffHeadline;
            OnPropertyChanged(nameof(LightingMode));
            AmbientPage?.NotifyState();
            return;
        }

        var active = Devices.Where(d => d.Enabled && !d.IsSessionPoweredOff && !string.IsNullOrWhiteSpace(d.Address)).ToList();

        // A light playing its own firmware scene has no connection to Sparkie to wait for.
        var running = active.Count(d => d.State == OutputState.Running || d.EffectiveLightingMode == LightingMode.DeviceScene);
        var summary = CountEffectiveModes();
        var syncCount = summary.ScreenSyncCount;
        var ambientCount = summary.AmbientCount;
        var isMixed = syncCount > 0 && ambientCount > 0;
        var lighting = Host.Config.Lighting;

        if (syncCount > 0 && CaptureState == CaptureHealthState.Error)
        {
            if (isMixed)
            {
                SyncHeadline = $"Screen capture problem · {ambientCount} ambient";
                TrayHeadline = $"Mixed · Screen capture problem · {ambientCount} ambient";
            }
            else
            {
                SyncHeadline = "Screen capture problem — lights are paused";
                TrayHeadline = "Error · Screen capture problem";
            }
        }
        else if (syncCount > 0 && CaptureState == CaptureHealthState.Paused)
        {
            if (isMixed)
            {
                SyncHeadline = $"Capture paused · {ambientCount} ambient";
                TrayHeadline = $"Mixed · Capture paused · {ambientCount} ambient";
            }
            else
            {
                var reason = FormatPausedReason(CaptureNotice);
                SyncHeadline = $"Capture paused — {reason}";
                TrayHeadline = $"Paused · {char.ToUpperInvariant(reason[0])}{reason[1..]}";
            }
        }
        else if (active.Count == 0)
        {
            SyncHeadline = "No lights to send to — add one on the Lights page";
            TrayHeadline = lighting.Mode == LightingMode.ScreenSync
                ? "On · " + SyncHeadline
                : "Ambient · " + SyncHeadline;
        }
        else if (running == 0)
        {
            SyncHeadline = isMixed || syncCount > 0
                ? $"Connecting to {active.Count} {(active.Count == 1 ? "light" : "lights")}…"
                : $"Ambient · connecting to {active.Count} {(active.Count == 1 ? "light" : "lights")}…";
            TrayHeadline = isMixed
                ? "Mixed · " + SyncHeadline
                : syncCount > 0
                    ? "On · " + SyncHeadline
                    : SyncHeadline;
        }
        else if (isMixed)
        {
            SyncHeadline = $"{syncCount} {(syncCount == 1 ? "light" : "lights")} syncing · {ambientCount} ambient";
            TrayHeadline = "Mixed · " + SyncHeadline;
        }
        else if (ambientCount > 0)
        {
            var firstEffective = active[0].EffectiveLighting;
            var allSameMode = active.All(d => d.EffectiveLightingMode == firstEffective.Mode);
            if (allSameMode && firstEffective.Mode == LightingMode.SolidColor &&
                active.All(d => d.EffectiveLighting.SolidColor == firstEffective.SolidColor))
            {
                SyncHeadline = $"Ambient · {running} {(running == 1 ? "light" : "lights")} showing {firstEffective.SolidColor.ToHex()}";
            }
            else if (allSameMode && firstEffective.Mode == LightingMode.Gradient)
            {
                SyncHeadline = $"Ambient · {running} {(running == 1 ? "light" : "lights")} showing gradient";
            }
            else if (allSameMode && firstEffective.Mode == LightingMode.Scene &&
                     active.All(d => string.Equals(d.EffectiveLighting.SceneId, firstEffective.SceneId, StringComparison.OrdinalIgnoreCase)))
            {
                SyncHeadline = $"Ambient · {running} {(running == 1 ? "light" : "lights")} playing {LightingScenes.Find(firstEffective.SceneId).Name}";
            }
            else if (allSameMode && firstEffective.Mode == LightingMode.DeviceScene)
            {
                SyncHeadline = active.All(d => d.EffectiveLighting.MatchesForActiveMode(firstEffective))
                    ? $"Ambient · {running} {(running == 1 ? "light" : "lights")} playing {active[0].LightingModeBadge}"
                    : $"Ambient · {running} {(running == 1 ? "light" : "lights")} playing their own scenes";
            }
            else if (allSameMode && firstEffective.Mode == LightingMode.HardwareMetric)
            {
                var firstMetric = (firstEffective.HardwareMetric ?? new HardwareMetricSettings()).Metric;
                var sameMetric = active.All(d => (d.EffectiveLighting.HardwareMetric ?? new HardwareMetricSettings()).Metric == firstMetric);
                SyncHeadline = sameMetric
                    ? $"Ambient · {running} {(running == 1 ? "light" : "lights")} showing {HardwareMetricSettings.GetDisplayName(firstMetric)}"
                    : $"Ambient · {running} {(running == 1 ? "light" : "lights")} showing hardware sensors";
            }
            else
            {
                SyncHeadline = $"Ambient · {running} {(running == 1 ? "light" : "lights")} on custom modes";
            }

            TrayHeadline = SyncHeadline;
        }
        else
        {
            SyncHeadline = running == active.Count
                ? $"{active.Count} {(active.Count == 1 ? "light" : "lights")} following your screen"
                : $"{running} of {active.Count} lights following your screen";
            TrayHeadline = "On · " + SyncHeadline;
        }

        OnPropertyChanged(nameof(LightingMode));
        if (!IsSyncing)
        {
            RebuildLayers();
        }

        AmbientPage?.NotifyState();
    }

    private bool IsPreviewPageVisible => IsWindowVisible && CurrentPage is AppPage.Sync or AppPage.Layout;

    /// <summary>Screen copies are only made for the pages that show them (Sync and Layout) while the window is open.</summary>
    private void UpdatePreviewDemand() =>
        Host.Engine.PreviewFrames = IsPreviewPageVisible;

    /// <summary>Log flushing only runs while the Logs page is actually visible.</summary>
    private void UpdateLogPageActive() =>
        LogPage.SetActive(IsWindowVisible && CurrentPage == AppPage.Log);

    /// <summary>Hardware sensors are only read for the Ambient page while it is actually visible.</summary>
    private void UpdateAmbientPageActive() =>
        AmbientPage.SetActive(IsWindowVisible && CurrentPage == AppPage.Ambient);

    private void RebuildLayers(Dictionary<string, DeviceSnapshot>? runtime = null)
    {
        var current = Preview.Layers;
        var deviceCount = Devices.Count;
        if (current.Count == deviceCount)
        {
            var unchanged = true;
            for (var i = 0; i < deviceCount; i++)
            {
                var device = Devices[i];
                var placed = GetOrResolveZones(device);
                var existing = current[i];
                IReadOnlyList<Rgb>? incomingColors;
                if (runtime is not null)
                {
                    incomingColors = runtime.TryGetValue(device.Id, out var state) ? state.VisualColors : null;
                }
                else if (IsSyncing && existing.Id == device.Id && existing.Colors is { Count: > 0 } preserved && preserved.Count == placed.Zones.Length)
                {
                    incomingColors = preserved;
                }
                else
                {
                    incomingColors = null;
                }

                var incomingLighting = CreatePreviewLightingState(device.EffectiveLighting);
                if (existing.Id != device.Id ||
                    existing.Name != device.Title ||
                    existing.Enabled != device.Enabled ||
                    !ReferenceEquals(existing.Zones, placed.Zones) ||
                    !ReferenceEquals(existing.PlacementZones, placed.PlacementZones) ||
                    !ReferenceEquals(existing.Leaders, placed.Leaders) ||
                    existing.RoomTransform != RoomTransform.FromDevice(device.Model) ||
                    !ReferenceEquals(existing.PhysicalLayout, placed.PhysicalLayout) ||
                    existing.LightingState != incomingLighting ||
                    !ReferenceEquals(existing.ExcludedSegments, placed.ExcludedSegments) ||
                    !ColorsMatchForZones(existing.Colors, incomingColors, placed.Zones.Length))
                {
                    unchanged = false;
                    break;
                }
            }

            if (unchanged)
            {
                return;
            }
        }

        var layers = new List<PreviewLayer>(deviceCount);
        for (var i = 0; i < deviceCount; i++)
        {
            var device = Devices[i];
            var placed = GetOrResolveZones(device);
            var existingColors = i < current.Count && current[i].Id == device.Id ? current[i].Colors : null;
            IReadOnlyList<Rgb>? colors = null;
            if (runtime is not null)
            {
                if (runtime.TryGetValue(device.Id, out var state))
                {
                    colors = ColorsForZones(state.VisualColors, placed.Zones.Length, existingColors);
                }
            }
            else if (IsSyncing && existingColors is { Count: > 0 } && existingColors.Count == placed.Zones.Length)
            {
                colors = existingColors;
            }

            layers.Add(new PreviewLayer(
                device.Id,
                device.Title,
                placed.Zones,
                colors,
                device.Enabled,
                placed.Leaders,
                RoomTransform.FromDevice(device.Model),
                placed.PhysicalLayout,
                CreatePreviewLightingState(device.EffectiveLighting),
                placed.ExcludedSegments,
                placed.PlacementZones));
        }

        Preview.Layers = layers;
    }

    private PreviewLightingState CreatePreviewLightingState(LightingSettings lighting)
    {
        var hwColor = default(Rgb);
        if (lighting.Mode == LightingMode.HardwareMetric)
        {
            var hw = lighting.HardwareMetric ?? new HardwareMetricSettings();
            var stops = LightingSettings.NormalizeGradientStops(hw.ColorRamp);
            var reading = Host.Telemetry.Current.GetValue(hw.Metric);
            var normalized = reading is double v && double.IsFinite(v)
                ? HardwareMetricRenderer.NormalizeReading(v, hw.LowThreshold, hw.HighThreshold)
                : 0.5;
            hwColor = LightingGradients.SampleSrgb(stops.ToArray(), normalized);
        }

        return new PreviewLightingState(
            lighting.Mode,
            lighting.SolidColor,
            LightingScenes.Find(lighting.SceneId).Id,
            (float)Math.Clamp(lighting.Brightness, LightingSettings.MinBrightness, LightingSettings.MaxBrightness),
            lighting.SpatialScenes,
            (float)lighting.SceneDirectionDegrees,
            ImmutableArray.CreateRange(LightingSettings.NormalizeGradientStops(lighting.GradientStops)),
            lighting.GradientSpatial,
            (float)lighting.GradientAngleDegrees,
            hwColor);
    }

    private LogDiagnosticSnapshot CreateLogDiagnostics()
    {
        var version = typeof(MainViewModel).Assembly.GetName().Version?.ToString(3) ?? "unknown";
        var os = System.Runtime.InteropServices.RuntimeInformation.OSDescription;
        var providerName = Host.Platform.Capture.GetType().Name;
        var captureDetail = IsSyncing && !string.IsNullOrWhiteSpace(_latest?.CaptureDescription)
            ? $"{providerName} ({_latest.CaptureDescription})"
            : $"{providerName} ({Host.Config.Capture.Backend})";
        return new LogDiagnosticSnapshot(version, os, captureDetail, Devices.Count);
    }

    private (RectN?[] Zones, RectN?[]? PlacementZones, int[]? Leaders, DevicePhysicalLayout PhysicalLayout, int[]? ExcludedSegments) GetOrResolveZones(DeviceViewModel device)
    {
        if (!_zones.TryGetValue(device.Id, out var placed))
        {
            var resolvedZones = LayoutBuilder.ResolveVisualZones(device.Model);
            var physicalLayout = DeviceGeometryBuilder.Build(device.Model);
            var excluded = device.Model.ExcludedSegments is { Count: > 0 } rawExcluded
                ? rawExcluded.Where(i => i >= 0 && i < resolvedZones.Length).Distinct().OrderBy(i => i).ToArray()
                : null;
            if (excluded is { Length: 0 })
            {
                excluded = null;
            }
            var placementZones = excluded is not null ? LayoutBuilder.ResolvePlacementZones(device.Model) : null;
            placed = (resolvedZones, placementZones, SegmentGroups.Leaders(resolvedZones.Length, device.Model.Groups), physicalLayout, excluded);
            _zones[device.Id] = placed;
        }

        return placed;
    }

    private static bool ColorsMatchForZones(IReadOnlyList<Rgb>? existing, IReadOnlyList<Rgb>? incoming, int zoneCount)
    {
        if (incoming is null || incoming.Count == 0)
        {
            return existing is null;
        }

        if (incoming.Count == 1 && zoneCount > 1)
        {
            return existing is not null && existing.Count == zoneCount && AllEqual(existing, incoming[0]);
        }

        return ColorsEqual(existing, incoming);
    }

    private static bool ColorsEqual(IReadOnlyList<Rgb>? a, IReadOnlyList<Rgb>? b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        if (a is null || b is null || a.Count != b.Count)
        {
            return false;
        }

        for (var i = 0; i < a.Count; i++)
        {
            if (a[i] != b[i])
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>What reading names from the Govee Home app changed: lights renamed, lights that kept a name typed in
/// Sparkie, and lights Govee's list doesn't have.</summary>
internal readonly record struct GoveeNameResult(int Renamed, int Kept, int Unmatched);
