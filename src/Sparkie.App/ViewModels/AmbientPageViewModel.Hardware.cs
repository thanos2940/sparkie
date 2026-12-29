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
    private readonly string _availableToolTip;
    private readonly string _unavailablePillText;
    private bool _hasFormattedPillText;
    private bool _lastPillSupported;
    private bool _lastPillSelected;
    private bool _lastPillHasValue;
    private double _lastPillRoundedValue;

    public HardwareMetricOptionViewModel(HardwareMetricKind metric, Action<HardwareMetricKind> select)
    {
        Metric = metric;
        _select = select;
        ShortName = HardwareMetricSettings.GetShortName(metric);
        DisplayName = HardwareMetricSettings.GetDisplayName(metric);
        _availableToolTip = $"Drive lights from {DisplayName}";
        _unavailablePillText = $"{ShortName} · N/A";
        PillText = ShortName;
    }

    public HardwareMetricKind Metric { get; }

    public string ShortName { get; }

    public string DisplayName { get; }

    internal string AvailableToolTip => _availableToolTip;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    [ObservableProperty]
    public partial bool IsAvailable { get; set; }

    [ObservableProperty]
    public partial string PillText { get; set; }

    [ObservableProperty]
    public partial string? ToolTip { get; set; }

    internal void UpdatePillText(bool supported, bool isSelected, double? value)
    {
        var hasValue = supported && !isSelected && value is double v && double.IsFinite(v);
        var rounded = hasValue ? Math.Round(value!.Value) : 0.0;

        if (_hasFormattedPillText
            && _lastPillSupported == supported
            && _lastPillSelected == isSelected
            && _lastPillHasValue == hasValue
            && (!hasValue || _lastPillRoundedValue == rounded))
        {
            return;
        }

        _hasFormattedPillText = true;
        _lastPillSupported = supported;
        _lastPillSelected = isSelected;
        _lastPillHasValue = hasValue;
        _lastPillRoundedValue = rounded;

        if (!supported)
        {
            PillText = _unavailablePillText;
        }
        else if (isSelected || !hasValue)
        {
            PillText = ShortName;
        }
        else
        {
            PillText = $"{ShortName} · {HardwareMetricSettings.FormatValue(Metric, rounded)}";
        }
    }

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
    private int _selectedHardwareRampStopIndex;
    private string _hardwareStopHexColor = string.Empty;
    private bool _updatingHardwareStopHex;
    private volatile bool _hardwareDisposed;
    private bool _isPageActive;
    private bool _telemetrySubscribed;
    private volatile bool _isTelemetryUiActive;
    private volatile int _telemetryActivationGeneration;
    private Rgb? _lastHardwareLiveSwatchRgb;
    private bool _lastHardwareLiveHasValue;
    private HardwareMetricKind _lastHardwareLiveMetric;
    private double _lastHardwareLiveRoundedValue;
    private string _hardwareLiveValueText = "—";
    private bool _isHardwareSensorLive;
    private string _hardwareLiveStatusText = string.Empty;
    private bool _hasHardwareUnavailableNote;
    private string _hardwareUnavailableNote = string.Empty;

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

    public string HardwareRampStopCountText => $"{HardwareRampStops.Count} stops";

    public IReadOnlyList<CoreGradientStop> HardwareRampStops =>
        LightingSettings.NormalizeGradientStops(TargetHardwareMetric.ColorRamp);

    public int SelectedHardwareRampStopIndex
    {
        get
        {
            var count = HardwareRampStops.Count;
            return count == 0 ? 0 : Math.Clamp(_selectedHardwareRampStopIndex, 0, count - 1);
        }
        set
        {
            var stops = LightingSettings.NormalizeGradientStops(TargetHardwareMetric.ColorRamp);
            var clamped = stops.Count == 0 ? 0 : Math.Clamp(value, 0, stops.Count - 1);
            if (_selectedHardwareRampStopIndex != clamped)
            {
                _selectedHardwareRampStopIndex = clamped;
                OnPropertyChanged();
                SyncHardwareStopHexFromSelected();
            }
        }
    }

    public bool CanAddHardwareRampStop => HardwareRampStops.Count < LightingSettings.MaxGradientStops;

    public bool CanRemoveHardwareRampStop => HardwareRampStops.Count > LightingSettings.MinGradientStops;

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

    public string HardwareLiveValueText => _hardwareLiveValueText;

    public bool IsHardwareSensorLive => _isHardwareSensorLive;

    public string HardwareLiveStatusText => _hardwareLiveStatusText;

    public bool HasHardwareUnavailableNote => _hasHardwareUnavailableNote;

    public string HardwareUnavailableNote => _hardwareUnavailableNote;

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
        set
        {
            if (!double.IsFinite(value))
            {
                return;
            }

            var (minBound, maxBound, _, _, _) = HardwareMetricSettings.GetMetricRange(ActiveHardwareMetric);
            var clamped = Math.Clamp(Math.Round(value), minBound, Math.Min(maxBound - HardwareMetricSettings.MinThresholdGap, TargetHardwareMetric.HighThreshold - HardwareMetricSettings.MinThresholdGap));
            if (Math.Abs(TargetHardwareMetric.LowThreshold - clamped) > 1e-6)
            {
                var (lightings, affectedDevices) = GetOrCreateEditableTargets();
                foreach (var editable in lightings)
                {
                    editable.HardwareMetric ??= new HardwareMetricSettings();
                    editable.HardwareMetric.LowThreshold = clamped;
                    editable.HardwareMetric.Normalize();
                }

                NotifyHardwareThresholdProperties();
                UpdateHardwareLiveVisuals();
                NotifyOverridePropertiesChanged();
                NotifyAffectedDevices(affectedDevices);
                ApplyHardwareEditLive();
            }
        }
    }

    public double HardwareHighThreshold
    {
        get => Math.Round(TargetHardwareMetric.HighThreshold);
        set
        {
            if (!double.IsFinite(value))
            {
                return;
            }

            var (minBound, maxBound, _, _, _) = HardwareMetricSettings.GetMetricRange(ActiveHardwareMetric);
            var clamped = Math.Clamp(Math.Round(value), Math.Max(minBound + HardwareMetricSettings.MinThresholdGap, TargetHardwareMetric.LowThreshold + HardwareMetricSettings.MinThresholdGap), maxBound);
            if (Math.Abs(TargetHardwareMetric.HighThreshold - clamped) > 1e-6)
            {
                var (lightings, affectedDevices) = GetOrCreateEditableTargets();
                foreach (var editable in lightings)
                {
                    editable.HardwareMetric ??= new HardwareMetricSettings();
                    editable.HardwareMetric.HighThreshold = clamped;
                    editable.HardwareMetric.Normalize();
                }

                NotifyHardwareThresholdProperties();
                UpdateHardwareLiveVisuals();
                NotifyOverridePropertiesChanged();
                NotifyAffectedDevices(affectedDevices);
                ApplyHardwareEditLive();
            }
        }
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
            if (!_isTelemetryUiActive)
            {
                return;
            }

            var generation = _telemetryActivationGeneration;
            if (Dispatcher.UIThread.CheckAccess())
            {
                if (_isTelemetryUiActive && _telemetryActivationGeneration == generation)
                {
                    ApplyTelemetrySnapshot(snapshot);
                }
            }
            else
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (_isTelemetryUiActive && _telemetryActivationGeneration == generation)
                    {
                        ApplyTelemetrySnapshot(snapshot);
                    }
                });
            }
        };

        EnsureAvailableHardwareMetricFallback(persist: false);
        SyncHardwareStopHexFromSelected();
        RefreshHardwareMetricPills();
        RefreshHardwareRampPresetSelections();
        UpdateHardwareLiveVisuals();
        UpdateHardwareTelemetrySubscription();
    }

    public void SetActive(bool active)
    {
        if (_hardwareDisposed || _isPageActive == active)
        {
            return;
        }

        _isPageActive = active;
        UpdateHardwareTelemetrySubscription();
    }

    private bool IsHardwareTelemetryActive => !_hardwareDisposed && _isPageActive && IsHardwareMode;

    private void UpdateHardwareTelemetrySubscription()
    {
        var shouldBeActive = IsHardwareTelemetryActive;
        if (_isTelemetryUiActive != shouldBeActive)
        {
            _telemetryActivationGeneration++;
            _isTelemetryUiActive = shouldBeActive;
        }

        if (_telemetryUpdatedHandler is null)
        {
            return;
        }

        if (shouldBeActive)
        {
            if (!_telemetrySubscribed)
            {
                _main.Host.Telemetry.Updated += _telemetryUpdatedHandler;
                _telemetrySubscribed = true;
                ApplyTelemetrySnapshot(_main.Host.Telemetry.Current);
            }
        }
        else if (_telemetrySubscribed)
        {
            _main.Host.Telemetry.Updated -= _telemetryUpdatedHandler;
            _telemetrySubscribed = false;
        }
    }

    public void Dispose()
    {
        if (_hardwareDisposed)
        {
            return;
        }

        _hardwareDisposed = true;
        _isTelemetryUiActive = false;
        _telemetryActivationGeneration++;
        if (_telemetrySubscribed && _telemetryUpdatedHandler is not null)
        {
            _main.Host.Telemetry.Updated -= _telemetryUpdatedHandler;
            _telemetrySubscribed = false;
        }

        _telemetryUpdatedHandler = null;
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
        }
        else
        {
            TargetHardwareMetric.Metric = next;
            TargetHardwareMetric.LowThreshold = defaultLow;
            TargetHardwareMetric.HighThreshold = defaultHigh;
            TargetHardwareMetric.Normalize();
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
        UpdateHardwareTelemetrySubscription();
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
        UpdateHardwareTelemetrySubscription();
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
        var stops = LightingSettings.NormalizeGradientStops(TargetHardwareMetric.ColorRamp);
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
        var stops = LightingSettings.NormalizeGradientStops(TargetHardwareMetric.ColorRamp);
        if (stops.Count >= LightingSettings.MaxGradientStops)
        {
            return;
        }

        var clampedPos = double.IsFinite(position) ? Math.Clamp(position, 0.0, 1.0) : 0.5;
        var sampledColor = LightingGradients.SampleSrgb(stops.ToArray(), clampedPos);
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
        var stops = LightingSettings.NormalizeGradientStops(TargetHardwareMetric.ColorRamp);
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
        ApplyHardwareRampStops(stops);
        return newIndex;
    }

    [RelayCommand(CanExecute = nameof(CanRemoveHardwareRampStop))]
    private void RemoveSelectedHardwareRampStop()
    {
        var stops = LightingSettings.NormalizeGradientStops(TargetHardwareMetric.ColorRamp);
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

        SyncHardwareStopHexFromSelected();
    }

    private void SetSelectedHardwareRampStopColor(Rgb color)
    {
        var stops = LightingSettings.NormalizeGradientStops(TargetHardwareMetric.ColorRamp);
        var idx = Math.Clamp(_selectedHardwareRampStopIndex, 0, stops.Count - 1);
        if (stops[idx].Color == color)
        {
            return;
        }

        stops[idx] = stops[idx] with { Color = color };
        ApplyHardwareRampStops(stops, syncHex: false);
        HardwareSelectedStopBrush = new ImmutableSolidColorBrush(Color.FromRgb(color.R, color.G, color.B));
    }

    private void ApplyHardwareRampStops(List<CoreGradientStop> stops, bool syncHex = true)
    {
        var normalized = LightingSettings.NormalizeGradientStops(stops);
        var (lightings, affectedDevices) = GetOrCreateEditableTargets();
        foreach (var editable in lightings)
        {
            editable.HardwareMetric ??= new HardwareMetricSettings();
            editable.HardwareMetric.ColorRamp = [.. normalized];
        }

        _selectedHardwareRampStopIndex = Math.Clamp(_selectedHardwareRampStopIndex, 0, normalized.Count - 1);
        if (syncHex)
        {
            SyncHardwareStopHexFromSelected();
        }

        NotifyHardwareRampProperties();
        RefreshHardwareRampPresetSelections();
        UpdateHardwareLiveVisuals();
        NotifyOverridePropertiesChanged();
        NotifyAffectedDevices(affectedDevices);
        ApplyHardwareEditLive();
    }

    private void ApplyHardwareEditLive()
    {
        var shouldActivate = IsTargetingAllLights
            ? (!IsAmbientActive || TargetLighting.Mode != LightingMode.HardwareMetric)
            : (!_main.IsSyncing || TargetLighting.Mode != LightingMode.HardwareMetric);

        if (shouldActivate)
        {
            _activeAmbientTab = LightingMode.HardwareMetric;
            UpdateHardwareTelemetrySubscription();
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
        OnPropertyChanged(nameof(ActiveHardwareMetric));
        OnPropertyChanged(nameof(HardwareMetricDisplayName));
        OnPropertyChanged(nameof(HardwareRampTitle));
        OnPropertyChanged(nameof(IsHardwareWholeLight));
        OnPropertyChanged(nameof(IsHardwareLevelGauge));
        OnPropertyChanged(nameof(HardwareCriticalPulse));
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

    private void NotifyHardwareRampProperties()
    {
        OnPropertyChanged(nameof(HardwareRampStops));
        OnPropertyChanged(nameof(HardwareRampStopCountText));
        OnPropertyChanged(nameof(SelectedHardwareRampStopIndex));
        OnPropertyChanged(nameof(CanAddHardwareRampStop));
        OnPropertyChanged(nameof(CanRemoveHardwareRampStop));
        AddHardwareRampStopCommand.NotifyCanExecuteChanged();
        RemoveSelectedHardwareRampStopCommand.NotifyCanExecuteChanged();
    }

    private void SyncHardwareStopHexFromSelected()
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
            _hardwareStopHexColor = color.ToHex();
            OnPropertyChanged(nameof(HardwareStopHexColor));
            IsHardwareStopHexInvalid = false;
            HardwareSelectedStopBrush = new ImmutableSolidColorBrush(Color.FromRgb(color.R, color.G, color.B));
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
            var availabilityChanged = pill.ToolTip is null || pill.IsAvailable != supported;
            pill.IsAvailable = supported;
            pill.IsSelected = pill.Metric == active;
            if (availabilityChanged)
            {
                pill.ToolTip = supported
                    ? pill.AvailableToolTip
                    : telemetry.GetUnavailableReason(pill.Metric) ?? $"{pill.DisplayName} is unavailable on this hardware.";
            }

            pill.UpdatePillText(supported, pill.IsSelected, supported && !pill.IsSelected ? _latestTelemetry.GetValue(pill.Metric) : null);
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
        var hw = TargetHardwareMetric;
        var metric = hw.Metric;
        var rawValue = _latestTelemetry.GetValue(metric);
        var hasValidValue = rawValue is double v && double.IsFinite(v);
        var reading = hasValidValue ? rawValue!.Value : hw.LowThreshold;
        var normalized = HardwareMetricRenderer.NormalizeReading(reading, hw.LowThreshold, hw.HighThreshold);
        var rampSpan = hw.ColorRamp is { Count: > 0 } ramp
            ? CollectionsMarshal.AsSpan(ramp)
            : ReadOnlySpan<CoreGradientStop>.Empty;
        var rgb = LightingGradients.SampleSrgb(rampSpan, normalized);
        if (_lastHardwareLiveSwatchRgb != rgb)
        {
            _lastHardwareLiveSwatchRgb = rgb;
            HardwareLiveSwatchBrush = new ImmutableSolidColorBrush(Color.FromRgb(rgb.R, rgb.G, rgb.B));
        }

        string liveValueText;
        if (hasValidValue)
        {
            var rounded = Math.Round(reading);
            if (_lastHardwareLiveHasValue && _lastHardwareLiveMetric == metric && _lastHardwareLiveRoundedValue == rounded)
            {
                liveValueText = _hardwareLiveValueText;
            }
            else
            {
                _lastHardwareLiveHasValue = true;
                _lastHardwareLiveMetric = metric;
                _lastHardwareLiveRoundedValue = rounded;
                liveValueText = HardwareMetricSettings.FormatValue(metric, rounded);
            }
        }
        else
        {
            _lastHardwareLiveHasValue = false;
            liveValueText = "—";
        }

        if (!string.Equals(_hardwareLiveValueText, liveValueText, StringComparison.Ordinal))
        {
            _hardwareLiveValueText = liveValueText;
            OnPropertyChanged(nameof(HardwareLiveValueText));
        }

        if (_isHardwareSensorLive != hasValidValue)
        {
            _isHardwareSensorLive = hasValidValue;
            OnPropertyChanged(nameof(IsHardwareSensorLive));
        }

        var telemetry = _main.Host.Telemetry;
        var liveStatusText = hasValidValue
            ? "Live"
            : telemetry.IsMetricSupported(metric) ? "Waiting…" : "Unavailable";
        if (!string.Equals(_hardwareLiveStatusText, liveStatusText, StringComparison.Ordinal))
        {
            _hardwareLiveStatusText = liveStatusText;
            OnPropertyChanged(nameof(HardwareLiveStatusText));
        }

        var unavailableNote = ComputeHardwareUnavailableNote(telemetry, metric);
        if (!string.Equals(_hardwareUnavailableNote, unavailableNote, StringComparison.Ordinal))
        {
            _hardwareUnavailableNote = unavailableNote;
            OnPropertyChanged(nameof(HardwareUnavailableNote));
        }

        var hasUnavailableNote = !string.IsNullOrEmpty(unavailableNote);
        if (_hasHardwareUnavailableNote != hasUnavailableNote)
        {
            _hasHardwareUnavailableNote = hasUnavailableNote;
            OnPropertyChanged(nameof(HasHardwareUnavailableNote));
        }
    }

    private static string ComputeHardwareUnavailableNote(IHardwareTelemetryProvider telemetry, HardwareMetricKind activeMetric)
    {
        if (!telemetry.IsMetricSupported(HardwareMetricKind.GpuTemperature))
        {
            var reason = telemetry.GetUnavailableReason(HardwareMetricKind.GpuTemperature);
            if (!string.IsNullOrWhiteSpace(reason))
            {
                return reason;
            }
        }

        if (!telemetry.IsMetricSupported(activeMetric))
        {
            return telemetry.GetUnavailableReason(activeMetric) ?? "Selected sensor is unavailable on this hardware.";
        }

        return string.Empty;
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
