using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sparkie.Core.Color;
using Sparkie.Core.Lighting;
using CoreGradientStop = Sparkie.Core.Lighting.GradientStop;

namespace Sparkie.App.ViewModels;

public sealed partial class LightingSwatchItemViewModel : ObservableObject
{
    private readonly Action<LightingSwatch> _select;

    public LightingSwatchItemViewModel(LightingSwatch model, Action<LightingSwatch> select)
    {
        Model = model;
        _select = select;
        Brush = new ImmutableSolidColorBrush(Color.FromRgb(model.Color.R, model.Color.G, model.Color.B));
    }

    public LightingSwatch Model { get; }

    public string Name => Model.Name;

    public string? Subtitle => Model.Subtitle;

    public bool HasSubtitle => !string.IsNullOrEmpty(Model.Subtitle);

    public Rgb Rgb => Model.Color;

    public int? Kelvin => Model.Kelvin;

    public IBrush Brush { get; }

    [RelayCommand]
    private void Select() => _select(Model);

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}

public sealed partial class LightingSceneItemViewModel : ObservableObject
{
    private readonly Action<string> _select;

    public LightingSceneItemViewModel(LightingScene model, Action<string> select)
    {
        Model = model;
        _select = select;
    }

    public LightingScene Model { get; }

    public string Id => Model.Id;

    public string Name => Model.Name;

    public string Category => Model.Category;

    public string Description => Model.Description;

    public IReadOnlyList<Rgb> PreviewColors => Model.PreviewColors;

    [RelayCommand]
    private void Select() => _select(Model.Id);

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}

public sealed partial class GradientPresetItemViewModel : ObservableObject
{
    private readonly Action<LightingGradientPreset> _select;

    public GradientPresetItemViewModel(LightingGradientPreset model, Action<LightingGradientPreset> select)
    {
        Model = model;
        _select = select;
        PreviewBrush = BuildPreviewBrush(model.Stops);
    }

    public LightingGradientPreset Model { get; }

    public string Id => Model.Id;

    public string Name => Model.Name;

    public IBrush PreviewBrush { get; }

    [RelayCommand]
    private void Select() => _select(Model);

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    private static LinearGradientBrush BuildPreviewBrush(CoreGradientStop[] stops)
    {
        const int samples = 12;
        Span<Rgb> sampled = stackalloc Rgb[samples + 1];
        LightingGradients.SampleSrgb(stops, sampled);

        var avaloniaStops = new GradientStops();
        for (var i = 0; i <= samples; i++)
        {
            var t = (double)i / samples;
            var rgb = sampled[i];
            avaloniaStops.Add(new Avalonia.Media.GradientStop(Color.FromRgb(rgb.R, rgb.G, rgb.B), t));
        }

        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
            GradientStops = avaloniaStops,
        };
    }
}

public sealed class AmbientTargetOption(DeviceViewModel? device, string label, string? roomKey = null, string? roomName = null)
{
    public DeviceViewModel? Device { get; } = device;

    public string? RoomKey { get; } = roomKey;

    public string? RoomName { get; } = roomName;

    public string Label { get; } = label;

    public bool IsAllLights => Device is null && RoomKey is null;

    public bool IsRoom => RoomKey is not null;

    public override string ToString() => Label;
}

/// <summary>Generic lighting page: solid colour, white temperature, brightness, and animated scenes.</summary>
public sealed partial class AmbientPageViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly AmbientTargetOption _allLightsTarget = new(null, "All lights");
    private AmbientTargetOption _selectedTarget;
    private string[]? _selectedTargetDeviceIds;
    private LightingMode _activeAmbientTab = LightingMode.SolidColor;
    private LightingMode? _lastObservedTargetMode;
    private double _hue;
    private double _saturation = 100;
    private double _kelvin = 4500;
    private string _hexColor = string.Empty;
    private Color? _lastHueColor;
    private Color? _lastKelvinColor;
    private bool _updatingColor;
    private string? _previewScopeLabel;
    private int _selectedGradientStopIndex;
    private LightingSettings? _cachedGradientTarget;
    private List<CoreGradientStop>? _cachedGradientStops;
    private List<CoreGradientStop>? _lastNotifiedGradientStops;
    private int _lastNotifiedGradientStopIndex = -1;
    private bool _lastNotifiedCanAddGradientStop;
    private bool _lastNotifiedCanRemoveGradientStop;

    public AmbientPageViewModel(MainViewModel main)
    {
        _main = main;
        _selectedTarget = _allLightsTarget;
        PreviewBrush = Brushes.Transparent;
        HueBrush = Brushes.Red;
        SaturationTrackBrush = Brushes.Transparent;
        KelvinThumbBrush = Brushes.White;
        _main.Devices.CollectionChanged += (_, _) =>
        {
            RefreshSelectedTargetDeviceIds();
            UpdatePreviewScopeLabel();
        };
        RefreshTargets();

        if (TargetLighting.Mode is LightingMode.Gradient or LightingMode.Scene or LightingMode.HardwareMetric or LightingMode.DeviceScene)
        {
            _activeAmbientTab = TargetLighting.Mode;
        }

        WhiteSwatches = [.. LightingScenes.WhiteSwatches.Select(s => new LightingSwatchItemViewModel(s, SelectSwatch))];
        ColorSwatches = [.. LightingScenes.ColorSwatches.Select(s => new LightingSwatchItemViewModel(s, SelectSwatch))];
        GradientPresets = [.. LightingGradients.Presets.Select(p => new GradientPresetItemViewModel(p, SelectGradientPreset))];
        Scenes = [.. LightingScenes.All.Select(s => new LightingSceneItemViewModel(s, SelectScene))];

        InitializeHardwareMode();
        InitializeDeviceScenesMode();
        SyncColorControlsForActiveTab();
        UpdateKelvinThumbBrush((int)Math.Round(_kelvin));
        RefreshSelections();
        RecordNotifiedGradientState(GetCachedGradientStops());
    }

    public MainViewModel Main => _main;

    public ObservableCollection<AmbientTargetOption> Targets { get; } = [];

    public AmbientTargetOption SelectedTarget
    {
        get => _selectedTarget;
        set
        {
            var next = value ?? _allLightsTarget;
            if (ReferenceEquals(_selectedTarget, next))
            {
                return;
            }

            _selectedTarget = next;
            IsAmbientAllConfirmationOpen = false;
            RefreshSelectedTargetDeviceIds();
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsTargetingAllLights));
            OnPropertyChanged(nameof(HasIndividualTarget));
            NotifyOverridePropertiesChanged();
            SyncControlsFromTarget();
            if (IsDeviceSceneMode)
            {
                _ = EnsureDeviceScenesLoadedAsync(forceRefresh: false);
            }
        }
    }

    public IReadOnlyList<string>? SelectedTargetDeviceIds => _selectedTargetDeviceIds;

    public bool IsTargetingAllLights => _selectedTarget.IsAllLights;

    public bool HasIndividualTarget => !_selectedTarget.IsAllLights;

    public string? PreviewScopeLabel => _previewScopeLabel;

    public bool IsSelectedRoomMixed => _selectedTarget.IsRoom
        ? ComputeSelectedRoomState(GetActiveSelectedRoomDevices()).IsMixed
        : IsTargetingAllLights && ComputeSelectedRoomState(GetActiveAllLightsDevices()).IsMixed;

    public string SelectedRoomMixedLabel => _selectedTarget.IsRoom
        ? ComputeSelectedRoomState(GetActiveSelectedRoomDevices()).MixedLabel
        : IsTargetingAllLights
            ? ComputeSelectedRoomState(GetActiveAllLightsDevices()).MixedLabel
            : string.Empty;

    public string SelectedRoomMixedToolTip
    {
        get
        {
            if (!_selectedTarget.IsRoom && !IsTargetingAllLights)
            {
                return string.Empty;
            }

            var targetDevices = _selectedTarget.IsRoom
                ? GetActiveSelectedRoomDevices()
                : GetActiveAllLightsDevices();
            var state = ComputeSelectedRoomState(targetDevices);
            if (!state.IsMixed)
            {
                return string.Empty;
            }

            return string.Join(Environment.NewLine, targetDevices.Select(LightingProjection.FormatDeviceSummary));
        }
    }

    public bool SelectedTargetHasOverride => _selectedTarget.Device is { } device
        ? device.HasLightingOverride
        : _selectedTarget.IsRoom && GetSelectedRoomDevices().Any(d => d.HasLightingOverride);

    public bool HasAnyOverrides => _main.HasAnyLightingOverrides;

    public bool ShowResetAllOverrides => IsTargetingAllLights && HasAnyOverrides;

    public string ResetAllOverridesText => _main.LightingOverrideCount > 0
        ? $"Reset all ({_main.LightingOverrideCount})"
        : "Reset all";

    public string KeptOverridesBadgeText => _main.LightingOverrideCount switch
    {
        0 => string.Empty,
        1 => "1 custom override kept",
        var count => $"{count} custom overrides kept",
    };

    public bool ShowAmbientAllButton => IsTargetingAllLights && _main.IsMixedActive;

    [ObservableProperty]
    public partial bool IsAmbientAllConfirmationOpen { get; private set; }

    public string AmbientAllConfirmationText => _main.FormatOverrideClearMessage("Switching all lights to ambient");

    public bool IsOverrideUndoVisible => _main.IsOverrideUndoVisible;

    public string OverrideUndoText => _main.OverrideUndoText;

    internal void NotifyOverrideUndoChanged()
    {
        OnPropertyChanged(nameof(IsOverrideUndoVisible));
        OnPropertyChanged(nameof(OverrideUndoText));
    }

    public ObservableCollection<LightingSwatchItemViewModel> WhiteSwatches { get; }

    public ObservableCollection<LightingSwatchItemViewModel> ColorSwatches { get; }

    public ObservableCollection<GradientPresetItemViewModel> GradientPresets { get; }

    public ObservableCollection<LightingSceneItemViewModel> Scenes { get; }

    private LightingSettings TargetLighting
    {
        get
        {
            if (_selectedTarget.Device is { } device)
            {
                return device.EffectiveLighting;
            }

            if (_selectedTarget.RoomKey is not null)
            {
                var activeDevices = GetActiveSelectedRoomDevices();
                return ComputeSelectedRoomState(activeDevices.Count > 0 ? activeDevices : GetSelectedRoomDevices()).Representative;
            }

            return _main.Host.Config.Lighting;
        }
    }

    private LightingAggregateState ComputeSelectedRoomState(List<DeviceViewModel> roomDevices) =>
        LightingProjection.Summarize(roomDevices, _main.Host.Config.Lighting, _activeAmbientTab);

    private List<DeviceViewModel> GetActiveAllLightsDevices()
    {
        var active = new List<DeviceViewModel>(_main.Devices.Count);
        foreach (var device in _main.Devices)
        {
            if (device.Enabled && !device.IsSessionPoweredOff && !string.IsNullOrWhiteSpace(device.Address))
            {
                active.Add(device);
            }
        }

        return active;
    }

    private bool AnyTargetDiffers(Func<LightingSettings, bool> predicate)
    {
        if (_selectedTarget.IsRoom)
        {
            var roomDevices = GetSelectedRoomDevices();
            return roomDevices.Count > 0 && roomDevices.Any(d => predicate(d.EffectiveLighting));
        }

        return predicate(TargetLighting);
    }

    private void RefreshSelectedTargetDeviceIds()
    {
        UpdatePreviewScopeLabel();
        string[]? next = _selectedTarget.IsAllLights
            ? null
            : _selectedTarget.Device is { } device
                ? [device.Id]
                : [.. GetSelectedRoomDevices().Select(d => d.Id)];

        if (AreIdsEqual(_selectedTargetDeviceIds, next))
        {
            return;
        }

        _selectedTargetDeviceIds = next;
        OnPropertyChanged(nameof(SelectedTargetDeviceIds));
    }

    private static bool AreIdsEqual(string[]? a, string[]? b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        if (a is null || b is null || a.Length != b.Length)
        {
            return false;
        }

        for (var i = 0; i < a.Length; i++)
        {
            if (!string.Equals(a[i], b[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private List<DeviceViewModel> GetSelectedRoomDevices()
    {
        if (_selectedTarget.RoomKey is not { } roomKey)
        {
            return [];
        }

        return _main.Devices
            .Where(d => string.Equals(MainViewModel.NormalizeRoomKey(d.Room), roomKey, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private List<DeviceViewModel> GetActiveSelectedRoomDevices()
    {
        if (_selectedTarget.RoomKey is not { } roomKey)
        {
            return [];
        }

        var active = new List<DeviceViewModel>();
        foreach (var device in _main.Devices)
        {
            if (device.Enabled
                && !string.IsNullOrWhiteSpace(device.Address)
                && string.Equals(MainViewModel.NormalizeRoomKey(device.Room), roomKey, StringComparison.OrdinalIgnoreCase))
            {
                active.Add(device);
            }
        }

        return active;
    }

    private EffectiveLightingSummary GetSelectedRoomSummary()
    {
        int sync = 0, solid = 0, gradient = 0, scene = 0, hardware = 0, deviceScene = 0;
        foreach (var device in GetActiveSelectedRoomDevices())
        {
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

        return new EffectiveLightingSummary(sync, solid, scene, gradient, hardware, deviceScene);
    }

    private readonly record struct EditableTargets(
        List<LightingSettings> Lightings,
        List<DeviceViewModel> Devices,
        bool CreatedAnyOverride);

    private EditableTargets GetOrCreateEditableTargetsWithStatus()
    {
        if (_selectedTarget.Device is { } device)
        {
            ClearOverrideUndoSnapshot();
            var created = device.Model.LightingOverride is null;
            device.Model.LightingOverride ??= _main.Host.Config.Lighting.Clone();
            return new EditableTargets([device.Model.LightingOverride], [device], created);
        }

        if (_selectedTarget.IsRoom)
        {
            var roomDevices = GetSelectedRoomDevices();
            if (roomDevices.Count > 0)
            {
                ClearOverrideUndoSnapshot();
            }

            var lightings = new List<LightingSettings>(roomDevices.Count);
            var createdAny = false;
            foreach (var roomDevice in roomDevices)
            {
                if (roomDevice.Model.LightingOverride is null)
                {
                    roomDevice.Model.LightingOverride = _main.Host.Config.Lighting.Clone();
                    createdAny = true;
                }

                lightings.Add(roomDevice.Model.LightingOverride);
            }

            return new EditableTargets(lightings, roomDevices, createdAny);
        }

        return new EditableTargets([_main.Host.Config.Lighting], [], false);
    }

    private (List<LightingSettings> Lightings, List<DeviceViewModel> Devices) GetOrCreateEditableTargets()
    {
        var targets = GetOrCreateEditableTargetsWithStatus();
        return (targets.Lightings, targets.Devices);
    }

    private bool MutateTargetLighting(
        Func<LightingSettings, bool>? differs,
        Action<LightingSettings> apply,
        Action? notifySpecific = null,
        bool lightweightDrag = false,
        bool updateEngineImmediately = false,
        bool commitConfig = true)
    {
        if (differs is not null && !AnyTargetDiffers(differs))
        {
            return false;
        }

        var wasRoomMixed = lightweightDrag && _selectedTarget.IsRoom && IsSelectedRoomMixed;
        var previousHeadline = lightweightDrag && _selectedTarget.IsRoom ? AmbientHeadline : null;

        var targets = GetOrCreateEditableTargetsWithStatus();
        foreach (var editable in targets.Lightings)
        {
            apply(editable);
        }

        notifySpecific?.Invoke();
        if (!lightweightDrag ||
            (_selectedTarget.IsRoom && (wasRoomMixed || IsSelectedRoomMixed || !string.Equals(previousHeadline, AmbientHeadline, StringComparison.Ordinal))))
        {
            NotifyRoomStateChanged();
            OnPropertyChanged(nameof(AmbientHeadline));
        }

        if (!lightweightDrag || targets.CreatedAnyOverride)
        {
            NotifyOverridePropertiesChanged();
            NotifyAffectedDevices(targets.Devices);
        }

        if (commitConfig)
        {
            _main.ConfigChanged(rebuildLayers: !lightweightDrag);
            if (!lightweightDrag && updateEngineImmediately && _main.IsSyncing)
            {
                _main.Host.Engine.UpdateConfig(_main.BuildEngineConfigSnapshot());
            }
        }

        return true;
    }

    private static double NormalizeAngleDegrees(double value)
    {
        var normalized = Math.Round(value) % 360.0;
        if (normalized < 0.0)
        {
            normalized += 360.0;
        }

        if (normalized >= 360.0)
        {
            normalized = 0.0;
        }

        return normalized;
    }

    private static void NotifyAffectedDevices(List<DeviceViewModel> devices)
    {
        foreach (var device in devices)
        {
            device.NotifyLightingModeChanged();
        }
    }

    public bool IsAmbientActive
    {
        get
        {
            if (_selectedTarget.Device is { } device)
            {
                return _main.IsSyncing && device.IsAmbientEffective;
            }

            if (_selectedTarget.IsRoom)
            {
                var summary = GetSelectedRoomSummary();
                return _main.IsSyncing && summary.AmbientCount > 0;
            }

            return _main.IsAmbientActive;
        }
    }

    public string AmbientPowerText
    {
        get
        {
            if (_selectedTarget.Device is { } device)
            {
                return !_main.IsSyncing ? "Ambient off"
                    : device.IsAmbientEffective ? "Ambient on"
                    : "Switch to ambient";
            }

            if (_selectedTarget.IsRoom)
            {
                var summary = GetSelectedRoomSummary();
                if (!_main.IsSyncing || summary.TotalCount == 0)
                {
                    return "Ambient off";
                }

                return summary.AmbientCount > 0 && summary.ScreenSyncCount > 0 ? "Mixed on"
                    : summary.AmbientCount > 0 ? "Ambient on"
                    : "Switch to ambient";
            }

            return !_main.IsSyncing ? "Ambient off"
                : _main.IsMixedActive ? "Mixed on"
                : _main.IsAmbientOnlyActive ? "Ambient on"
                : "Switch to ambient";
        }
    }

    public string AmbientPowerToolTip
    {
        get
        {
            if (_selectedTarget.Device is { } device)
            {
                return !_main.IsSyncing ? $"Turn ambient lighting on for {device.Title}."
                    : device.IsAmbientEffective ? $"Switch {device.Title} from ambient lighting back to live screen sync."
                    : $"Switch {device.Title} to ambient lighting.";
            }

            if (_selectedTarget.RoomName is { } roomName)
            {
                return !_main.IsSyncing ? $"Turn ambient lighting on for {roomName}."
                    : IsAmbientActive ? $"Switch {roomName} from ambient lighting back to live screen sync."
                    : $"Switch {roomName} to ambient lighting.";
            }

            return !_main.IsSyncing ? "Turn ambient lighting on for all lights."
                : _main.IsMixedActive ? "Turn all active lights off and return them to normal."
                : _main.IsAmbientOnlyActive ? "Turn ambient lighting off and return your lights to normal."
                : "Switch all lights from live screen sync to ambient lighting.";
        }
    }

    public string AmbientHeadline
    {
        get
        {
            if (_selectedTarget.RoomName is { } roomName)
            {
                var activeDevices = GetActiveSelectedRoomDevices();
                var summary = GetSelectedRoomSummary();
                if (summary.TotalCount == 0)
                {
                    return $"{roomName}: No enabled lights";
                }

                if (!_main.IsSyncing)
                {
                    return "Off — turn on to set a colour or scene";
                }

                if (summary.AmbientCount > 0 && summary.ScreenSyncCount > 0)
                {
                    return $"{roomName}: {summary.AmbientCount} ambient, {summary.ScreenSyncCount} screen sync";
                }

                if (summary.ScreenSyncCount > 0)
                {
                    return $"{roomName}: Screen sync is running — pick a colour or scene to switch";
                }

                var roomState = ComputeSelectedRoomState(activeDevices);
                if (roomState.IsMixed)
                {
                    return roomState.HasUniformBrightness
                        ? $"{roomName}: {roomState.MixedLabel} at {Math.Round(roomState.Representative.Brightness * 100):0}%"
                        : $"{roomName}: {roomState.MixedLabel}";
                }

                var roomTarget = roomState.Representative;
                return roomTarget.Mode switch
                {
                    LightingMode.SolidColor => roomTarget.SolidKelvin is int roomKelvin
                        ? $"{roomName}: Showing white {roomKelvin}K at {BrightnessPercent:0}%"
                        : $"{roomName}: Showing solid colour {roomTarget.SolidColor.ToHex()} at {BrightnessPercent:0}%",
                    LightingMode.Gradient => $"{roomName}: Showing {LightingSettings.NormalizeGradientStops(roomTarget.GradientStops).Count}-stop gradient at {BrightnessPercent:0}%",
                    LightingMode.Scene => $"{roomName}: Playing {LightingScenes.Find(roomTarget.SceneId).Name} at {BrightnessPercent:0}%",
                    LightingMode.HardwareMetric => $"{roomName}: Live hardware telemetry · {HardwareMetricSettings.GetDisplayName((roomTarget.HardwareMetric ?? new HardwareMetricSettings()).Metric)} at {BrightnessPercent:0}%",
                    LightingMode.DeviceScene => roomTarget.DeviceScene is { HasSelection: true } roomDs
                        ? $"{roomName}: Running {(roomDs.Kind == Sparkie.Core.Cloud.GoveeDeviceSceneKind.Diy ? "DIY mode" : "firmware scene")} {roomDs.DisplayName} on the lights themselves"
                        : $"{roomName}: Device scenes — pick a firmware scene or DIY mode",
                    _ => $"{roomName}: Screen sync is running — pick a colour or scene to switch",
                };
            }

            var target = TargetLighting;
            var prefix = _selectedTarget.Device is { } device
                ? $"{device.Title}: "
                : string.Empty;
            if (target.Mode == LightingMode.DeviceScene && target.DeviceScene is { HasSelection: true } activeDs)
            {
                var kindLabel = activeDs.Kind == Sparkie.Core.Cloud.GoveeDeviceSceneKind.Diy ? "DIY mode" : "firmware scene";
                return _main.IsSyncing
                    ? $"{prefix}Running {kindLabel} {activeDs.DisplayName} on the light itself"
                    : $"{prefix}Last started {kindLabel} {activeDs.DisplayName} — it plays on without Sparkie";
            }

            if (!_main.IsSyncing)
            {
                return "Off — turn on to set a colour or scene";
            }

            return target.Mode switch
            {
                LightingMode.SolidColor => target.SolidKelvin is int kelvin
                    ? $"{prefix}Showing white {kelvin}K at {BrightnessPercent:0}%"
                    : $"{prefix}Showing solid colour {target.SolidColor.ToHex()} at {BrightnessPercent:0}%",
                LightingMode.Gradient => $"{prefix}Showing {GetCachedGradientStops().Count}-stop gradient at {BrightnessPercent:0}%",
                LightingMode.Scene => $"{prefix}Playing {LightingScenes.Find(target.SceneId).Name} at {BrightnessPercent:0}%",
                LightingMode.HardwareMetric => $"{prefix}Live hardware telemetry · {HardwareMetricSettings.GetDisplayName((target.HardwareMetric ?? new HardwareMetricSettings()).Metric)} at {BrightnessPercent:0}%",
                LightingMode.DeviceScene => $"{prefix}Device scenes — pick a firmware scene or DIY mode",
                _ => _main.IsMixedMode && IsTargetingAllLights
                    ? _main.SyncHeadline
                    : $"{prefix}Screen sync is running — pick a colour or scene to switch",
            };
        }
    }

    public bool IsSolidMode
    {
        get => _activeAmbientTab == LightingMode.SolidColor;
        set
        {
            if (value)
            {
                SetTab(LightingMode.SolidColor);
            }
        }
    }

    public bool IsGradientMode
    {
        get => _activeAmbientTab == LightingMode.Gradient;
        set
        {
            if (value)
            {
                SetTab(LightingMode.Gradient);
            }
        }
    }

    public bool IsSceneMode
    {
        get => _activeAmbientTab == LightingMode.Scene;
        set
        {
            if (value)
            {
                SetTab(LightingMode.Scene);
            }
        }
    }

    public IReadOnlyList<CoreGradientStop> GradientStops => GetCachedGradientStops();

    public int SelectedGradientStopIndex
    {
        get
        {
            var count = GetCachedGradientStops().Count;
            return count == 0 ? 0 : Math.Clamp(_selectedGradientStopIndex, 0, count - 1);
        }
        set
        {
            var stops = GetCachedGradientStops();
            var clamped = stops.Count == 0 ? 0 : Math.Clamp(value, 0, stops.Count - 1);
            if (_selectedGradientStopIndex != clamped)
            {
                _selectedGradientStopIndex = clamped;
                _lastNotifiedGradientStopIndex = clamped;
                OnPropertyChanged();
                if (_activeAmbientTab == LightingMode.Gradient)
                {
                    SyncFromSolidColor(stops[clamped].Color);
                }
            }
        }
    }

    public bool CanAddGradientStop => GetCachedGradientStops().Count < LightingSettings.MaxGradientStops;

    public bool CanRemoveGradientStop => GetCachedGradientStops().Count > LightingSettings.MinGradientStops;

    public bool GradientSpatial
    {
        get => TargetLighting.GradientSpatial;
        set => MutateTargetLighting(
            l => l.GradientSpatial != value,
            editable => editable.GradientSpatial = value,
            () =>
            {
                OnPropertyChanged();
                OnPropertyChanged(nameof(GradientSpatialModeText));
            },
            updateEngineImmediately: true);
    }

    public string GradientSpatialModeText => TargetLighting.GradientSpatial ? "Room sync" : "Per device";

    public double GradientAngleDegrees
    {
        get => Math.Round(TargetLighting.GradientAngleDegrees);
        set
        {
            if (!double.IsFinite(value))
            {
                return;
            }

            var normalized = NormalizeAngleDegrees(value);
            MutateTargetLighting(
                l => Math.Abs(l.GradientAngleDegrees - normalized) > 1e-6,
                editable => editable.GradientAngleDegrees = normalized,
                () =>
                {
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(GradientAngleText));
                },
                lightweightDrag: true);
        }
    }

    public string GradientAngleText
    {
        get
        {
            var deg = Math.Round(TargetLighting.GradientAngleDegrees) % 360;
            return deg switch
            {
                0 => "0° →",
                90 => "90° ↓",
                180 => "180° ←",
                270 => "270° ↑",
                _ => $"{deg:0}°",
            };
        }
    }

    public double BrightnessPercent
    {
        get => Math.Round(TargetLighting.Brightness * 100);
        set
        {
            if (!double.IsFinite(value) || _updatingColor)
            {
                return;
            }

            var clamped = Math.Clamp(Math.Round(value) / 100.0, LightingSettings.MinBrightness, LightingSettings.MaxBrightness);
            if (AnyTargetDiffers(l => Math.Abs(l.Brightness - clamped) > 1e-6))
            {
                var (lightings, affectedDevices) = GetOrCreateEditableTargets();
                foreach (var editable in lightings)
                {
                    editable.Brightness = clamped;
                }

                OnPropertyChanged();
                NotifyEffectiveBrightnessChanged();
                NotifyRoomStateChanged();
                OnPropertyChanged(nameof(AmbientHeadline));
                NotifyOverridePropertiesChanged();
                NotifyAffectedDevices(affectedDevices);
                if (!IsAmbientActive && !_main.IsScreenSyncActive)
                {
                    foreach (var editable in lightings)
                    {
                        editable.Mode = _activeAmbientTab;
                    }

                    NotifyAffectedDevices(affectedDevices);
                    _ = EnsureAmbientRunningAsync();
                }
                else
                {
                    _main.ConfigChanged();
                }
            }
        }
    }

    public double EffectiveBrightnessPercent
    {
        get
        {
            if (_selectedTarget.Device is { } device)
            {
                return Math.Round(TargetLighting.Brightness * device.Model.Brightness * 100, MidpointRounding.AwayFromZero);
            }

            if (_selectedTarget.IsRoom)
            {
                var (hasValue, minEff, _, _) = ComputeRoomEffectiveBrightness();
                if (hasValue)
                {
                    return minEff;
                }
            }

            return BrightnessPercent;
        }
    }

    public string EffectiveBrightnessText
    {
        get
        {
            if (_selectedTarget.Device is { } device)
            {
                return $"Effective: {EffectiveBrightnessPercent:0}% ({BrightnessPercent:0}% × {device.BrightnessPercent:0}% cap)";
            }

            if (_selectedTarget.IsRoom)
            {
                var (hasValue, minEff, maxEff, _) = ComputeRoomEffectiveBrightness();
                if (hasValue)
                {
                    return FormatEffectiveRange(minEff, maxEff);
                }
            }

            return string.Empty;
        }
    }

    public string EffectiveBrightnessCompactText
    {
        get
        {
            if (_selectedTarget.Device is not null)
            {
                return $"Effective: {EffectiveBrightnessPercent:0}%";
            }

            if (_selectedTarget.IsRoom)
            {
                var (hasValue, minEff, maxEff, _) = ComputeRoomEffectiveBrightness();
                if (hasValue)
                {
                    return FormatEffectiveRange(minEff, maxEff);
                }
            }

            return string.Empty;
        }
    }

    public bool HasEffectiveBrightnessText => !string.IsNullOrEmpty(EffectiveBrightnessText);

    public string EffectiveBrightnessToolTip
    {
        get
        {
            if (_selectedTarget.Device is not null)
            {
                return EffectiveBrightnessText;
            }

            if (_selectedTarget.IsRoom)
            {
                var (hasValue, _, _, tooltip) = ComputeRoomEffectiveBrightness();
                if (hasValue)
                {
                    return tooltip;
                }
            }

            return string.Empty;
        }
    }

    private (bool HasValue, double MinPercent, double MaxPercent, string ToolTip) ComputeRoomEffectiveBrightness()
    {
        var roomDevices = GetActiveSelectedRoomDevices();
        if (roomDevices.Count == 0)
        {
            return (false, 0, 0, string.Empty);
        }

        var minEff = double.MaxValue;
        var maxEff = double.MinValue;
        var lines = new List<string>(roomDevices.Count + 1);
        foreach (var device in roomDevices)
        {
            var ambientPct = Math.Round(device.EffectiveLighting.Brightness * 100, MidpointRounding.AwayFromZero);
            var eff = Math.Round(device.EffectiveLighting.Brightness * device.Model.Brightness * 100, MidpointRounding.AwayFromZero);
            if (eff < minEff)
            {
                minEff = eff;
            }

            if (eff > maxEff)
            {
                maxEff = eff;
            }

            lines.Add($"{device.Title}: {eff:0}% ({ambientPct:0}% × {device.BrightnessPercent:0}% cap)");
        }

        var header = FormatEffectiveRange(minEff, maxEff);
        lines.Insert(0, header);
        return (true, minEff, maxEff, string.Join(Environment.NewLine, lines));
    }

    private static string FormatEffectiveRange(double minEff, double maxEff) =>
        Math.Abs(maxEff - minEff) < 0.5
            ? $"Effective: {minEff:0}%"
            : $"Effective: {minEff:0}%–{maxEff:0}%";

    public double SceneSpeedPercent
    {
        get => Math.Round(TargetLighting.SceneSpeed * 100);
        set
        {
            if (!double.IsFinite(value) || _updatingColor)
            {
                return;
            }

            var clamped = Math.Clamp(Math.Round(value) / 100.0, LightingSettings.MinSceneSpeed, LightingSettings.MaxSceneSpeed);
            MutateTargetLighting(
                l => Math.Abs(l.SceneSpeed - clamped) > 1e-6,
                editable => editable.SceneSpeed = clamped,
                () =>
                {
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(SceneSpeedText));
                });
        }
    }

    public string SceneSpeedText => $"{TargetLighting.SceneSpeed:0.0}×";

    public bool SpatialScenes
    {
        get => TargetLighting.SpatialScenes;
        set => MutateTargetLighting(
            l => l.SpatialScenes != value,
            editable => editable.SpatialScenes = value,
            () =>
            {
                OnPropertyChanged();
                OnPropertyChanged(nameof(SpatialModeText));
            },
            updateEngineImmediately: true);
    }

    public string SpatialModeText => TargetLighting.SpatialScenes ? "Room sync" : "Per device";

    public string ActiveSceneId => LightingScenes.Find(TargetLighting.SceneId).Id;

    public double SceneDirectionDegrees
    {
        get => Math.Round(TargetLighting.SceneDirectionDegrees);
        set
        {
            if (!double.IsFinite(value))
            {
                return;
            }

            var normalized = NormalizeAngleDegrees(value);
            MutateTargetLighting(
                l => Math.Abs(l.SceneDirectionDegrees - normalized) > 1e-6,
                editable => editable.SceneDirectionDegrees = normalized,
                () =>
                {
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(SceneDirectionText));
                },
                lightweightDrag: true);
        }
    }

    public string SceneDirectionText
    {
        get
        {
            var deg = Math.Round(TargetLighting.SceneDirectionDegrees) % 360;
            return deg switch
            {
                0 => "0° →",
                90 => "90° ↓",
                180 => "180° ←",
                270 => "270° ↑",
                _ => $"{deg:0}°",
            };
        }
    }

    public double Hue
    {
        get => _hue;
        set
        {
            if (!double.IsFinite(value) || _updatingColor)
            {
                return;
            }

            var clamped = Math.Clamp(value, 0, 360);
            if (SetProperty(ref _hue, clamped))
            {
                UpdateHueBrushes();
                ApplyHsb();
            }
        }
    }

    public double SaturationPercent
    {
        get => _saturation;
        set
        {
            if (!double.IsFinite(value) || _updatingColor)
            {
                return;
            }

            var clamped = Math.Clamp(value, 0, 100);
            if (SetProperty(ref _saturation, clamped))
            {
                ApplyHsb();
            }
        }
    }

    public double Kelvin
    {
        get => _kelvin;
        set
        {
            if (!double.IsFinite(value) || _updatingColor)
            {
                return;
            }

            var clamped = Math.Clamp((int)Math.Round(value), LightingSettings.MinKelvin, LightingSettings.MaxKelvin);
            if ((int)Math.Round(_kelvin) != clamped || TargetLighting.SolidKelvin != clamped)
            {
                _kelvin = clamped;
                OnPropertyChanged();
                OnPropertyChanged(nameof(KelvinText));
                UpdateKelvinThumbBrush(clamped);
                var gains = ColorTemperature.ToRgbGains(clamped);
                var color = Rgb.FromUnit(gains.X, gains.Y, gains.Z);
                SetSolidColor(color, solidKelvin: clamped);
            }
        }
    }

    public string KelvinText => IsWhiteTemperatureActive ? $"{_kelvin:0}K" : "RGB active";

    public bool IsWhiteTemperatureActive => TargetLighting.SolidKelvin.HasValue;

    public string HexColor
    {
        get => _hexColor;
        set
        {
            var next = value ?? string.Empty;
            if (SetProperty(ref _hexColor, next) && !_updatingColor)
            {
                if (Rgb.TryParseHex(next, out var parsed))
                {
                    IsHexColorInvalid = false;
                    if (_activeAmbientTab == LightingMode.Gradient)
                    {
                        SetSelectedGradientStopColor(parsed);
                    }
                    else
                    {
                        SetSolidColor(parsed);
                    }
                }
                else
                {
                    IsHexColorInvalid = true;
                }
            }
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HexColorHint))]
    public partial bool IsHexColorInvalid { get; private set; }

    public string HexColorHint => IsHexColorInvalid
        ? "Invalid hex — use #RRGGBB"
        : "Use 6-digit hex, e.g. #FFA85C";

    [ObservableProperty]
    public partial IBrush PreviewBrush { get; private set; }

    [ObservableProperty]
    public partial IBrush HueBrush { get; private set; }

    [ObservableProperty]
    public partial IBrush SaturationTrackBrush { get; private set; }

    [ObservableProperty]
    public partial IBrush KelvinThumbBrush { get; private set; }

    public void CommitOrRevertHexColor()
    {
        if (Rgb.TryParseHex(_hexColor, out var parsed))
        {
            IsHexColorInvalid = false;
            var canonical = parsed.ToHex();
            if (!string.Equals(_hexColor, canonical, StringComparison.Ordinal))
            {
                _updatingColor = true;
                try
                {
                    _hexColor = canonical;
                    OnPropertyChanged(nameof(HexColor));
                }
                finally
                {
                    _updatingColor = false;
                }
            }

            return;
        }

        _updatingColor = true;
        try
        {
            var fallback = _activeAmbientTab == LightingMode.Gradient
                ? GetSelectedGradientStopColor()
                : TargetLighting.SolidColor;
            _hexColor = fallback.ToHex();
            OnPropertyChanged(nameof(HexColor));
            IsHexColorInvalid = false;
        }
        finally
        {
            _updatingColor = false;
        }
    }

    [RelayCommand]
    private void ClearSelectedTargetOverride()
    {
        ClearedOverridesSnapshot? snapshot;
        var cleared = false;
        if (_selectedTarget.Device is { } device)
        {
            snapshot = CaptureOverridesSnapshot([device], previousSharedMode: null);
            cleared = device.ClearLightingOverride(notify: false);
        }
        else if (_selectedTarget.IsRoom)
        {
            var roomDevices = GetSelectedRoomDevices();
            snapshot = CaptureOverridesSnapshot(roomDevices, previousSharedMode: null);
            foreach (var roomDevice in roomDevices)
            {
                if (roomDevice.ClearLightingOverride(notify: false))
                {
                    cleared = true;
                }
            }
        }
        else
        {
            return;
        }

        if (cleared)
        {
            _main.SetOverrideUndoSnapshot(snapshot);
            _main.ConfigChanged();
            if (_main.IsSyncing)
            {
                _main.Host.Engine.UpdateConfig(_main.BuildEngineConfigSnapshot());
            }

            _main.RefreshLightingStatus();
            SyncControlsFromTarget();
        }
    }

    [RelayCommand]
    private void ClearAllOverrides()
    {
        var snapshot = _main.CaptureOverridesSnapshot(previousSharedMode: null);
        if (_main.ClearAllLightingOverrides())
        {
            IsAmbientAllConfirmationOpen = false;
            _main.SetOverrideUndoSnapshot(snapshot);
            SyncControlsFromTarget();
        }
    }

    [RelayCommand]
    private Task UndoClearedOverridesAsync() => _main.UndoClearedOverridesAsync();

    [RelayCommand]
    private void DismissOverrideUndo() => _main.ClearOverrideUndoSnapshot();

    private ClearedOverridesSnapshot? CaptureOverridesSnapshot(
        IEnumerable<DeviceViewModel> devices,
        LightingMode? previousSharedMode,
        string? actionSummary = null,
        IReadOnlyList<string>? createdPreservationOverrideDeviceIds = null)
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
                _main.Host.Config.Lighting.Clone(),
                _main.IsSyncing,
                actionSummary,
                createdPreservationOverrideDeviceIds)
            : null;
    }

    private void ClearOverrideUndoSnapshot() => _main.ClearOverrideUndoSnapshot();

    private void PruneOverrideUndoSnapshot() => _main.PruneOverrideUndoSnapshot();

    [RelayCommand]
    private Task RequestAmbientAllAsync()
    {
        IsAmbientAllConfirmationOpen = false;
        return ConfirmAmbientAllCoreAsync();
    }

    [RelayCommand]
    private Task ConfirmAmbientAllAsync()
    {
        IsAmbientAllConfirmationOpen = false;
        return ConfirmAmbientAllCoreAsync();
    }

    [RelayCommand]
    private void CancelAmbientAll() => IsAmbientAllConfirmationOpen = false;

    private async Task ConfirmAmbientAllCoreAsync()
    {
        if (_activeAmbientTab == LightingMode.DeviceScene && !_main.Devices.Any(d => d.CanPlayDeviceScenes))
        {
            SetDeviceSceneError(BuildNoCompatibleDeviceSceneError(_main.Devices));
            return;
        }

        if (!TryGetActivationScene(out _))
        {
            return;
        }

        var previousMode = _main.Host.Config.Lighting.Mode;
        var devicesToClear = _activeAmbientTab == LightingMode.DeviceScene
            ? _main.Devices.Where(d => d.CanPlayDeviceScenes)
            : _main.Devices;
        var createdPreservationIds = _activeAmbientTab == LightingMode.DeviceScene && previousMode != LightingMode.DeviceScene
            ? _main.Devices.Where(d => !d.CanPlayDeviceScenes && !d.HasLightingOverride).Select(d => d.Id).ToList()
            : null;
        var snapshot = CaptureOverridesSnapshot(
            devicesToClear,
            previousSharedMode: previousMode != _activeAmbientTab ? previousMode : null,
            actionSummary: "All lights switched to ambient.",
            createdPreservationOverrideDeviceIds: createdPreservationIds);
        await _main.SetLightingModeAsync(_activeAmbientTab, startIfStopped: true, clearOverrides: true);
        if (snapshot is not null)
        {
            _main.SetOverrideUndoSnapshot(snapshot);
        }

        NotifyState();
    }

    [RelayCommand]
    private async Task ToggleAmbientAsync()
    {
        if (_selectedTarget.Device is { } targetDevice)
        {
            if (_main.IsSyncing && targetDevice.IsAmbientEffective)
            {
                ClearOverrideUndoSnapshot();
                if (_main.Host.Config.Lighting.Mode == LightingMode.ScreenSync)
                {
                    targetDevice.ClearLightingOverride(notify: false);
                }
                else
                {
                    var next = targetDevice.EffectiveLighting.Clone();
                    next.Mode = LightingMode.ScreenSync;
                    targetDevice.SetLightingOverride(next, notify: false);
                }

                _main.ConfigChanged();
                _main.Host.Engine.UpdateConfig(_main.BuildEngineConfigSnapshot());
                _main.RefreshLightingStatus();
                SyncControlsFromTarget();
                return;
            }

            if (_activeAmbientTab == LightingMode.DeviceScene && !targetDevice.CanPlayDeviceScenes)
            {
                SetDeviceSceneError(BuildNoCompatibleDeviceSceneError([targetDevice]));
                return;
            }

            if (!TryGetActivationScene(out var deviceScene))
            {
                return;
            }

            var (lightings, affectedDevices) = GetOrCreateEditableTargets();
            foreach (var editable in lightings)
            {
                editable.Mode = _activeAmbientTab;
                editable.DeviceScene = deviceScene?.Clone() ?? editable.DeviceScene;
            }

            NotifyAffectedDevices(affectedDevices);
            await EnsureAmbientRunningAsync();
            return;
        }

        if (_selectedTarget.IsRoom)
        {
            var activeDevices = GetActiveSelectedRoomDevices();
            if (activeDevices.Count == 0)
            {
                return;
            }

            var summary = GetSelectedRoomSummary();
            if (_main.IsSyncing && summary.AmbientCount > 0)
            {
                ClearOverrideUndoSnapshot();
                foreach (var roomDevice in activeDevices)
                {
                    if (_main.Host.Config.Lighting.Mode == LightingMode.ScreenSync)
                    {
                        roomDevice.ClearLightingOverride(notify: false);
                    }
                    else
                    {
                        var next = roomDevice.EffectiveLighting.Clone();
                        next.Mode = LightingMode.ScreenSync;
                        roomDevice.SetLightingOverride(next, notify: false);
                    }
                }

                _main.ConfigChanged();
                _main.Host.Engine.UpdateConfig(_main.BuildEngineConfigSnapshot());
                _main.RefreshLightingStatus();
                SyncControlsFromTarget();
                return;
            }

            if (_activeAmbientTab == LightingMode.DeviceScene)
            {
                var roomDevices = GetSelectedRoomDevices();
                var compatibleRoomDevices = roomDevices.Where(d => d.CanPlayDeviceScenes).ToList();
                if (compatibleRoomDevices.Count == 0)
                {
                    SetDeviceSceneError(BuildNoCompatibleDeviceSceneError(roomDevices));
                    return;
                }

                if (!TryGetActivationScene(out var roomDeviceScene))
                {
                    return;
                }

                ClearOverrideUndoSnapshot();
                foreach (var roomDevice in compatibleRoomDevices)
                {
                    var editable = roomDevice.Model.LightingOverride ??= _main.Host.Config.Lighting.Clone();
                    editable.Mode = LightingMode.DeviceScene;
                    editable.DeviceScene = roomDeviceScene?.Clone() ?? editable.DeviceScene;
                }

                NotifyAffectedDevices(compatibleRoomDevices);
                await EnsureAmbientRunningAsync();
                return;
            }

            if (!TryGetActivationScene(out var deviceScene))
            {
                return;
            }

            var (lightings, affectedDevices) = GetOrCreateEditableTargets();
            foreach (var editable in lightings)
            {
                editable.Mode = _activeAmbientTab;
                editable.DeviceScene = deviceScene?.Clone() ?? editable.DeviceScene;
            }

            NotifyAffectedDevices(affectedDevices);
            await EnsureAmbientRunningAsync();
            return;
        }

        if (_main.IsAmbientOnlyActive || _main.IsMixedActive)
        {
            await _main.StopSyncAsync();
            NotifyState();
            return;
        }

        if (_activeAmbientTab == LightingMode.DeviceScene && !_main.Devices.Any(d => d.CanPlayDeviceScenes))
        {
            SetDeviceSceneError(BuildNoCompatibleDeviceSceneError(_main.Devices));
            return;
        }

        if (!TryGetActivationScene(out _))
        {
            return;
        }

        await _main.SetLightingModeAsync(_activeAmbientTab, startIfStopped: true, clearOverrides: false);
        NotifyState();
    }

    public void SelectSwatch(LightingSwatch swatch) => SelectSwatch(swatch.Color, swatch.Kelvin);

    public void SelectSwatch(Rgb color) => SelectSwatch(color, kelvin: null);

    private void SelectSwatch(Rgb color, int? kelvin)
    {
        SetActiveAmbientTab(LightingMode.SolidColor);
        var (lightings, affectedDevices) = GetOrCreateEditableTargets();
        var modeChanged = lightings.Any(l => l.Mode != LightingMode.SolidColor);
        foreach (var editable in lightings)
        {
            editable.Mode = LightingMode.SolidColor;
        }

        SetSolidColor(color, activate: false, solidKelvin: kelvin);
        OnPropertyChanged(nameof(IsSolidMode));
        OnPropertyChanged(nameof(IsGradientMode));
        OnPropertyChanged(nameof(IsSceneMode));
        OnPropertyChanged(nameof(IsHardwareMode));
        OnPropertyChanged(nameof(IsDeviceSceneMode));
        NotifyRoomStateChanged();
        NotifyOverridePropertiesChanged();
        NotifyAffectedDevices(affectedDevices);
        _ = EnsureAmbientRunningAsync(modeChanged);
    }

    public void SelectScene(string sceneId)
    {
        SetActiveAmbientTab(LightingMode.Scene);
        var (lightings, affectedDevices) = GetOrCreateEditableTargets();
        var modeChanged = lightings.Any(l => l.Mode != LightingMode.Scene);
        var resolvedSceneId = LightingScenes.Find(sceneId).Id;
        foreach (var editable in lightings)
        {
            editable.Mode = LightingMode.Scene;
            editable.SceneId = resolvedSceneId;
        }

        OnPropertyChanged(nameof(ActiveSceneId));
        OnPropertyChanged(nameof(IsSolidMode));
        OnPropertyChanged(nameof(IsGradientMode));
        OnPropertyChanged(nameof(IsSceneMode));
        OnPropertyChanged(nameof(IsHardwareMode));
        OnPropertyChanged(nameof(IsDeviceSceneMode));
        NotifyRoomStateChanged();
        OnPropertyChanged(nameof(AmbientHeadline));
        NotifyOverridePropertiesChanged();
        NotifyAffectedDevices(affectedDevices);
        RefreshSelections();
        _ = EnsureAmbientRunningAsync(modeChanged);
    }

    public void SelectGradientPreset(LightingGradientPreset preset)
    {
        SetActiveAmbientTab(LightingMode.Gradient);
        var modeChanged = AnyTargetDiffers(l => l.Mode != LightingMode.Gradient);
        var normalized = LightingSettings.NormalizeGradientStops([.. preset.Stops]);
        MutateTargetLighting(
            differs: null,
            apply: editable =>
            {
                editable.Mode = LightingMode.Gradient;
                editable.GradientStops = [.. normalized];
            },
            notifySpecific: () =>
            {
                _selectedGradientStopIndex = Math.Clamp(normalized.Count / 2, 0, normalized.Count - 1);
                SyncFromSolidColor(normalized[_selectedGradientStopIndex].Color);
                NotifyGradientPropertiesChanged();
                OnPropertyChanged(nameof(IsSolidMode));
                OnPropertyChanged(nameof(IsGradientMode));
                OnPropertyChanged(nameof(IsSceneMode));
                OnPropertyChanged(nameof(IsHardwareMode));
                OnPropertyChanged(nameof(IsDeviceSceneMode));
                RefreshSelections();
            },
            commitConfig: false);

        _ = EnsureAmbientRunningAsync(modeChanged);
    }

    public void SelectGradientStop(int index) => SelectedGradientStopIndex = index;

    [RelayCommand(CanExecute = nameof(CanAddGradientStop))]
    private void AddGradientStop()
    {
        var stops = LightingSettings.NormalizeGradientStops(TargetLighting.GradientStops);
        if (stops.Count >= LightingSettings.MaxGradientStops)
        {
            return;
        }

        // Insert in the widest gap between existing stops (or leading/trailing edge if wider).
        var bestPos = 0.5;
        var bestGap = -1.0;

        if (stops[0].Position > bestGap)
        {
            bestGap = stops[0].Position;
            bestPos = stops[0].Position * 0.5;
        }

        for (var i = 0; i < stops.Count - 1; i++)
        {
            var gap = stops[i + 1].Position - stops[i].Position;
            if (gap > bestGap)
            {
                bestGap = gap;
                bestPos = (stops[i].Position + stops[i + 1].Position) * 0.5;
            }
        }

        var trailingGap = 1.0 - stops[^1].Position;
        if (trailingGap > bestGap)
        {
            bestPos = stops[^1].Position + (trailingGap * 0.5);
        }

        InsertGradientStopAt(bestPos);
    }

    public void InsertGradientStopAt(double position)
    {
        var stops = LightingSettings.NormalizeGradientStops(TargetLighting.GradientStops);
        if (stops.Count >= LightingSettings.MaxGradientStops)
        {
            return;
        }

        var clampedPos = double.IsFinite(position) ? Math.Clamp(position, 0.0, 1.0) : 0.5;
        var sampledColor = LightingGradients.SampleSrgb(stops.ToArray(), clampedPos);
        var inserted = new CoreGradientStop(clampedPos, sampledColor);

        // Find sorted insertion index.
        var insertIndex = 0;
        while (insertIndex < stops.Count && stops[insertIndex].Position <= clampedPos)
        {
            insertIndex++;
        }

        stops.Insert(insertIndex, inserted);
        _selectedGradientStopIndex = insertIndex;
        ApplyGradientStops(stops, updateHsb: true);
    }

    public int MoveGradientStop(int index, double position)
    {
        var stops = LightingSettings.NormalizeGradientStops(TargetLighting.GradientStops);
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
        _selectedGradientStopIndex = newIndex;
        ApplyGradientStops(stops, updateHsb: false);
        return newIndex;
    }

    [RelayCommand(CanExecute = nameof(CanRemoveGradientStop))]
    private void RemoveSelectedGradientStop()
    {
        var stops = LightingSettings.NormalizeGradientStops(TargetLighting.GradientStops);
        if (stops.Count <= LightingSettings.MinGradientStops)
        {
            return;
        }

        var removeIdx = Math.Clamp(_selectedGradientStopIndex, 0, stops.Count - 1);
        stops.RemoveAt(removeIdx);
        _selectedGradientStopIndex = Math.Clamp(removeIdx, 0, stops.Count - 1);
        ApplyGradientStops(stops, updateHsb: true);
    }

    private void SetSelectedGradientStopColor(Rgb color, bool updateHsb = true)
    {
        var stops = LightingSettings.NormalizeGradientStops(TargetLighting.GradientStops);
        var idx = Math.Clamp(_selectedGradientStopIndex, 0, stops.Count - 1);
        stops[idx] = stops[idx] with { Color = color };
        _selectedGradientStopIndex = idx;
        ApplyGradientStops(stops, updateHsb);
    }

    private void ApplyGradientStops(List<CoreGradientStop> stops, bool updateHsb)
    {
        var normalized = LightingSettings.NormalizeGradientStops(stops);
        var selectedIdx = Math.Clamp(_selectedGradientStopIndex, 0, normalized.Count - 1);
        _selectedGradientStopIndex = selectedIdx;

        var modeChanged = AnyTargetDiffers(l => l.Mode != LightingMode.Gradient);
        var shouldActivate = IsTargetingAllLights
            ? (!IsAmbientActive || TargetLighting.Mode != LightingMode.Gradient)
            : (!_main.IsSyncing || modeChanged);
        if (shouldActivate)
        {
            SetActiveAmbientTab(LightingMode.Gradient);
        }

        MutateTargetLighting(
            differs: null,
            apply: editable =>
            {
                editable.GradientStops = [.. normalized];
                if (shouldActivate)
                {
                    editable.Mode = LightingMode.Gradient;
                }
            },
            notifySpecific: () =>
            {
                SyncFromSolidColor(normalized[selectedIdx].Color, solidKelvin: null, updateHsb);
                NotifyGradientPropertiesChanged();
                RefreshGradientPresetSelections();
                if (shouldActivate)
                {
                    OnPropertyChanged(nameof(IsSolidMode));
                    OnPropertyChanged(nameof(IsGradientMode));
                    OnPropertyChanged(nameof(IsSceneMode));
                    OnPropertyChanged(nameof(IsHardwareMode));
                    OnPropertyChanged(nameof(IsDeviceSceneMode));
                }
            },
            lightweightDrag: !shouldActivate,
            updateEngineImmediately: false,
            commitConfig: !shouldActivate);

        if (shouldActivate)
        {
            _ = EnsureAmbientRunningAsync(modeChanged);
        }
    }

    private Rgb GetSelectedGradientStopColor()
    {
        var stops = GetCachedGradientStops();
        var idx = Math.Clamp(_selectedGradientStopIndex, 0, stops.Count - 1);
        return stops[idx].Color;
    }

    private List<CoreGradientStop> GetCachedGradientStops()
    {
        var target = TargetLighting;
        if (_cachedGradientStops is not null &&
            ReferenceEquals(_cachedGradientTarget, target) &&
            RawStopsMatchCached(target.GradientStops, _cachedGradientStops))
        {
            return _cachedGradientStops;
        }

        _cachedGradientTarget = target;
        _cachedGradientStops = LightingSettings.NormalizeGradientStops(target.GradientStops);
        return _cachedGradientStops;
    }

    private static bool RawStopsMatchCached(List<CoreGradientStop>? raw, List<CoreGradientStop> cached)
    {
        if (raw is null || raw.Count == 0)
        {
            return cached.Count == 2 &&
                cached[0].Position == 0.0 && cached[0].Color == new Rgb(255, 107, 74) &&
                cached[1].Position == 1.0 && cached[1].Color == new Rgb(49, 46, 129);
        }

        if (raw.Count == 1)
        {
            var only = raw[0].Color;
            return cached.Count == 2 &&
                cached[0].Position == 0.0 && cached[0].Color == only &&
                cached[1].Position == 1.0 && cached[1].Color == only;
        }

        var count = Math.Min(raw.Count, LightingSettings.MaxGradientStops);
        if (cached.Count != count)
        {
            return false;
        }

        var prevPos = double.NegativeInfinity;
        for (var i = 0; i < count; i++)
        {
            var stop = raw[i];
            var pos = double.IsFinite(stop.Position) ? Math.Clamp(stop.Position, 0.0, 1.0) : (double)i / (count - 1);
            if (pos < prevPos || pos != cached[i].Position || stop.Color != cached[i].Color)
            {
                return false;
            }

            prevPos = pos;
        }

        return true;
    }

    private void RecordNotifiedGradientState(List<CoreGradientStop> stops)
    {
        _lastNotifiedGradientStops = stops;
        _lastNotifiedGradientStopIndex = stops.Count == 0 ? 0 : Math.Clamp(_selectedGradientStopIndex, 0, stops.Count - 1);
        _lastNotifiedCanAddGradientStop = stops.Count < LightingSettings.MaxGradientStops;
        _lastNotifiedCanRemoveGradientStop = stops.Count > LightingSettings.MinGradientStops;
    }

    private void NotifyGradientPropertiesChanged()
    {
        RecordNotifiedGradientState(GetCachedGradientStops());
        OnPropertyChanged(nameof(GradientStops));
        OnPropertyChanged(nameof(SelectedGradientStopIndex));
        OnPropertyChanged(nameof(CanAddGradientStop));
        OnPropertyChanged(nameof(CanRemoveGradientStop));
        AddGradientStopCommand.NotifyCanExecuteChanged();
        RemoveSelectedGradientStopCommand.NotifyCanExecuteChanged();
    }

    private void NotifyGradientPropertiesChangedIfNeeded()
    {
        var stops = GetCachedGradientStops();
        var selectedIndex = stops.Count == 0 ? 0 : Math.Clamp(_selectedGradientStopIndex, 0, stops.Count - 1);
        var canAdd = stops.Count < LightingSettings.MaxGradientStops;
        var canRemove = stops.Count > LightingSettings.MinGradientStops;

        if (ReferenceEquals(_lastNotifiedGradientStops, stops) &&
            _lastNotifiedGradientStopIndex == selectedIndex &&
            _lastNotifiedCanAddGradientStop == canAdd &&
            _lastNotifiedCanRemoveGradientStop == canRemove)
        {
            return;
        }

        NotifyGradientPropertiesChanged();
    }

    public void RefreshTargets()
    {
        var previousDevice = _selectedTarget.Device;
        var previousRoomKey = _selectedTarget.RoomKey;
        Targets.Clear();
        Targets.Add(_allLightsTarget);
        AmbientTargetOption? matching = null;
        foreach (var group in _main.RoomGroups)
        {
            if (group.IsUngrouped)
            {
                continue;
            }

            var option = new AmbientTargetOption(null, $"Room: {group.Name}", group.Key, group.Name);
            Targets.Add(option);
            if (previousRoomKey is not null && string.Equals(group.Key, previousRoomKey, StringComparison.OrdinalIgnoreCase))
            {
                matching = option;
            }
        }

        foreach (var device in _main.Devices)
        {
            var option = new AmbientTargetOption(device, device.Title);
            Targets.Add(option);
            if (ReferenceEquals(device, previousDevice))
            {
                matching = option;
            }
        }

        var next = matching ?? _allLightsTarget;
        if (!ReferenceEquals(_selectedTarget, next))
        {
            _selectedTarget = next;
            RefreshSelectedTargetDeviceIds();
            OnPropertyChanged(nameof(SelectedTarget));
            OnPropertyChanged(nameof(IsTargetingAllLights));
            OnPropertyChanged(nameof(HasIndividualTarget));
            NotifyOverridePropertiesChanged();
            SyncControlsFromTarget();
        }
        else
        {
            RefreshSelectedTargetDeviceIds();
            NotifyRoomStateChanged();
            NotifyEffectiveBrightnessChanged();
        }

        PruneOverrideUndoSnapshot();
    }

    public void ReloadFromConfig()
    {
        InvalidateHardwareRampStopsCache();
        _selectedTarget = _allLightsTarget;
        IsAmbientAllConfirmationOpen = false;
        RefreshTargets();
        OnPropertyChanged(nameof(SelectedTarget));
        OnPropertyChanged(nameof(IsTargetingAllLights));
        OnPropertyChanged(nameof(HasIndividualTarget));
        NotifyOverridePropertiesChanged();
        SyncControlsFromTarget();
        RefreshSelections();
    }

    public void OnDeviceModelChanged(DeviceViewModel device, DeviceChangeScope scope = DeviceChangeScope.All)
    {
        var matchesSelected = ReferenceEquals(_selectedTarget.Device, device)
            || (_selectedTarget.RoomKey is { } roomKey && string.Equals(MainViewModel.NormalizeRoomKey(device.Room), roomKey, StringComparison.OrdinalIgnoreCase));

        if ((scope & DeviceChangeScope.IdentityRoom) != 0)
        {
            var existing = Targets.FirstOrDefault(t => ReferenceEquals(t.Device, device));
            if (existing is not null && !string.Equals(existing.Label, device.Title, StringComparison.Ordinal))
            {
                RefreshTargets();
            }
            else
            {
                RefreshSelectedTargetDeviceIds();
                NotifyRoomStateChanged();
                NotifyEffectiveBrightnessChanged();
            }

            if (matchesSelected && (scope & DeviceChangeScope.LightingState) == 0)
            {
                NotifyState();
            }
        }

        if (matchesSelected)
        {
            NotifyEffectiveBrightnessChanged();
        }

        if ((scope & DeviceChangeScope.LightingState) != 0)
        {
            if (device.HasLightingOverride)
            {
                ClearOverrideUndoSnapshot();
            }

            if (matchesSelected)
            {
                SyncControlsFromTarget();
            }
            else
            {
                NotifyOverridePropertiesChanged();
            }
        }
    }

    public void NotifyState()
    {
        var targetMode = TargetLighting.Mode;
        if (_lastObservedTargetMode != targetMode)
        {
            _lastObservedTargetMode = targetMode;
            if (targetMode is LightingMode.SolidColor or LightingMode.Gradient or LightingMode.Scene or LightingMode.HardwareMetric or LightingMode.DeviceScene)
            {
                SetActiveAmbientTab(targetMode);
            }
        }

        if (IsAmbientAllConfirmationOpen && (!ShowAmbientAllButton || !HasAnyOverrides))
        {
            IsAmbientAllConfirmationOpen = false;
        }

        OnPropertyChanged(nameof(IsAmbientActive));
        OnPropertyChanged(nameof(AmbientPowerText));
        OnPropertyChanged(nameof(AmbientPowerToolTip));
        OnPropertyChanged(nameof(AmbientHeadline));
        OnPropertyChanged(nameof(IsSolidMode));
        OnPropertyChanged(nameof(IsGradientMode));
        OnPropertyChanged(nameof(IsSceneMode));
        OnPropertyChanged(nameof(IsHardwareMode));
        OnPropertyChanged(nameof(IsDeviceSceneMode));
        OnPropertyChanged(nameof(IsWhiteTemperatureActive));
        OnPropertyChanged(nameof(KelvinText));
        OnPropertyChanged(nameof(SpatialScenes));
        OnPropertyChanged(nameof(SpatialModeText));
        OnPropertyChanged(nameof(SceneDirectionDegrees));
        OnPropertyChanged(nameof(SceneDirectionText));
        OnPropertyChanged(nameof(ActiveSceneId));
        OnPropertyChanged(nameof(GradientSpatial));
        OnPropertyChanged(nameof(GradientSpatialModeText));
        OnPropertyChanged(nameof(GradientAngleDegrees));
        OnPropertyChanged(nameof(GradientAngleText));
        NotifyGradientPropertiesChangedIfNeeded();
        NotifyHardwarePropertiesChanged();
        NotifyDeviceScenePropertiesChanged();
        NotifyRoomStateChanged();
        NotifyOverridePropertiesChanged();
        NotifyEffectiveBrightnessChanged();
        RefreshSelections();
    }

    internal void NotifyEffectiveBrightnessChanged()
    {
        OnPropertyChanged(nameof(EffectiveBrightnessPercent));
        OnPropertyChanged(nameof(EffectiveBrightnessText));
        OnPropertyChanged(nameof(EffectiveBrightnessCompactText));
        OnPropertyChanged(nameof(HasEffectiveBrightnessText));
        OnPropertyChanged(nameof(EffectiveBrightnessToolTip));
    }

    private void NotifyRoomStateChanged()
    {
        OnPropertyChanged(nameof(IsSelectedRoomMixed));
        OnPropertyChanged(nameof(SelectedRoomMixedLabel));
        OnPropertyChanged(nameof(SelectedRoomMixedToolTip));
    }

    private void NotifyOverridePropertiesChanged()
    {
        OnPropertyChanged(nameof(SelectedTargetHasOverride));
        OnPropertyChanged(nameof(HasAnyOverrides));
        OnPropertyChanged(nameof(ShowResetAllOverrides));
        OnPropertyChanged(nameof(ResetAllOverridesText));
        OnPropertyChanged(nameof(KeptOverridesBadgeText));
        OnPropertyChanged(nameof(ShowAmbientAllButton));
        OnPropertyChanged(nameof(AmbientAllConfirmationText));
    }

    private void UpdatePreviewScopeLabel()
    {
        string? nextLabel;

        if (_selectedTarget.Device is { } device)
        {
            nextLabel = device.Title;
        }
        else if (_selectedTarget.IsRoom)
        {
            var roomDevices = GetSelectedRoomDevices();
            var roomName = _selectedTarget.RoomName ?? _selectedTarget.Label;
            nextLabel = roomDevices.Count > 0
                ? $"{roomName} · {roomDevices.Count} {(roomDevices.Count == 1 ? "light" : "lights")}"
                : roomName;
        }
        else
        {
            nextLabel = null;
        }

        if (!string.Equals(_previewScopeLabel, nextLabel, StringComparison.Ordinal))
        {
            _previewScopeLabel = nextLabel;
            OnPropertyChanged(nameof(PreviewScopeLabel));
        }
    }

    public void NotifyGlobalBrightnessChanged()
    {
        OnPropertyChanged(nameof(BrightnessPercent));
        NotifyEffectiveBrightnessChanged();
        NotifyRoomStateChanged();
        OnPropertyChanged(nameof(AmbientHeadline));
    }

    public void SyncFromGlobalLighting()
    {
        if (IsTargetingAllLights)
        {
            SyncControlsFromTarget();
        }
        else
        {
            OnPropertyChanged(nameof(BrightnessPercent));
            NotifyOverridePropertiesChanged();
            NotifyRoomStateChanged();
            NotifyEffectiveBrightnessChanged();
            OnPropertyChanged(nameof(IsAmbientActive));
            OnPropertyChanged(nameof(AmbientPowerText));
            OnPropertyChanged(nameof(AmbientPowerToolTip));
            OnPropertyChanged(nameof(AmbientHeadline));
            RefreshSelections();
        }
    }

    internal void SyncControlsFromTarget()
    {
        var target = TargetLighting;
        _lastObservedTargetMode = target.Mode;
        if (target.Mode is LightingMode.SolidColor or LightingMode.Gradient or LightingMode.Scene or LightingMode.HardwareMetric or LightingMode.DeviceScene)
        {
            SetActiveAmbientTab(target.Mode);
        }

        SyncColorControlsForActiveTab();
        OnPropertyChanged(nameof(BrightnessPercent));
        OnPropertyChanged(nameof(SceneSpeedPercent));
        OnPropertyChanged(nameof(SceneSpeedText));
        NotifyState();
    }

    private void SyncColorControlsForActiveTab()
    {
        var target = TargetLighting;
        if (_activeAmbientTab == LightingMode.Gradient)
        {
            var stops = GetCachedGradientStops();
            _selectedGradientStopIndex = Math.Clamp(_selectedGradientStopIndex, 0, stops.Count - 1);
            SyncFromSolidColor(stops[_selectedGradientStopIndex].Color);
        }
        else
        {
            SyncFromSolidColor(target.SolidColor, target.SolidKelvin);
        }
    }

    private async Task EnsureAmbientRunningAsync(bool notifySyncStateChanged = false)
    {
        _main.ConfigChanged();
        if (!_main.IsSyncing)
        {
            await _main.StartSyncAsync();
            NotifyState();
        }
        else
        {
            _main.Host.Engine.UpdateConfig(_main.BuildEngineConfigSnapshot());
            _main.RefreshLightingStatus();
            if (notifySyncStateChanged)
            {
                _main.NotifySyncStateChanged();
            }
        }
    }

    private void SetTab(LightingMode mode)
    {
        if (_activeAmbientTab == mode)
        {
            return;
        }

        SetActiveAmbientTab(mode);
        OnPropertyChanged(nameof(IsSolidMode));
        OnPropertyChanged(nameof(IsGradientMode));
        OnPropertyChanged(nameof(IsSceneMode));
        OnPropertyChanged(nameof(IsHardwareMode));
        OnPropertyChanged(nameof(IsDeviceSceneMode));
        SyncColorControlsForActiveTab();

        if (mode == LightingMode.DeviceScene)
        {
            NotifyDeviceScenePropertiesChanged();
            _ = EnsureDeviceScenesLoadedAsync(forceRefresh: false);
            NotifyState();
            return;
        }

        if (mode == LightingMode.HardwareMetric && !_main.Host.Telemetry.IsProbed)
        {
            // Sensors are only looked for once somebody needs them. Until they have answered nobody knows whether the
            // active one works, so the lights are switched when they do (see OnHardwareProbed).
            DeferHardwareActivation();
            NotifyState();
            return;
        }

        ActivateTab(mode);
    }

    private void ActivateTab(LightingMode mode)
    {
        // Opening Hardware without a working active sensor must never touch lights or create overrides.
        if (mode == LightingMode.HardwareMetric && !_main.Host.Telemetry.IsMetricSupported(ActiveHardwareMetric))
        {
            NotifyState();
            return;
        }

        if (IsTargetingAllLights)
        {
            if (_main.IsAmbientOnlyActive || (!_main.IsSyncing && TargetLighting.Mode is LightingMode.SolidColor or LightingMode.Gradient or LightingMode.Scene or LightingMode.HardwareMetric or LightingMode.DeviceScene))
            {
                _ = _main.SetLightingModeAsync(mode, startIfStopped: false, clearOverrides: false);
                return;
            }

            NotifyState();
            return;
        }

        if (IsAmbientActive || (!_main.IsSyncing && TargetLighting.Mode is LightingMode.SolidColor or LightingMode.Gradient or LightingMode.Scene or LightingMode.HardwareMetric or LightingMode.DeviceScene))
        {
            var (lightings, affectedDevices) = GetOrCreateEditableTargets();
            var modeChanged = lightings.Any(l => l.Mode != mode);
            foreach (var editable in lightings)
            {
                editable.Mode = mode;
            }

            NotifyAffectedDevices(affectedDevices);
            _main.Host.Engine.UpdateConfig(_main.BuildEngineConfigSnapshot());
            _main.RefreshLightingStatus();
            if (modeChanged && _main.IsSyncing)
            {
                _main.NotifySyncStateChanged();
            }

            _main.ConfigChanged();
        }

        NotifyState();
    }

    private void ApplyHsb()
    {
        var color = Rgb.FromHsv(_hue / 360.0, _saturation / 100.0, 1.0);
        if (_activeAmbientTab == LightingMode.Gradient)
        {
            SetSelectedGradientStopColor(color, updateHsb: false);
        }
        else
        {
            SetSolidColor(color, updateHsb: false);
        }
    }

    private void SetSolidColor(Rgb color, bool updateHsb = true, bool activate = true, int? solidKelvin = null)
    {
        var (lightings, affectedDevices) = GetOrCreateEditableTargets();
        foreach (var editable in lightings)
        {
            editable.SolidColor = color;
            editable.SolidKelvin = solidKelvin;
        }

        SyncFromSolidColor(color, solidKelvin, updateHsb);
        RefreshSwatchSelections();
        OnPropertyChanged(nameof(IsWhiteTemperatureActive));
        OnPropertyChanged(nameof(KelvinText));
        NotifyRoomStateChanged();
        OnPropertyChanged(nameof(AmbientHeadline));
        NotifyOverridePropertiesChanged();
        NotifyAffectedDevices(affectedDevices);
        var shouldActivate = activate && (IsTargetingAllLights
            ? (!IsAmbientActive || TargetLighting.Mode != LightingMode.SolidColor)
            : (!_main.IsSyncing || lightings.Any(l => l.Mode != LightingMode.SolidColor)));
        if (shouldActivate)
        {
            SetActiveAmbientTab(LightingMode.SolidColor);
            var modeChanged = lightings.Any(l => l.Mode != LightingMode.SolidColor);
            foreach (var editable in lightings)
            {
                editable.Mode = LightingMode.SolidColor;
            }

            NotifyAffectedDevices(affectedDevices);
            OnPropertyChanged(nameof(IsSolidMode));
            OnPropertyChanged(nameof(IsGradientMode));
            OnPropertyChanged(nameof(IsSceneMode));
            OnPropertyChanged(nameof(IsHardwareMode));
            OnPropertyChanged(nameof(IsDeviceSceneMode));
            _ = EnsureAmbientRunningAsync(modeChanged);
        }
        else
        {
            _main.ConfigChanged();
        }
    }

    private void SyncFromSolidColor(Rgb color, int? solidKelvin = null, bool updateHsb = true)
    {
        _updatingColor = true;
        try
        {
            if (updateHsb)
            {
                var (h, s) = ToHueSaturation(color);
                _hue = Math.Round(h, 1);
                _saturation = Math.Round(s, 1);
                OnPropertyChanged(nameof(Hue));
                OnPropertyChanged(nameof(SaturationPercent));
                UpdateHueBrushes();
            }

            if (solidKelvin is int k)
            {
                var clampedKelvin = Math.Clamp(k, LightingSettings.MinKelvin, LightingSettings.MaxKelvin);
                if ((int)Math.Round(_kelvin) != clampedKelvin)
                {
                    _kelvin = clampedKelvin;
                    OnPropertyChanged(nameof(Kelvin));
                    OnPropertyChanged(nameof(KelvinText));
                }

                UpdateKelvinThumbBrush(clampedKelvin);
            }

            _hexColor = color.ToHex();
            OnPropertyChanged(nameof(HexColor));
            IsHexColorInvalid = false;
            PreviewBrush = new ImmutableSolidColorBrush(Color.FromRgb(color.R, color.G, color.B));
        }
        finally
        {
            _updatingColor = false;
        }
    }

    private void UpdateKelvinThumbBrush(int kelvin)
    {
        var gains = ColorTemperature.ToRgbGains(kelvin);
        var rgb = Rgb.FromUnit(gains.X, gains.Y, gains.Z);
        var color = Color.FromRgb(rgb.R, rgb.G, rgb.B);
        if (_lastKelvinColor == color)
        {
            return;
        }

        _lastKelvinColor = color;
        KelvinThumbBrush = new ImmutableSolidColorBrush(color);
    }

    private void UpdateHueBrushes()
    {
        var pureHue = Rgb.FromHsv(_hue / 360.0, 1.0, 1.0);
        var hueColor = Color.FromRgb(pureHue.R, pureHue.G, pureHue.B);
        if (_lastHueColor == hueColor)
        {
            return;
        }

        _lastHueColor = hueColor;
        HueBrush = new ImmutableSolidColorBrush(hueColor);
        SaturationTrackBrush = new LinearGradientBrush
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

    private void RefreshSelections()
    {
        RefreshSwatchSelections();
        RefreshGradientPresetSelections();
        RefreshSceneSelections();
    }

    private void RefreshGradientPresetSelections()
    {
        var aggregateDevices = _selectedTarget.IsRoom
            ? GetActiveSelectedRoomDevices()
            : IsTargetingAllLights
                ? GetActiveAllLightsDevices()
                : null;
        if (aggregateDevices is { Count: > 1 })
        {
            var state = ComputeSelectedRoomState(aggregateDevices);
            if (state.IsMixed && !state.AllSameGradientStops)
            {
                foreach (var preset in GradientPresets)
                {
                    preset.IsSelected = false;
                }

                return;
            }
        }

        var stops = GetCachedGradientStops();
        foreach (var preset in GradientPresets)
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

    private void RefreshSwatchSelections()
    {
        var aggregateDevices = _selectedTarget.IsRoom
            ? GetActiveSelectedRoomDevices()
            : IsTargetingAllLights
                ? GetActiveAllLightsDevices()
                : null;
        if (aggregateDevices is { Count: > 1 })
        {
            var state = ComputeSelectedRoomState(aggregateDevices);
            if (state.IsMixed && !state.AllSameSolidColor)
            {
                foreach (var item in WhiteSwatches)
                {
                    item.IsSelected = false;
                }

                foreach (var item in ColorSwatches)
                {
                    item.IsSelected = false;
                }

                return;
            }
        }

        var solid = TargetLighting.SolidColor;
        var kelvin = TargetLighting.SolidKelvin;
        foreach (var item in WhiteSwatches)
        {
            item.IsSelected = kelvin is int activeKelvin
                ? item.Model.Kelvin == activeKelvin
                : item.Rgb == solid;
        }

        foreach (var item in ColorSwatches)
        {
            item.IsSelected = kelvin is null && item.Rgb == solid;
        }
    }

    private void RefreshSceneSelections()
    {
        var aggregateDevices = _selectedTarget.IsRoom
            ? GetActiveSelectedRoomDevices()
            : IsTargetingAllLights
                ? GetActiveAllLightsDevices()
                : null;
        if (aggregateDevices is { Count: > 1 })
        {
            var state = ComputeSelectedRoomState(aggregateDevices);
            if (state.IsMixed && !state.AllSameScene)
            {
                foreach (var scene in Scenes)
                {
                    scene.IsSelected = false;
                }

                return;
            }
        }

        var sceneId = LightingScenes.Find(TargetLighting.SceneId).Id;
        foreach (var scene in Scenes)
        {
            scene.IsSelected = string.Equals(scene.Id, sceneId, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static (double HueDegrees, double SaturationPercent) ToHueSaturation(Rgb color)
    {
        var r = color.R / 255.0;
        var g = color.G / 255.0;
        var b = color.B / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var delta = max - min;
        if (delta < 1e-6)
        {
            return (0, 0);
        }

        double hue;
        if (max == r)
        {
            hue = ((g - b) / delta) % 6.0;
        }
        else if (max == g)
        {
            hue = ((b - r) / delta) + 2.0;
        }
        else
        {
            hue = ((r - g) / delta) + 4.0;
        }

        hue *= 60.0;
        if (hue < 0)
        {
            hue += 360.0;
        }

        var sat = max > 0 ? (delta / max) * 100.0 : 0.0;
        return (hue, sat);
    }
}
