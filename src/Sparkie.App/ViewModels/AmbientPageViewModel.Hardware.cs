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
    private HardwareTelemetrySnapshot _latestTelemetry = HardwareTelemetrySnapshot.Unavailable;
    private HardwareMetricSettings? _cachedHardwareRampTarget;
    private List<CoreGradientStop>? _cachedHardwareRampStops;
    private int _selectedHardwareRampStopIndex;
    private string _hardwareStopHexColor = string.Empty;
    private bool _updatingHardwareStopHex;
    private bool _hardwareDisposed;

    public ObservableCollection<HardwareMetricOptionViewModel> HardwareMetrics { get; } = [];

    public ObservableCollection<GradientPresetItemViewModel> HardwareRampPresets { get; } = [];

    public bool IsHardwareMode
    {
        get => _activeAmbientTab == LightingMode.HardwareMetric;
        set
        {
            if (value)
            {
                EnsureAvailableHardwareMetricFallback();
                SetTab(LightingMode.HardwareMetric);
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
            var count = GetCachedHardwareRampStops().Count;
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
                SyncHardwareStopHexFromSelected();
            }
        }
    }

    public bool CanAddHardwareRampStop => GetCachedHardwareRampStops().Count < LightingSettings.MaxGradientStops;

    public bool CanRemoveHardwareRampStop => GetCachedHardwareRampStops().Count > LightingSettings.MinGradientStops;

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
                    SetSelectedHardwareRampStopColor(parsed);
                }
                else
                {
                    IsHardwareStopHexInvalid = true;
                }
            }
        }
    }

    [ObservableProperty]
    public partial bool IsHardwareStopHexInvalid { get; private set; }

    [ObservableProperty]
    public partial IBrush HardwareLiveSwatchBrush { get; private set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial IBrush HardwareSelectedStopBrush { get; private set; } = Brushes.Transparent;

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
        _latestTelemetry.HasValidValue(ActiveHardwareMetric);

    public string HardwareLiveStatusText
    {
        get
        {
            var metric = ActiveHardwareMetric;
            if (_latestTelemetry.HasValidValue(metric))
            {
                return "Live";
            }

            return _main.Host.Telemetry.IsMetricSupported(metric) ? "Waiting…" : "Unavailable";
        }
    }

    public bool HasHardwareUnavailableNote => !string.IsNullOrEmpty(HardwareUnavailableNote);

    public string HardwareUnavailableNote
    {
        get
        {
            var telemetry = _main.Host.Telemetry;
            if (!telemetry.IsMetricSupported(HardwareMetricKind.GpuTemperature))
            {
                var reason = telemetry.GetUnavailableReason(HardwareMetricKind.GpuTemperature);
                if (!string.IsNullOrWhiteSpace(reason))
                {
                    return reason;
                }
            }

            if (!telemetry.IsMetricSupported(ActiveHardwareMetric))
            {
                return telemetry.GetUnavailableReason(ActiveHardwareMetric) ?? "Selected sensor is unavailable on this hardware.";
            }

            return string.Empty;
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

        var targetHw = TargetHardwareMetric;
        var (minBound, maxBound, _, _, _) = HardwareMetricSettings.GetMetricRange(ActiveHardwareMetric);
        var clamped = isLow
            ? Math.Clamp(Math.Round(value), minBound, Math.Min(maxBound - HardwareMetricSettings.MinThresholdGap, targetHw.HighThreshold - HardwareMetricSettings.MinThresholdGap))
            : Math.Clamp(Math.Round(value), Math.Max(minBound + HardwareMetricSettings.MinThresholdGap, targetHw.LowThreshold + HardwareMetricSettings.MinThresholdGap), maxBound);

        var modeChanged = AnyTargetDiffers(l => l.Mode != LightingMode.HardwareMetric);
        var shouldActivate = IsTargetingAllLights
            ? (!IsAmbientActive || TargetLighting.Mode != LightingMode.HardwareMetric)
            : (!_main.IsSyncing || modeChanged);

        var changed = MutateTargetLighting(
            differs: l => l.HardwareMetric is null || Math.Abs((isLow ? l.HardwareMetric.LowThreshold : l.HardwareMetric.HighThreshold) - clamped) > 1e-6,
            apply: editable =>
            {
                var hw = editable.HardwareMetric ??= new HardwareMetricSettings();
                ApplyHardwareThresholdBounds(hw, clamped, isLow);
                if (shouldActivate)
                {
                    editable.Mode = LightingMode.HardwareMetric;
                }
            },
            notifySpecific: () =>
            {
                if (shouldActivate)
                {
                    _activeAmbientTab = LightingMode.HardwareMetric;
                    NotifyModeTabProperties();
                }

                if (isLow)
                {
                    NotifyHardwareLowThresholdChanged();
                }
                else
                {
                    NotifyHardwareHighThresholdChanged();
                }

                UpdateHardwareLiveSwatch();
            },
            lightweightDrag: !shouldActivate,
            updateEngineImmediately: false,
            commitConfig: !shouldActivate);

        if (changed && shouldActivate)
        {
            _ = EnsureAmbientRunningAsync(modeChanged);
        }
    }

    private static void ApplyHardwareThresholdBounds(HardwareMetricSettings hw, double value, bool isLow)
    {
        var (minBound, maxBound, defaultLow, defaultHigh, _) = HardwareMetricSettings.GetMetricRange(hw.Metric);
        var low = double.IsFinite(hw.LowThreshold)
            ? Math.Clamp(hw.LowThreshold, minBound, maxBound - HardwareMetricSettings.MinThresholdGap)
            : defaultLow;
        var high = double.IsFinite(hw.HighThreshold)
            ? Math.Clamp(hw.HighThreshold, minBound + HardwareMetricSettings.MinThresholdGap, maxBound)
            : defaultHigh;

        if (isLow)
        {
            low = Math.Clamp(value, minBound, Math.Min(maxBound - HardwareMetricSettings.MinThresholdGap, high - HardwareMetricSettings.MinThresholdGap));
        }
        else
        {
            high = Math.Clamp(value, Math.Max(minBound + HardwareMetricSettings.MinThresholdGap, low + HardwareMetricSettings.MinThresholdGap), maxBound);
        }

        hw.LowThreshold = low;
        hw.HighThreshold = high;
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
        _telemetryUpdatedHandler = snapshot =>
        {
            if (_hardwareDisposed)
            {
                return;
            }

            if (Dispatcher.UIThread.CheckAccess())
            {
                ApplyTelemetrySnapshot(snapshot);
            }
            else
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_hardwareDisposed)
                    {
                        ApplyTelemetrySnapshot(snapshot);
                    }
                });
            }
        };
        _main.Host.Telemetry.Updated += _telemetryUpdatedHandler;

        EnsureAvailableHardwareMetricFallback(persist: false);
        SyncHardwareStopHexFromSelected();
        RefreshHardwareMetricPills();
        RefreshHardwareRampPresetSelections();
        UpdateHardwareLiveVisuals();
    }

    public void Dispose()
    {
        if (_hardwareDisposed)
        {
            return;
        }

        _hardwareDisposed = true;
        if (_telemetryUpdatedHandler is not null)
        {
            _main.Host.Telemetry.Updated -= _telemetryUpdatedHandler;
            _telemetryUpdatedHandler = null;
        }
    }

    private void ApplyTelemetrySnapshot(HardwareTelemetrySnapshot snapshot)
    {
        _latestTelemetry = snapshot;
        RefreshHardwareMetricPills();
        UpdateHardwareLiveVisuals();
    }

    private void EnsureAvailableHardwareMetricFallback(bool persist = true)
    {
        var telemetry = _main.Host.Telemetry;
        var current = TargetHardwareMetric.Metric;
        if (telemetry.IsMetricSupported(current))
        {
            return;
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

        if (fallback is not { } next || next == current)
        {
            return;
        }

        var (_, _, defaultLow, defaultHigh, _) = HardwareMetricSettings.GetMetricRange(next);
        if (persist)
        {
            var (lightings, affectedDevices) = GetOrCreateEditableTargets();
            foreach (var editable in lightings)
            {
                editable.HardwareMetric ??= new HardwareMetricSettings();
                editable.HardwareMetric.Metric = next;
                editable.HardwareMetric.LowThreshold = defaultLow;
                editable.HardwareMetric.HighThreshold = defaultHigh;
                editable.HardwareMetric.Normalize();
            }

            NotifyAffectedDevices(affectedDevices);
            InvalidateHardwareRampStopsCache();
        }
        else
        {
            TargetHardwareMetric.Metric = next;
            TargetHardwareMetric.LowThreshold = defaultLow;
            TargetHardwareMetric.HighThreshold = defaultHigh;
            TargetHardwareMetric.Normalize();
            InvalidateHardwareRampStopsCache();
        }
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

        _activeAmbientTab = LightingMode.HardwareMetric;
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

        _activeAmbientTab = LightingMode.HardwareMetric;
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
        if (stops.Count >= LightingSettings.MaxGradientStops)
        {
            return;
        }

        var bestPos = 0.5;
        var bestGap = -1.0;
        for (var i = 0; i < stops.Count - 1; i++)
        {
            var gap = stops[i + 1].Position - stops[i].Position;
            if (gap > bestGap)
            {
                bestGap = gap;
                bestPos = (stops[i].Position + stops[i + 1].Position) * 0.5;
            }
        }

        InsertHardwareRampStopAt(bestPos);
    }

    public void InsertHardwareRampStopAt(double position)
    {
        var cached = GetCachedHardwareRampStops();
        if (cached.Count >= LightingSettings.MaxGradientStops)
        {
            return;
        }

        List<CoreGradientStop> stops = [.. cached];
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
        var cached = GetCachedHardwareRampStops();
        if (cached.Count == 0)
        {
            return 0;
        }

        List<CoreGradientStop> stops = [.. cached];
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
        ApplyHardwareRampStops(stops, syncHex: true, lightweightDrag: true, alreadyNormalized: true);
        return newIndex;
    }

    [RelayCommand(CanExecute = nameof(CanRemoveHardwareRampStop))]
    private void RemoveSelectedHardwareRampStop()
    {
        var cached = GetCachedHardwareRampStops();
        if (cached.Count <= LightingSettings.MinGradientStops)
        {
            return;
        }

        List<CoreGradientStop> stops = [.. cached];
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

        SyncHardwareStopHexFromSelected();
    }

    private void SetSelectedHardwareRampStopColor(Rgb color)
    {
        var cached = GetCachedHardwareRampStops();
        var idx = Math.Clamp(_selectedHardwareRampStopIndex, 0, cached.Count - 1);
        if (cached[idx].Color == color)
        {
            return;
        }

        List<CoreGradientStop> stops = [.. cached];
        stops[idx] = stops[idx] with { Color = color };
        ApplyHardwareRampStops(stops, syncHex: false);
        HardwareSelectedStopBrush = new ImmutableSolidColorBrush(Color.FromRgb(color.R, color.G, color.B));
    }

    private void ApplyHardwareRampStops(
        List<CoreGradientStop> stops,
        bool syncHex = true,
        bool lightweightDrag = false,
        bool alreadyNormalized = false)
    {
        var normalized = alreadyNormalized ? stops : LightingSettings.NormalizeGradientStops(stops);
        var modeChanged = AnyTargetDiffers(l => l.Mode != LightingMode.HardwareMetric);
        var shouldActivate = IsTargetingAllLights
            ? (!IsAmbientActive || TargetLighting.Mode != LightingMode.HardwareMetric)
            : (!_main.IsSyncing || modeChanged);
        if (shouldActivate)
        {
            _activeAmbientTab = LightingMode.HardwareMetric;
        }

        var useLightweightDrag = lightweightDrag && !shouldActivate;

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
                var targetHw = TargetHardwareMetric;
                if (RawStopsMatchCached(targetHw.ColorRamp, normalized))
                {
                    _cachedHardwareRampTarget = targetHw;
                    _cachedHardwareRampStops = normalized;
                }
                else
                {
                    InvalidateHardwareRampStopsCache();
                }

                _selectedHardwareRampStopIndex = Math.Clamp(_selectedHardwareRampStopIndex, 0, normalized.Count - 1);
                if (syncHex)
                {
                    SyncHardwareStopHexFromSelected();
                }

                NotifyHardwareRampProperties(countChanged: !useLightweightDrag);
                RefreshHardwareRampPresetSelections();
                UpdateHardwareLiveSwatch();
                if (shouldActivate)
                {
                    NotifyModeTabProperties();
                }
            },
            lightweightDrag: useLightweightDrag,
            updateEngineImmediately: !useLightweightDrag,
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
            _activeAmbientTab = LightingMode.HardwareMetric;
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
                _main.Host.Engine.UpdateConfig(_main.Host.Config.Clone());
            }
        }
    }

    private void NotifyModeTabProperties()
    {
        OnPropertyChanged(nameof(IsSolidMode));
        OnPropertyChanged(nameof(IsGradientMode));
        OnPropertyChanged(nameof(IsSceneMode));
        OnPropertyChanged(nameof(IsHardwareMode));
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
        OnPropertyChanged(nameof(HasHardwareUnavailableNote));
        OnPropertyChanged(nameof(HardwareUnavailableNote));
        NotifyHardwareThresholdProperties();
        NotifyHardwareRampProperties();
        SyncHardwareStopHexFromSelected();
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

    private void NotifyHardwareLowThresholdChanged()
    {
        OnPropertyChanged(nameof(HardwareHighThresholdMin));
        OnPropertyChanged(nameof(HardwareLowThreshold));
        OnPropertyChanged(nameof(HardwareLowThresholdText));
        OnPropertyChanged(nameof(HardwareRampTick0));
        OnPropertyChanged(nameof(HardwareRampTick1));
        OnPropertyChanged(nameof(HardwareRampTick2));
    }

    private void NotifyHardwareHighThresholdChanged()
    {
        OnPropertyChanged(nameof(HardwareLowThresholdMax));
        OnPropertyChanged(nameof(HardwareHighThreshold));
        OnPropertyChanged(nameof(HardwareHighThresholdText));
        OnPropertyChanged(nameof(HardwareCriticalPulseSubtitle));
        OnPropertyChanged(nameof(HardwareRampTick1));
        OnPropertyChanged(nameof(HardwareRampTick2));
        OnPropertyChanged(nameof(HardwareRampTick3));
    }

    private void NotifyHardwareRampProperties(bool countChanged = true)
    {
        OnPropertyChanged(nameof(HardwareRampStops));
        OnPropertyChanged(nameof(SelectedHardwareRampStopIndex));
        if (countChanged)
        {
            OnPropertyChanged(nameof(HardwareRampStopCountText));
            OnPropertyChanged(nameof(CanAddHardwareRampStop));
            OnPropertyChanged(nameof(CanRemoveHardwareRampStop));
            AddHardwareRampStopCommand.NotifyCanExecuteChanged();
            RemoveSelectedHardwareRampStopCommand.NotifyCanExecuteChanged();
        }
    }

    private void SyncHardwareStopHexFromSelected()
    {
        var stops = GetCachedHardwareRampStops();
        if (stops.Count == 0)
        {
            return;
        }

        var idx = Math.Clamp(_selectedHardwareRampStopIndex, 0, stops.Count - 1);
        var color = stops[idx].Color;
        var hex = color.ToHex();
        var brushColor = Color.FromRgb(color.R, color.G, color.B);
        _updatingHardwareStopHex = true;
        try
        {
            if (!string.Equals(_hardwareStopHexColor, hex, StringComparison.Ordinal))
            {
                _hardwareStopHexColor = hex;
                OnPropertyChanged(nameof(HardwareStopHexColor));
            }

            IsHardwareStopHexInvalid = false;
            if (HardwareSelectedStopBrush is not ImmutableSolidColorBrush existing || existing.Color != brushColor)
            {
                HardwareSelectedStopBrush = new ImmutableSolidColorBrush(brushColor);
            }
        }
        finally
        {
            _updatingHardwareStopHex = false;
        }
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
        var stops = GetCachedHardwareRampStops();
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

    private void UpdateHardwareLiveSwatch()
    {
        var hw = TargetHardwareMetric;
        var reading = _latestTelemetry.GetValue(hw.Metric) is double v && double.IsFinite(v)
            ? v
            : hw.LowThreshold;
        var normalized = HardwareMetricRenderer.NormalizeReading(reading, hw.LowThreshold, hw.HighThreshold);
        var stops = GetCachedHardwareRampStops();
        var rgb = LightingGradients.SampleSrgb(CollectionsMarshal.AsSpan(stops), normalized);
        var brushColor = Color.FromRgb(rgb.R, rgb.G, rgb.B);
        if (HardwareLiveSwatchBrush is not ImmutableSolidColorBrush existing || existing.Color != brushColor)
        {
            HardwareLiveSwatchBrush = new ImmutableSolidColorBrush(brushColor);
        }
    }

    private void UpdateHardwareLiveVisuals()
    {
        UpdateHardwareLiveSwatch();
        OnPropertyChanged(nameof(HardwareLiveValueText));
        OnPropertyChanged(nameof(IsHardwareSensorLive));
        OnPropertyChanged(nameof(HardwareLiveStatusText));
        OnPropertyChanged(nameof(HasHardwareUnavailableNote));
        OnPropertyChanged(nameof(HardwareUnavailableNote));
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
