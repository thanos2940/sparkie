using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sparkie.Core.Color;
using Sparkie.Core.Lighting;
using Sparkie.Core.Logging;
using Sparkie.Core.Telemetry;
using CoreGradientStop = Sparkie.Core.Lighting.GradientStop;

namespace Sparkie.App.ViewModels;

public sealed partial class HardwareMetricOptionViewModel : ObservableObject
{
    private readonly Action<HardwareMetricKind> _select;

    public HardwareMetricOptionViewModel(HardwareMetricKind metric, Action<HardwareMetricKind> select)
    {
        Metric = metric;
        _select = select;
        ShortName = HardwareMetricSettings.GetShortName(metric);
        DisplayName = HardwareMetricSettings.GetDisplayName(metric);
        PillText = ShortName;
    }

    public HardwareMetricKind Metric { get; }

    public string ShortName { get; }

    public string DisplayName { get; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    [ObservableProperty]
    public partial bool IsAvailable { get; set; }

    [ObservableProperty]
    public partial string PillText { get; set; }

    [ObservableProperty]
    public partial string? ToolTip { get; set; }

    [RelayCommand(CanExecute = nameof(IsAvailable))]
    private void Select() => _select(Metric);

    partial void OnIsAvailableChanged(bool value) => SelectCommand.NotifyCanExecuteChanged();
}

public sealed partial class AmbientPageViewModel : IDisposable
{
    private static readonly HardwareMetricKind[] AllHardwareMetrics =
    [
        HardwareMetricKind.GpuTemperature,
        HardwareMetricKind.GpuLoad,
        HardwareMetricKind.CpuLoad,
        HardwareMetricKind.VramUsage,
        HardwareMetricKind.RamUsage,
    ];

    private Action<HardwareTelemetrySnapshot>? _telemetryUpdatedHandler;
    private Action<HardwareTelemetrySnapshot>? _telemetryProbedHandler;
    private IDisposable? _telemetryLease;
    private DispatcherTimer? _hardwareStallTimer;
    private bool _pageActive;
    private bool _trayShowsHardware;
    private AmbientTargetOption? _deferredHardwareTarget;
    private HardwareLiveState _notifiedLiveState;
    private HardwareMetricSettings? _cachedHardwareRampTarget;
    private List<CoreGradientStop>? _cachedHardwareRampStops;
    private HardwareTelemetrySnapshot _latestTelemetry = HardwareTelemetrySnapshot.Unavailable;
    private DateTimeOffset? _lastTelemetryReceivedUtc;
    private int _selectedHardwareRampStopIndex;
    private string _hardwareStopHexColor = string.Empty;
    private double _hardwareStopHue;
    private double _hardwareStopSaturation = 100;
    private Color? _lastHardwareHueColor;
    private bool _updatingHardwareStopHex;
    private bool _hardwareDisposed;

    internal static readonly TimeSpan HardwareStallThreshold = HardwareTelemetrySnapshot.StallThreshold;

    public ObservableCollection<HardwareMetricOptionViewModel> HardwareMetrics { get; } = [];

    public ObservableCollection<GradientPresetItemViewModel> HardwareRampPresets { get; } = [];

    public bool IsHardwareMode
    {
        get => _activeAmbientTab == LightingMode.HardwareMetric;
        set
        {
            if (value)
            {
                // Browsing the Hardware tab must never mutate per-light overrides or persist fallback sensors.
                SetTab(LightingMode.HardwareMetric);
            }
        }
    }

    public bool HasAnyAvailableHardwareMetric
    {
        get
        {
            var telemetry = _main.Host.Telemetry;
            for (var i = 0; i < AllHardwareMetrics.Length; i++)
            {
                if (telemetry.IsMetricSupported(AllHardwareMetrics[i]))
                {
                    return true;
                }
            }

            return false;
        }
    }

    public Rgb HardwareSelectedStopColor
    {
        get
        {
            var stops = HardwareRampStops;
            if (stops.Count == 0)
            {
                return new Rgb(255, 168, 92);
            }

            var idx = Math.Clamp(_selectedHardwareRampStopIndex, 0, stops.Count - 1);
            return stops[idx].Color;
        }
        set
        {
            if (!_updatingHardwareStopHex)
            {
                SetSelectedHardwareRampStopColor(value, updateHsb: true, syncHex: true);
            }
        }
    }

    private HardwareMetricSettings TargetHardwareMetric =>
        TargetLighting.HardwareMetric ??= new HardwareMetricSettings();

    public HardwareMetricKind ActiveHardwareMetric => TargetHardwareMetric.Metric;

    public string HardwareMetricDisplayName => HardwareMetricSettings.GetDisplayName(ActiveHardwareMetric);

    public string HardwareRampTitle => ActiveHardwareMetric == HardwareMetricKind.GpuTemperature
        ? "Thermal colour ramp"
        : "Metric colour ramp";

    public string HardwareRampStopCountText => $"{GetCachedHardwareRampStops().Count} stops";

    public IReadOnlyList<CoreGradientStop> HardwareRampStops => GetCachedHardwareRampStops();

    public int SelectedHardwareRampStopIndex
    {
        get
        {
            var count = HardwareRampStops.Count;
            return count == 0 ? 0 : Math.Clamp(_selectedHardwareRampStopIndex, 0, count - 1);
        }
        set
        {
            var stops = GetCachedHardwareRampStops();
            var clamped = stops.Count == 0 ? 0 : Math.Clamp(value, 0, stops.Count - 1);
            if (_selectedHardwareRampStopIndex != clamped)
            {
                _selectedHardwareRampStopIndex = clamped;
                OnPropertyChanged();
                SyncHardwareStopColorFromSelected();
            }
        }
    }

    public bool CanAddHardwareRampStop => HardwareRampStops.Count < LightingSettings.MaxGradientStops;

    public bool CanRemoveHardwareRampStop => HardwareRampStops.Count > LightingSettings.MinGradientStops;

    public double HardwareStopHue
    {
        get => _hardwareStopHue;
        set
        {
            if (!double.IsFinite(value) || _updatingHardwareStopHex)
            {
                return;
            }

            var clamped = Math.Clamp(value, 0, 360);
            if (SetProperty(ref _hardwareStopHue, clamped))
            {
                UpdateHardwareStopHueBrushes();
                ApplyHardwareStopHsb();
            }
        }
    }

    public double HardwareStopSaturationPercent
    {
        get => _hardwareStopSaturation;
        set
        {
            if (!double.IsFinite(value) || _updatingHardwareStopHex)
            {
                return;
            }

            var clamped = Math.Clamp(value, 0, 100);
            if (SetProperty(ref _hardwareStopSaturation, clamped))
            {
                ApplyHardwareStopHsb();
            }
        }
    }

    public string HardwareStopHexColor
    {
        get => _hardwareStopHexColor;
        set
        {
            var next = value ?? string.Empty;
            if (SetProperty(ref _hardwareStopHexColor, next) && !_updatingHardwareStopHex)
            {
                if (Rgb.TryParseHex(next, out var parsed))
                {
                    IsHardwareStopHexInvalid = false;
                    SetSelectedHardwareRampStopColor(parsed, updateHsb: true, syncHex: false);
                }
                else
                {
                    IsHardwareStopHexInvalid = true;
                }
            }
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HardwareStopHexHint))]
    public partial bool IsHardwareStopHexInvalid { get; private set; }

    public string HardwareStopHexHint => IsHardwareStopHexInvalid
        ? "Invalid hex — use #RRGGBB"
        : "Use 6-digit hex, e.g. #FF9B3D";

    [ObservableProperty]
    public partial IBrush HardwareLiveSwatchBrush { get; private set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial IBrush HardwareSelectedStopBrush { get; private set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial IBrush HardwareStopHueBrush { get; private set; } = Brushes.Red;

    [ObservableProperty]
    public partial IBrush HardwareStopSaturationTrackBrush { get; private set; } = Brushes.Transparent;

    public string HardwareLiveValueText
    {
        get
        {
            var metric = ActiveHardwareMetric;
            if (_latestTelemetry.GetValue(metric) is double v && double.IsFinite(v))
            {
                return HardwareMetricSettings.FormatValue(metric, v);
            }

            return "—";
        }
    }

    public bool IsHardwareSensorLive =>
        _latestTelemetry.HasValidValue(ActiveHardwareMetric) && !IsHardwareSensorStalled;

    /// <summary>
    /// The sensor works on this PC but has gone quiet: either no snapshot arrives any more, or they arrive without a
    /// value for it. Only judged while this page is listening to the sensors.
    /// </summary>
    public bool IsHardwareSensorStalled =>
        _telemetryLease is not null
        && _main.Host.Telemetry.IsMetricSupported(ActiveHardwareMetric)
        && (_latestTelemetry.HasValidValue(ActiveHardwareMetric)
            ? _lastTelemetryReceivedUtc is DateTimeOffset last && (_main.UtcNow() - last) >= HardwareStallThreshold
            : _main.Host.Telemetry.GetMetricHealth(ActiveHardwareMetric) == HardwareMetricHealth.Stalled);

    public bool IsHardwareSensorUnavailable =>
        !_main.Host.Telemetry.IsMetricSupported(ActiveHardwareMetric);

    public bool ShowHardwareRetryButton => IsHardwareSensorStalled || IsHardwareSensorUnavailable;

    public string HardwareLiveStatusText
    {
        get
        {
            if (IsReprobingHardwareSensors)
            {
                return "Retrying…";
            }

            var metric = ActiveHardwareMetric;
            if (!_main.Host.Telemetry.IsMetricSupported(metric))
            {
                return "Unavailable";
            }

            if (IsHardwareSensorStalled)
            {
                return "Paused";
            }

            if (_latestTelemetry.HasValidValue(metric))
            {
                return "Live";
            }

            return "Waiting for first reading…";
        }
    }

    public bool HasHardwareUnavailableNote => !string.IsNullOrEmpty(HardwareUnavailableNote);

    public string HardwareUnavailableNote
    {
        get
        {
            var telemetry = _main.Host.Telemetry;
            var metric = ActiveHardwareMetric;
            var metricName = HardwareMetricSettings.GetDisplayName(metric);
            if (!telemetry.IsMetricSupported(metric))
            {
                return $"This PC isn't sharing {metricName}. Your lights haven't changed.";
            }

            if (IsHardwareSensorStalled)
            {
                return _latestTelemetry.HasValidValue(metric)
                    ? $"Readings for {metricName} have paused. Lights are holding the last colour."
                    : $"{metricName} has stopped sending readings. Lights show the low-threshold colour until it's back.";
            }

            if (!telemetry.IsMetricSupported(HardwareMetricKind.GpuTemperature))
            {
                var reason = telemetry.GetUnavailableReason(HardwareMetricKind.GpuTemperature);
                if (!string.IsNullOrWhiteSpace(reason))
                {
                    return reason;
                }
            }

            return string.Empty;
        }
    }

    /// <summary>True while "Try again" is looking for the sensors, which can take a few seconds.</summary>
    [ObservableProperty]
    public partial bool IsReprobingHardwareSensors { get; private set; }

    partial void OnIsReprobingHardwareSensorsChanged(bool value) => NotifyHardwareLiveState();

    [RelayCommand]
    private async Task RetryHardwareSensorAsync()
    {
        if (_hardwareDisposed)
        {
            return;
        }

        var telemetry = _main.Host.Telemetry;
        IsReprobingHardwareSensors = true;
        try
        {
            await Task.Run(telemetry.Reprobe);
        }
        catch (Exception ex)
        {
            _main.Host.Log.Warn("Telemetry", "Couldn't look for hardware sensors again.", ex);
        }
        finally
        {
            IsReprobingHardwareSensors = false;
        }

        if (_hardwareDisposed)
        {
            return;
        }

        // Only a new snapshot counts as a sign of life; the old one would show a dead sensor as live again.
        if (!ReferenceEquals(telemetry.Current, _latestTelemetry))
        {
            ApplyTelemetrySnapshot(telemetry.Current);
        }
        else
        {
            RefreshHardwareMetricPills();
            UpdateHardwareLiveVisuals();
        }
    }

    public bool IsHardwareWholeLight
    {
        get => TargetHardwareMetric.DisplayStyle == HardwareDisplayStyle.WholeLight;
        set
        {
            if (value)
            {
                SetHardwareDisplayStyle(HardwareDisplayStyle.WholeLight);
            }
        }
    }

    public bool IsHardwareLevelGauge
    {
        get => TargetHardwareMetric.DisplayStyle == HardwareDisplayStyle.LevelGauge;
        set
        {
            if (value)
            {
                SetHardwareDisplayStyle(HardwareDisplayStyle.LevelGauge);
            }
        }
    }

    public double HardwareLowThresholdMin => HardwareMetricSettings.GetMetricRange(ActiveHardwareMetric).MinBound;

    public double HardwareLowThresholdMax =>
        Math.Max(HardwareLowThresholdMin, HardwareHighThreshold - HardwareMetricSettings.MinThresholdGap);

    public double HardwareHighThresholdMin =>
        Math.Min(HardwareHighThresholdMax, HardwareLowThreshold + HardwareMetricSettings.MinThresholdGap);

    public double HardwareHighThresholdMax => HardwareMetricSettings.GetMetricRange(ActiveHardwareMetric).MaxBound;

    public double HardwareLowThreshold
    {
        get => Math.Round(TargetHardwareMetric.LowThreshold);
        set => ApplyHardwareThreshold(value, isLow: true);
    }

    public double HardwareHighThreshold
    {
        get => Math.Round(TargetHardwareMetric.HighThreshold);
        set => ApplyHardwareThreshold(value, isLow: false);
    }

    private void ApplyHardwareThreshold(double value, bool isLow)
    {
        if (!double.IsFinite(value))
        {
            return;
        }

        var clamped = ClampHardwareThreshold(TargetHardwareMetric, value, isLow);
        var shouldActivate = ShouldActivateHardware(out var modeChanged);
        var changed = MutateTargetLighting(
            differs: l => l.HardwareMetric is null || Math.Abs((isLow ? l.HardwareMetric.LowThreshold : l.HardwareMetric.HighThreshold) - clamped) > 1e-6,
            apply: editable =>
            {
                var hw = editable.HardwareMetric ??= new HardwareMetricSettings();
                hw.Normalize();

                // Lights in a room can use different thresholds (or sensors), so each keeps its own gap.
                if (isLow)
                {
                    hw.LowThreshold = ClampHardwareThreshold(hw, clamped, isLow: true);
                }
                else
                {
                    hw.HighThreshold = ClampHardwareThreshold(hw, clamped, isLow: false);
                }

                if (shouldActivate)
                {
                    editable.Mode = LightingMode.HardwareMetric;
                }
            },
            notifySpecific: () =>
            {
                if (shouldActivate)
                {
                    SetActiveAmbientTab(LightingMode.HardwareMetric);
                    NotifyModeTabProperties();
                }

                NotifyHardwareThresholdChanged(isLow);
                UpdateHardwareLiveSwatch();
            },
            lightweightDrag: !shouldActivate,
            commitConfig: !shouldActivate);

        if (changed && shouldActivate)
        {
            _ = EnsureAmbientRunningAsync(modeChanged);
        }
    }

    private static double ClampHardwareThreshold(HardwareMetricSettings hw, double value, bool isLow)
    {
        const double gap = HardwareMetricSettings.MinThresholdGap;
        var (minBound, maxBound, _, _, _) = HardwareMetricSettings.GetMetricRange(hw.Metric);
        return isLow
            ? Math.Clamp(Math.Round(value), minBound, Math.Max(minBound, Math.Min(maxBound, hw.HighThreshold) - gap))
            : Math.Clamp(Math.Round(value), Math.Min(maxBound, Math.Max(minBound, hw.LowThreshold) + gap), maxBound);
    }

    /// <summary>Whether editing a Hardware control should also switch the target's lights to Hardware.</summary>
    private bool ShouldActivateHardware(out bool modeChanged)
    {
        modeChanged = AnyTargetDiffers(l => l.Mode != LightingMode.HardwareMetric);
        return IsTargetingAllLights
            ? !IsAmbientActive || TargetLighting.Mode != LightingMode.HardwareMetric
            : !_main.IsSyncing || modeChanged;
    }

    public string HardwareLowThresholdText => HardwareMetricSettings.FormatValue(ActiveHardwareMetric, HardwareLowThreshold);

    public string HardwareHighThresholdText => HardwareMetricSettings.FormatValue(ActiveHardwareMetric, HardwareHighThreshold);

    public string HardwareRampTick0 => FormatRampTick(0.0, plusSuffix: false);

    public string HardwareRampTick1 => FormatRampTick(1.0 / 3.0, plusSuffix: false);

    public string HardwareRampTick2 => FormatRampTick(2.0 / 3.0, plusSuffix: false);

    public string HardwareRampTick3 => FormatRampTick(1.0, plusSuffix: true);

    public bool HardwareCriticalPulse
    {
        get => TargetHardwareMetric.CriticalPulse;
        set
        {
            if (TargetHardwareMetric.CriticalPulse != value)
            {
                var (lightings, affectedDevices) = GetOrCreateEditableTargets();
                foreach (var editable in lightings)
                {
                    editable.HardwareMetric ??= new HardwareMetricSettings();
                    editable.HardwareMetric.CriticalPulse = value;
                }

                OnPropertyChanged();
                NotifyOverridePropertiesChanged();
                NotifyAffectedDevices(affectedDevices);
                ApplyHardwareEditLive();
            }
        }
    }

    public string HardwareCriticalPulseSubtitle => $"Pulse above {HardwareHighThresholdText}";

    private void InitializeHardwareMode()
    {
        foreach (var metric in AllHardwareMetrics)
        {
            HardwareMetrics.Add(new HardwareMetricOptionViewModel(metric, SelectHardwareMetric));
        }

        foreach (var preset in HardwareMetricRenderer.RampPresets)
        {
            HardwareRampPresets.Add(new GradientPresetItemViewModel(preset, SelectHardwareRampPreset));
        }

        _latestTelemetry = _main.Host.Telemetry.Current;
        if (_main.Host.Telemetry.IsProbed)
        {
            ApplySharedHardwareMetricFallback();
        }
        else
        {
            // Whoever needs the sensors first (this page, the tray or a light) makes them answer.
            _telemetryProbedHandler = _ => Dispatcher.UIThread.Post(OnHardwareProbed);
            _main.Host.Telemetry.Updated += _telemetryProbedHandler;
        }

        SyncHardwareStopColorFromSelected();
        RefreshHardwareMetricPills();
        RefreshHardwareRampPresetSelections();
        UpdateHardwareLiveSwatch();
        _notifiedLiveState = CaptureHardwareLiveState();
    }

    /// <summary>Raised on the UI thread after a new sensor snapshot was taken over.</summary>
    internal event Action? HardwareTelemetryApplied;

    /// <summary>Set by the main window: whether this page can be seen. Sensors aren't read for a page nobody looks at.</summary>
    internal void SetActive(bool active)
    {
        _pageActive = active;
        UpdateHardwareTelemetryDemand();
    }

    /// <summary>Set by the tray flyout while it is open and shows a live sensor reading.</summary>
    internal void SetTrayShowsHardware(bool shows)
    {
        _trayShowsHardware = shows;
        UpdateHardwareTelemetryDemand();
    }

    private void SetActiveAmbientTab(LightingMode mode)
    {
        _activeAmbientTab = mode;
        if (mode != LightingMode.HardwareMetric)
        {
            _deferredHardwareTarget = null;
        }

        UpdateHardwareTelemetryDemand();
    }

    private void UpdateHardwareTelemetryDemand()
    {
        var wanted = !_hardwareDisposed && ((_pageActive && IsHardwareMode) || _trayShowsHardware || _deferredHardwareTarget is not null);
        if (wanted == (_telemetryLease is not null))
        {
            return;
        }

        var telemetry = _main.Host.Telemetry;
        if (!wanted)
        {
            telemetry.Updated -= _telemetryUpdatedHandler;
            _telemetryUpdatedHandler = null;
            _hardwareStallTimer?.Stop();
            _telemetryLease?.Dispose();
            _telemetryLease = null;
            return;
        }

        // A snapshot posted for an earlier visit finds another handler in place and is dropped.
        Action<HardwareTelemetrySnapshot>? handler = null;
        handler = snapshot =>
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                ApplyIfCurrent(snapshot);
            }
            else
            {
                Dispatcher.UIThread.Post(() => ApplyIfCurrent(snapshot));
            }
        };
        void ApplyIfCurrent(HardwareTelemetrySnapshot snapshot)
        {
            if (ReferenceEquals(_telemetryUpdatedHandler, handler))
            {
                ApplyTelemetrySnapshot(snapshot);
            }
        }

        _telemetryUpdatedHandler = handler;
        telemetry.Updated += handler;
        _telemetryLease = telemetry.AcquireLease();
        ApplyTelemetrySnapshot(telemetry.Current);

        // When snapshots stop coming nothing else would notice that the reading has gone stale.
        _hardwareStallTimer ??= new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => NotifyHardwareLiveState());
        _hardwareStallTimer.Start();
    }

    private void DeferHardwareActivation()
    {
        _deferredHardwareTarget = _selectedTarget;
        UpdateHardwareTelemetryDemand();
    }

    /// <summary>The sensors have been looked for: settle on one that works, then do what had to wait for the answer.</summary>
    private void OnHardwareProbed()
    {
        var telemetry = _main.Host.Telemetry;
        if (_hardwareDisposed || _telemetryProbedHandler is null || !telemetry.IsProbed)
        {
            return;
        }

        telemetry.Updated -= _telemetryProbedHandler;
        _telemetryProbedHandler = null;

        if (ApplySharedHardwareMetricFallback() && _main.IsSyncing)
        {
            _main.Host.Engine.UpdateConfig(_main.BuildEngineConfigSnapshot());
        }

        ApplyTelemetrySnapshot(telemetry.Current);
        NotifyHardwarePropertiesChanged();
        OnPropertyChanged(nameof(AmbientHeadline));

        var target = _deferredHardwareTarget;
        _deferredHardwareTarget = null;
        if (target is not null && IsHardwareMode && ReferenceEquals(target, _selectedTarget))
        {
            ActivateTab(LightingMode.HardwareMetric);
        }

        UpdateHardwareTelemetryDemand();
    }

    public void Dispose()
    {
        if (_hardwareDisposed)
        {
            return;
        }

        _hardwareDisposed = true;
        if (_telemetryProbedHandler is not null)
        {
            _main.Host.Telemetry.Updated -= _telemetryProbedHandler;
            _telemetryProbedHandler = null;
        }

        UpdateHardwareTelemetryDemand();
    }

    private void ApplyTelemetrySnapshot(HardwareTelemetrySnapshot snapshot)
    {
        _latestTelemetry = snapshot;
        if (snapshot.HasValidValue(ActiveHardwareMetric))
        {
            _lastTelemetryReceivedUtc = _main.UtcNow();
        }

        RefreshHardwareMetricPills();
        UpdateHardwareLiveVisuals();
        HardwareTelemetryApplied?.Invoke();
    }

    /// <summary>
    /// Points the shared lighting at a sensor this PC has when its own isn't available. Lights with their own lighting
    /// keep what was chosen for them.
    /// </summary>
    private bool ApplySharedHardwareMetricFallback()
    {
        var telemetry = _main.Host.Telemetry;
        var shared = _main.Host.Config.Lighting.HardwareMetric ??= new HardwareMetricSettings();
        if (telemetry.IsMetricSupported(shared.Metric))
        {
            return false;
        }

        HardwareMetricKind? fallback = null;
        if (telemetry.IsMetricSupported(HardwareMetricKind.CpuLoad))
        {
            fallback = HardwareMetricKind.CpuLoad;
        }
        else if (telemetry.IsMetricSupported(HardwareMetricKind.RamUsage))
        {
            fallback = HardwareMetricKind.RamUsage;
        }
        else
        {
            foreach (var candidate in AllHardwareMetrics)
            {
                if (telemetry.IsMetricSupported(candidate))
                {
                    fallback = candidate;
                    break;
                }
            }
        }

        if (fallback is not { } next)
        {
            return false;
        }

        var (_, _, defaultLow, defaultHigh, _) = HardwareMetricSettings.GetMetricRange(next);
        shared.Metric = next;
        shared.LowThreshold = defaultLow;
        shared.HighThreshold = defaultHigh;
        shared.Normalize();
        return true;
    }

    public void SelectHardwareMetric(HardwareMetricKind metric)
    {
        if (!_main.Host.Telemetry.IsMetricSupported(metric))
        {
            return;
        }

        var previousUnit = HardwareMetricSettings.GetMetricRange(ActiveHardwareMetric).Unit;
        var (_, _, defaultLow, defaultHigh, nextUnit) = HardwareMetricSettings.GetMetricRange(metric);
        var unitChanged = !string.Equals(previousUnit, nextUnit, StringComparison.Ordinal);

        var (lightings, affectedDevices) = GetOrCreateEditableTargets();
        var modeChanged = lightings.Any(l => l.Mode != LightingMode.HardwareMetric);
        foreach (var editable in lightings)
        {
            editable.HardwareMetric ??= new HardwareMetricSettings();
            var prevEditableUnit = HardwareMetricSettings.GetMetricRange(editable.HardwareMetric.Metric).Unit;
            editable.HardwareMetric.Metric = metric;
            if (unitChanged || !string.Equals(prevEditableUnit, nextUnit, StringComparison.Ordinal))
            {
                editable.HardwareMetric.LowThreshold = defaultLow;
                editable.HardwareMetric.HighThreshold = defaultHigh;
            }

            editable.HardwareMetric.Normalize();
            editable.Mode = LightingMode.HardwareMetric;
        }

        SetActiveAmbientTab(LightingMode.HardwareMetric);
        NotifyModeTabProperties();
        NotifyHardwarePropertiesChanged();
        OnPropertyChanged(nameof(AmbientHeadline));
        NotifyRoomStateChanged();
        NotifyOverridePropertiesChanged();
        NotifyAffectedDevices(affectedDevices);
        _ = EnsureAmbientRunningAsync(modeChanged);
    }

    public void SetHardwareDisplayStyle(HardwareDisplayStyle style)
    {
        if (TargetHardwareMetric.DisplayStyle == style && TargetLighting.Mode == LightingMode.HardwareMetric)
        {
            return;
        }

        var (lightings, affectedDevices) = GetOrCreateEditableTargets();
        var modeChanged = lightings.Any(l => l.Mode != LightingMode.HardwareMetric);
        foreach (var editable in lightings)
        {
            editable.HardwareMetric ??= new HardwareMetricSettings();
            editable.HardwareMetric.DisplayStyle = style;
            editable.Mode = LightingMode.HardwareMetric;
        }

        SetActiveAmbientTab(LightingMode.HardwareMetric);
        NotifyModeTabProperties();
        OnPropertyChanged(nameof(IsHardwareWholeLight));
        OnPropertyChanged(nameof(IsHardwareLevelGauge));
        OnPropertyChanged(nameof(AmbientHeadline));
        NotifyRoomStateChanged();
        NotifyOverridePropertiesChanged();
        NotifyAffectedDevices(affectedDevices);
        _ = EnsureAmbientRunningAsync(modeChanged);
    }

    public void SelectHardwareRampPreset(LightingGradientPreset preset)
    {
        var normalized = LightingSettings.NormalizeGradientStops([.. preset.Stops]);
        _selectedHardwareRampStopIndex = Math.Clamp(_selectedHardwareRampStopIndex, 0, normalized.Count - 1);
        ApplyHardwareRampStops(normalized);
    }

    public void SelectHardwareRampStop(int index) => SelectedHardwareRampStopIndex = index;

    [RelayCommand(CanExecute = nameof(CanAddHardwareRampStop))]
    private void AddHardwareRampStop()
    {
        var stops = GetCachedHardwareRampStops();
        if (stops.Count is 0 or >= LightingSettings.MaxGradientStops)
        {
            return;
        }

        // The widest gap gets the new stop, counting the ends of the bar before the first and after the last one.
        var bestGap = stops[0].Position;
        var bestPos = bestGap * 0.5;
        for (var i = 0; i < stops.Count; i++)
        {
            var next = i + 1 < stops.Count ? stops[i + 1].Position : 1.0;
            var gap = next - stops[i].Position;
            if (gap > bestGap)
            {
                bestGap = gap;
                bestPos = (stops[i].Position + next) * 0.5;
            }
        }

        InsertHardwareRampStopAt(bestPos);
    }

    public void InsertHardwareRampStopAt(double position)
    {
        List<CoreGradientStop> stops = [.. GetCachedHardwareRampStops()];
        if (stops.Count >= LightingSettings.MaxGradientStops)
        {
            return;
        }

        var clampedPos = double.IsFinite(position) ? Math.Clamp(position, 0.0, 1.0) : 0.5;
        var sampledColor = LightingGradients.SampleSrgb(CollectionsMarshal.AsSpan(stops), clampedPos);
        var inserted = new CoreGradientStop(clampedPos, sampledColor);

        var insertIndex = 0;
        while (insertIndex < stops.Count && stops[insertIndex].Position <= clampedPos)
        {
            insertIndex++;
        }

        stops.Insert(insertIndex, inserted);
        _selectedHardwareRampStopIndex = insertIndex;
        ApplyHardwareRampStops(stops);
    }

    public int MoveHardwareRampStop(int index, double position)
    {
        List<CoreGradientStop> stops = [.. GetCachedHardwareRampStops()];
        if (stops.Count == 0)
        {
            return 0;
        }

        var clampedIdx = Math.Clamp(index, 0, stops.Count - 1);
        var clampedPos = double.IsFinite(position) ? Math.Clamp(position, 0.0, 1.0) : stops[clampedIdx].Position;
        var moved = stops[clampedIdx] with { Position = clampedPos };
        stops.RemoveAt(clampedIdx);

        var newIndex = 0;
        while (newIndex < stops.Count && stops[newIndex].Position < clampedPos)
        {
            newIndex++;
        }

        stops.Insert(newIndex, moved);
        _selectedHardwareRampStopIndex = newIndex;
        ApplyHardwareRampStops(stops, isDrag: true, updateHsb: false, syncHex: false);
        return newIndex;
    }

    [RelayCommand(CanExecute = nameof(CanRemoveHardwareRampStop))]
    private void RemoveSelectedHardwareRampStop()
    {
        List<CoreGradientStop> stops = [.. GetCachedHardwareRampStops()];
        if (stops.Count <= LightingSettings.MinGradientStops)
        {
            return;
        }

        var idx = Math.Clamp(_selectedHardwareRampStopIndex, 0, stops.Count - 1);
        stops.RemoveAt(idx);
        _selectedHardwareRampStopIndex = Math.Clamp(idx, 0, stops.Count - 1);
        ApplyHardwareRampStops(stops);
    }

    public void CommitOrRevertHardwareStopHex()
    {
        if (Rgb.TryParseHex(_hardwareStopHexColor, out var parsed))
        {
            IsHardwareStopHexInvalid = false;
            var canonical = parsed.ToHex();
            if (!string.Equals(_hardwareStopHexColor, canonical, StringComparison.Ordinal))
            {
                _updatingHardwareStopHex = true;
                try
                {
                    _hardwareStopHexColor = canonical;
                    OnPropertyChanged(nameof(HardwareStopHexColor));
                }
                finally
                {
                    _updatingHardwareStopHex = false;
                }
            }

            return;
        }

        SyncHardwareStopColorFromSelected();
    }

    private void ApplyHardwareStopHsb()
    {
        var color = Rgb.FromHsv(_hardwareStopHue / 360.0, _hardwareStopSaturation / 100.0, 1.0);
        SetSelectedHardwareRampStopColor(color, updateHsb: false, syncHex: true);
    }

    private void SetSelectedHardwareRampStopColor(Rgb color, bool updateHsb = true, bool syncHex = false)
    {
        List<CoreGradientStop> stops = [.. GetCachedHardwareRampStops()];
        var idx = Math.Clamp(_selectedHardwareRampStopIndex, 0, stops.Count - 1);
        if (stops[idx].Color == color && (!syncHex || !IsHardwareStopHexInvalid))
        {
            if (updateHsb)
            {
                SyncHardwareStopColorFromSelected(updateHsb: true, syncHex: false);
            }

            return;
        }

        // The colour picker sends a stream of colours while dragging.
        stops[idx] = stops[idx] with { Color = color };
        ApplyHardwareRampStops(stops, isDrag: true, updateHsb: updateHsb, syncHex: syncHex);
    }

    /// <param name="isDrag">
    /// One of many quick edits with the same number of stops: the lights follow at the config debounce (80 ms) instead
    /// of on every pointer move, and the previews aren't rebuilt.
    /// </param>
    private void ApplyHardwareRampStops(List<CoreGradientStop> stops, bool isDrag = false, bool updateHsb = true, bool syncHex = true)
    {
        var normalized = LightingSettings.NormalizeGradientStops(stops);
        var shouldActivate = ShouldActivateHardware(out var modeChanged);
        MutateTargetLighting(
            differs: null,
            apply: editable =>
            {
                editable.HardwareMetric ??= new HardwareMetricSettings();
                editable.HardwareMetric.ColorRamp = [.. normalized];
                if (shouldActivate)
                {
                    editable.Mode = LightingMode.HardwareMetric;
                }
            },
            notifySpecific: () =>
            {
                if (shouldActivate)
                {
                    SetActiveAmbientTab(LightingMode.HardwareMetric);
                    NotifyModeTabProperties();
                }

                _selectedHardwareRampStopIndex = Math.Clamp(_selectedHardwareRampStopIndex, 0, normalized.Count - 1);
                if (updateHsb || syncHex)
                {
                    SyncHardwareStopColorFromSelected(updateHsb, syncHex);
                }
                else
                {
                    var selectedColor = normalized[_selectedHardwareRampStopIndex].Color;
                    HardwareSelectedStopBrush = WithColor(HardwareSelectedStopBrush, selectedColor);
                    OnPropertyChanged(nameof(HardwareSelectedStopColor));
                }

                NotifyHardwareRampProperties(countChanged: !isDrag);
                RefreshHardwareRampPresetSelections();
                UpdateHardwareLiveSwatch();
            },
            lightweightDrag: isDrag && !shouldActivate,
            updateEngineImmediately: true,
            commitConfig: !shouldActivate);

        if (shouldActivate)
        {
            _ = EnsureAmbientRunningAsync(modeChanged);
        }
    }

    private List<CoreGradientStop> GetCachedHardwareRampStops()
    {
        var target = TargetHardwareMetric;
        if (_cachedHardwareRampStops is not null &&
            ReferenceEquals(_cachedHardwareRampTarget, target) &&
            RawStopsMatchCached(target.ColorRamp, _cachedHardwareRampStops))
        {
            return _cachedHardwareRampStops;
        }

        _cachedHardwareRampTarget = target;
        _cachedHardwareRampStops = LightingSettings.NormalizeGradientStops(target.ColorRamp);
        return _cachedHardwareRampStops;
    }

    private void InvalidateHardwareRampStopsCache()
    {
        _cachedHardwareRampTarget = null;
        _cachedHardwareRampStops = null;
    }

    private void ApplyHardwareEditLive()
    {
        var shouldActivate = IsTargetingAllLights
            ? (!IsAmbientActive || TargetLighting.Mode != LightingMode.HardwareMetric)
            : (!_main.IsSyncing || TargetLighting.Mode != LightingMode.HardwareMetric);

        if (shouldActivate)
        {
            SetActiveAmbientTab(LightingMode.HardwareMetric);
            var (lightings, affectedDevices) = GetOrCreateEditableTargets();
            var modeChanged = lightings.Any(l => l.Mode != LightingMode.HardwareMetric);
            foreach (var editable in lightings)
            {
                editable.Mode = LightingMode.HardwareMetric;
            }

            NotifyModeTabProperties();
            NotifyAffectedDevices(affectedDevices);
            OnPropertyChanged(nameof(AmbientHeadline));
            _ = EnsureAmbientRunningAsync(modeChanged);
        }
        else
        {
            _main.ConfigChanged();
            if (_main.IsSyncing)
            {
                _main.Host.Engine.UpdateConfig(_main.BuildEngineConfigSnapshot());
            }
        }
    }

    private void NotifyModeTabProperties()
    {
        OnPropertyChanged(nameof(IsSolidMode));
        OnPropertyChanged(nameof(IsGradientMode));
        OnPropertyChanged(nameof(IsSceneMode));
        OnPropertyChanged(nameof(IsHardwareMode));
        OnPropertyChanged(nameof(IsDeviceSceneMode));
    }

    private void NotifyHardwarePropertiesChanged()
    {
        InvalidateHardwareRampStopsCache();
        OnPropertyChanged(nameof(ActiveHardwareMetric));
        OnPropertyChanged(nameof(HardwareMetricDisplayName));
        OnPropertyChanged(nameof(HardwareRampTitle));
        OnPropertyChanged(nameof(IsHardwareWholeLight));
        OnPropertyChanged(nameof(IsHardwareLevelGauge));
        OnPropertyChanged(nameof(HardwareCriticalPulse));
        NotifyHardwareThresholdProperties();
        NotifyHardwareRampProperties();
        SyncHardwareStopColorFromSelected();
        RefreshHardwareMetricPills();
        RefreshHardwareRampPresetSelections();
        UpdateHardwareLiveVisuals();
    }

    private void NotifyHardwareThresholdProperties()
    {
        OnPropertyChanged(nameof(HardwareLowThresholdMin));
        OnPropertyChanged(nameof(HardwareLowThresholdMax));
        OnPropertyChanged(nameof(HardwareHighThresholdMin));
        OnPropertyChanged(nameof(HardwareHighThresholdMax));
        OnPropertyChanged(nameof(HardwareLowThreshold));
        OnPropertyChanged(nameof(HardwareHighThreshold));
        OnPropertyChanged(nameof(HardwareLowThresholdText));
        OnPropertyChanged(nameof(HardwareHighThresholdText));
        OnPropertyChanged(nameof(HardwareCriticalPulseSubtitle));
        OnPropertyChanged(nameof(HardwareRampTick0));
        OnPropertyChanged(nameof(HardwareRampTick1));
        OnPropertyChanged(nameof(HardwareRampTick2));
        OnPropertyChanged(nameof(HardwareRampTick3));
    }

    private void NotifyHardwareThresholdChanged(bool isLow)
    {
        if (isLow)
        {
            OnPropertyChanged(nameof(HardwareHighThresholdMin));
            OnPropertyChanged(nameof(HardwareLowThreshold));
            OnPropertyChanged(nameof(HardwareLowThresholdText));
            OnPropertyChanged(nameof(HardwareRampTick0));
        }
        else
        {
            OnPropertyChanged(nameof(HardwareLowThresholdMax));
            OnPropertyChanged(nameof(HardwareHighThreshold));
            OnPropertyChanged(nameof(HardwareHighThresholdText));
            OnPropertyChanged(nameof(HardwareCriticalPulseSubtitle));
            OnPropertyChanged(nameof(HardwareRampTick3));
        }

        OnPropertyChanged(nameof(HardwareRampTick1));
        OnPropertyChanged(nameof(HardwareRampTick2));
    }

    private void NotifyHardwareRampProperties(bool countChanged = true)
    {
        OnPropertyChanged(nameof(HardwareRampStops));
        OnPropertyChanged(nameof(SelectedHardwareRampStopIndex));
        if (!countChanged)
        {
            return;
        }

        OnPropertyChanged(nameof(HardwareRampStopCountText));
        OnPropertyChanged(nameof(CanAddHardwareRampStop));
        OnPropertyChanged(nameof(CanRemoveHardwareRampStop));
        AddHardwareRampStopCommand.NotifyCanExecuteChanged();
        RemoveSelectedHardwareRampStopCommand.NotifyCanExecuteChanged();
    }

    private void SyncHardwareStopColorFromSelected(bool updateHsb = true, bool syncHex = true)
    {
        var stops = HardwareRampStops;
        if (stops.Count == 0)
        {
            return;
        }

        var idx = Math.Clamp(_selectedHardwareRampStopIndex, 0, stops.Count - 1);
        var color = stops[idx].Color;
        _updatingHardwareStopHex = true;
        try
        {
            if (updateHsb)
            {
                var (h, s) = ToHueSaturation(color);
                _hardwareStopHue = Math.Round(h, 1);
                _hardwareStopSaturation = Math.Round(s, 1);
                OnPropertyChanged(nameof(HardwareStopHue));
                OnPropertyChanged(nameof(HardwareStopSaturationPercent));
                UpdateHardwareStopHueBrushes();
            }

            if (syncHex)
            {
                _hardwareStopHexColor = color.ToHex();
                OnPropertyChanged(nameof(HardwareStopHexColor));
                IsHardwareStopHexInvalid = false;
            }

            OnPropertyChanged(nameof(HardwareSelectedStopColor));
            HardwareSelectedStopBrush = WithColor(HardwareSelectedStopBrush, color);
        }
        finally
        {
            _updatingHardwareStopHex = false;
        }
    }

    private void UpdateHardwareStopHueBrushes()
    {
        var pureHue = Rgb.FromHsv(_hardwareStopHue / 360.0, 1.0, 1.0);
        var hueColor = Color.FromRgb(pureHue.R, pureHue.G, pureHue.B);
        if (_lastHardwareHueColor == hueColor)
        {
            return;
        }

        _lastHardwareHueColor = hueColor;
        HardwareStopHueBrush = new ImmutableSolidColorBrush(hueColor);
        HardwareStopSaturationTrackBrush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
            GradientStops =
            [
                new Avalonia.Media.GradientStop(Color.FromRgb(0xF1, 0xF5, 0xF9), 0.0),
                new Avalonia.Media.GradientStop(hueColor, 1.0),
            ],
        };
    }

    private void RefreshHardwareMetricPills()
    {
        var telemetry = _main.Host.Telemetry;
        var active = ActiveHardwareMetric;

        foreach (var pill in HardwareMetrics)
        {
            var supported = telemetry.IsMetricSupported(pill.Metric);
            pill.IsAvailable = supported;
            pill.IsSelected = pill.Metric == active;
            pill.ToolTip = supported
                ? $"Drive lights from {pill.DisplayName}"
                : telemetry.GetUnavailableReason(pill.Metric) ?? $"{pill.DisplayName} is unavailable on this hardware.";

            if (!supported)
            {
                pill.PillText = $"{pill.ShortName} · N/A";
            }
            else if (pill.IsSelected)
            {
                pill.PillText = pill.ShortName;
            }
            else if (_latestTelemetry.GetValue(pill.Metric) is double val && double.IsFinite(val))
            {
                pill.PillText = $"{pill.ShortName} · {HardwareMetricSettings.FormatValue(pill.Metric, val)}";
            }
            else
            {
                pill.PillText = pill.ShortName;
            }
        }
    }

    private void RefreshHardwareRampPresetSelections()
    {
        var stops = HardwareRampStops;
        foreach (var preset in HardwareRampPresets)
        {
            var presetStops = preset.Model.Stops;
            var matches = stops.Count == presetStops.Length;
            if (matches)
            {
                for (var i = 0; i < stops.Count; i++)
                {
                    if (stops[i].Color != presetStops[i].Color || Math.Abs(stops[i].Position - presetStops[i].Position) > 1e-3)
                    {
                        matches = false;
                        break;
                    }
                }
            }

            preset.IsSelected = matches;
        }
    }

    private void UpdateHardwareLiveVisuals()
    {
        UpdateHardwareLiveSwatch();
        NotifyHardwareLiveState();
    }

    private void UpdateHardwareLiveSwatch()
    {
        var hw = TargetHardwareMetric;
        var reading = _latestTelemetry.GetValue(hw.Metric) is double v && double.IsFinite(v)
            ? v
            : hw.LowThreshold;
        var normalized = HardwareMetricRenderer.NormalizeReading(reading, hw.LowThreshold, hw.HighThreshold);
        var rgb = LightingGradients.SampleSrgb(CollectionsMarshal.AsSpan(GetCachedHardwareRampStops()), normalized);
        HardwareLiveSwatchBrush = WithColor(HardwareLiveSwatchBrush, rgb);
    }

    /// <summary>Keeps the brush when it already has the colour, so nothing is redrawn for an unchanged reading.</summary>
    private static IBrush WithColor(IBrush current, Rgb rgb)
    {
        var color = Color.FromRgb(rgb.R, rgb.G, rgb.B);
        return current is ImmutableSolidColorBrush existing && existing.Color == color
            ? current
            : new ImmutableSolidColorBrush(color);
    }

    /// <summary>What the live readout shows. Compared with what was last announced, so steady readings cost no UI work.</summary>
    private readonly record struct HardwareLiveState(
        string Value,
        bool IsLive,
        bool IsStalled,
        bool IsUnavailable,
        string Status,
        string Note,
        bool HasAnyMetric);

    private HardwareLiveState CaptureHardwareLiveState() => new(
        HardwareLiveValueText,
        IsHardwareSensorLive,
        IsHardwareSensorStalled,
        IsHardwareSensorUnavailable,
        HardwareLiveStatusText,
        HardwareUnavailableNote,
        HasAnyAvailableHardwareMetric);

    private void NotifyHardwareLiveState()
    {
        var previous = _notifiedLiveState;
        var next = CaptureHardwareLiveState();
        if (next == previous)
        {
            return;
        }

        _notifiedLiveState = next;
        if (next.Value != previous.Value)
        {
            OnPropertyChanged(nameof(HardwareLiveValueText));
        }

        if (next.IsLive != previous.IsLive)
        {
            OnPropertyChanged(nameof(IsHardwareSensorLive));
        }

        if (next.IsStalled != previous.IsStalled)
        {
            OnPropertyChanged(nameof(IsHardwareSensorStalled));
        }

        if (next.IsUnavailable != previous.IsUnavailable)
        {
            OnPropertyChanged(nameof(IsHardwareSensorUnavailable));
        }

        if ((next.IsStalled || next.IsUnavailable) != (previous.IsStalled || previous.IsUnavailable))
        {
            OnPropertyChanged(nameof(ShowHardwareRetryButton));
        }

        if (next.Status != previous.Status)
        {
            OnPropertyChanged(nameof(HardwareLiveStatusText));
        }

        if (next.Note != previous.Note)
        {
            OnPropertyChanged(nameof(HasHardwareUnavailableNote));
            OnPropertyChanged(nameof(HardwareUnavailableNote));
        }

        if (next.HasAnyMetric != previous.HasAnyMetric)
        {
            OnPropertyChanged(nameof(HasAnyAvailableHardwareMetric));
        }
    }

    private string FormatRampTick(double fraction, bool plusSuffix)
    {
        var low = HardwareLowThreshold;
        var high = HardwareHighThreshold;
        var value = low + ((high - low) * fraction);
        var formatted = HardwareMetricSettings.FormatValue(ActiveHardwareMetric, value);
        return plusSuffix ? formatted + "+" : formatted;
    }
}
