using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sparkie.Core.Color;
using Sparkie.Core.Lighting;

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
public sealed partial class AmbientPageViewModel : ObservableObject, IDisposable
{
    internal static readonly TimeSpan OverrideUndoWindow = TimeSpan.FromSeconds(10);

    private sealed record OverrideUndoSnapshot(
        LightingSettings GlobalLighting,
        Dictionary<string, LightingSettings?> DeviceOverrides,
        int ClearedCount);

    private readonly MainViewModel _main;
    private readonly AmbientTargetOption _allLightsTarget = new(null, "All lights");
    private readonly DispatcherTimer _overrideUndoTimer;
    private AmbientTargetOption _selectedTarget;
    private LightingMode _activeAmbientTab = LightingMode.SolidColor;
    private OverrideUndoSnapshot? _overrideUndoSnapshot;
    private double _hue;
    private double _saturation = 100;
    private double _kelvin = 4500;
    private string _hexColor = string.Empty;
    private Color? _lastHueColor;
    private Color? _lastKelvinColor;
    private bool _updatingColor;
    private bool _disposed;

    public AmbientPageViewModel(MainViewModel main)
    {
        _main = main;
        _selectedTarget = _allLightsTarget;
        OverrideUndoBannerText = string.Empty;
        _overrideUndoTimer = new DispatcherTimer { Interval = OverrideUndoWindow };
        _overrideUndoTimer.Tick += OnOverrideUndoTimerTick;
        PreviewBrush = Brushes.Transparent;
        HueBrush = Brushes.Red;
        SaturationTrackBrush = Brushes.Transparent;
        KelvinThumbBrush = Brushes.White;
        RefreshTargets();

        if (TargetLighting.Mode == LightingMode.Scene)
        {
            _activeAmbientTab = LightingMode.Scene;
        }

        WhiteSwatches = [.. LightingScenes.WhiteSwatches.Select(s => new LightingSwatchItemViewModel(s, SelectSwatch))];
        ColorSwatches = [.. LightingScenes.ColorSwatches.Select(s => new LightingSwatchItemViewModel(s, SelectSwatch))];
        Scenes = [.. LightingScenes.All.Select(s => new LightingSceneItemViewModel(s, SelectScene))];

        SyncFromSolidColor(TargetLighting.SolidColor, TargetLighting.SolidKelvin);
        UpdateKelvinThumbBrush((int)Math.Round(_kelvin));
        RefreshSelections();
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
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsTargetingAllLights));
            OnPropertyChanged(nameof(HasIndividualTarget));
            NotifyOverridePropertiesChanged();
            SyncControlsFromTarget();
        }
    }

    public bool IsTargetingAllLights => _selectedTarget.IsAllLights;

    public bool HasIndividualTarget => !_selectedTarget.IsAllLights;

    public bool SelectedTargetHasOverride => _selectedTarget.Device is { } device
        ? device.HasLightingOverride
        : _selectedTarget.IsRoom && GetSelectedRoomDevices().Any(d => d.HasLightingOverride);

    public bool HasAnyOverrides => _main.HasAnyLightingOverrides;

    public bool ShowResetAllOverrides => IsTargetingAllLights && HasAnyOverrides;

    public string ResetAllOverridesText => _main.LightingOverrideCount > 0
        ? $"Reset all ({_main.LightingOverrideCount})"
        : "Reset all";

    public bool ShowAmbientAllButton => IsTargetingAllLights && _main.IsMixedActive;

    [ObservableProperty]
    public partial bool IsAmbientAllConfirmationOpen { get; private set; }

    public string AmbientAllConfirmationText => _main.FormatOverrideClearMessage("Switching all lights to ambient");

    /// <summary>True while recently cleared per-light overrides can be restored from the inline undo banner.</summary>
    public bool HasOverrideUndo => _overrideUndoSnapshot is not null;

    [ObservableProperty]
    public partial string OverrideUndoBannerText { get; private set; }

    internal void SetOverrideUndoTimeoutForTesting(TimeSpan timeout) => _overrideUndoTimer.Interval = timeout;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _overrideUndoTimer.Stop();
        _overrideUndoTimer.Tick -= OnOverrideUndoTimerTick;
    }

    public ObservableCollection<LightingSwatchItemViewModel> WhiteSwatches { get; }

    public ObservableCollection<LightingSwatchItemViewModel> ColorSwatches { get; }

    public ObservableCollection<LightingSceneItemViewModel> Scenes { get; }

    private LightingSettings TargetLighting
    {
        get
        {
            if (_selectedTarget.Device is { } device)
            {
                return device.EffectiveLighting;
            }

            if (_selectedTarget.IsRoom)
            {
                var activeDevices = GetActiveSelectedRoomDevices();
                var fallbackDevices = activeDevices.Count > 0 ? activeDevices : GetSelectedRoomDevices();
                return (fallbackDevices.FirstOrDefault(d => d.HasLightingOverride) ?? fallbackDevices.FirstOrDefault())?.EffectiveLighting
                    ?? _main.Host.Config.Lighting;
            }

            return _main.Host.Config.Lighting;
        }
    }

    private bool IsDeviceInSelectedRoom(DeviceViewModel device) =>
        _selectedTarget.RoomKey is { } roomKey
        && string.Equals(MainViewModel.NormalizeRoomKey(device.Room), roomKey, StringComparison.OrdinalIgnoreCase);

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
        int sync = 0, solid = 0, scene = 0;
        foreach (var device in GetActiveSelectedRoomDevices())
        {
            switch (device.EffectiveLightingMode)
            {
                case LightingMode.SolidColor:
                    solid++;
                    break;
                case LightingMode.Scene:
                    scene++;
                    break;
                default:
                    sync++;
                    break;
            }
        }

        return new EffectiveLightingSummary(sync, solid, scene);
    }

    private (List<LightingSettings> Lightings, List<DeviceViewModel> Devices) GetOrCreateEditableTargets()
    {
        if (_selectedTarget.Device is { } device)
        {
            ClearOverrideUndo();
            device.Model.LightingOverride ??= _main.Host.Config.Lighting.Clone();
            return ([device.Model.LightingOverride], [device]);
        }

        if (_selectedTarget.IsRoom)
        {
            ClearOverrideUndo();
            var roomDevices = GetSelectedRoomDevices();
            var lightings = new List<LightingSettings>(roomDevices.Count);
            foreach (var roomDevice in roomDevices)
            {
                roomDevice.Model.LightingOverride ??= _main.Host.Config.Lighting.Clone();
                lightings.Add(roomDevice.Model.LightingOverride);
            }

            return (lightings, roomDevices);
        }

        return ([_main.Host.Config.Lighting], []);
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
                var summary = GetSelectedRoomSummary();
                if (summary.TotalCount == 0)
                {
                    return $"No enabled lights in {roomName}.";
                }

                return !_main.IsSyncing ? $"Turn ambient lighting on for {roomName}."
                    : summary.AmbientCount > 0 ? $"Switch {roomName} from ambient lighting back to live screen sync."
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

                if (summary.SolidColorCount > 0 && summary.SceneCount > 0)
                {
                    return $"{roomName}: {summary.SolidColorCount} solid, {summary.SceneCount} scene";
                }

                if (summary.ScreenSyncCount > 0)
                {
                    return $"{roomName}: Screen sync is running — pick a colour or scene to switch";
                }

                var roomTarget = TargetLighting;
                return roomTarget.Mode switch
                {
                    LightingMode.SolidColor => roomTarget.SolidKelvin is int roomKelvin
                        ? $"{roomName}: Showing white {roomKelvin}K at {BrightnessPercent:0}%"
                        : $"{roomName}: Showing solid colour {roomTarget.SolidColor.ToHex()} at {BrightnessPercent:0}%",
                    LightingMode.Scene => $"{roomName}: Playing {LightingScenes.Find(roomTarget.SceneId).Name} at {BrightnessPercent:0}%",
                    _ => $"{roomName}: Screen sync is running — pick a colour or scene to switch",
                };
            }

            if (!_main.IsSyncing)
            {
                return "Off — turn on to set a colour or scene";
            }

            var target = TargetLighting;
            var prefix = _selectedTarget.Device is { } device
                ? $"{device.Title}: "
                : string.Empty;
            return target.Mode switch
            {
                LightingMode.SolidColor => target.SolidKelvin is int kelvin
                    ? $"{prefix}Showing white {kelvin}K at {BrightnessPercent:0}%"
                    : $"{prefix}Showing solid colour {target.SolidColor.ToHex()} at {BrightnessPercent:0}%",
                LightingMode.Scene => $"{prefix}Playing {LightingScenes.Find(target.SceneId).Name} at {BrightnessPercent:0}%",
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
            if (Math.Abs(TargetLighting.Brightness - clamped) > 1e-6)
            {
                var (lightings, affectedDevices) = GetOrCreateEditableTargets();
                foreach (var editable in lightings)
                {
                    editable.Brightness = clamped;
                }

                OnPropertyChanged();
                NotifyEffectiveBrightnessChanged();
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

    public double EffectiveBrightnessPercent => _selectedTarget.Device is { } device
        ? Math.Round(TargetLighting.Brightness * device.Model.Brightness * 100, MidpointRounding.AwayFromZero)
        : BrightnessPercent;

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
                return FormatRoomEffectiveBrightness();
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
                return FormatRoomEffectiveBrightness();
            }

            return string.Empty;
        }
    }

    public bool HasEffectiveBrightnessText => !string.IsNullOrEmpty(EffectiveBrightnessText);

    private string FormatRoomEffectiveBrightness()
    {
        var activeDevices = GetActiveSelectedRoomDevices();
        if (activeDevices.Count == 0)
        {
            return string.Empty;
        }

        var minEffective = double.PositiveInfinity;
        var maxEffective = double.NegativeInfinity;
        foreach (var device in activeDevices)
        {
            var effective = Math.Round(device.EffectiveLighting.Brightness * device.Model.Brightness * 100, MidpointRounding.AwayFromZero);
            if (effective < minEffective)
            {
                minEffective = effective;
            }

            if (effective > maxEffective)
            {
                maxEffective = effective;
            }
        }

        return Math.Abs(minEffective - maxEffective) < 0.5
            ? $"Effective: {minEffective:0}%"
            : $"Effective: {minEffective:0}%-{maxEffective:0}%";
    }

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
            if (Math.Abs(TargetLighting.SceneSpeed - clamped) > 1e-6)
            {
                var (lightings, affectedDevices) = GetOrCreateEditableTargets();
                foreach (var editable in lightings)
                {
                    editable.SceneSpeed = clamped;
                }

                OnPropertyChanged();
                OnPropertyChanged(nameof(SceneSpeedText));
                NotifyOverridePropertiesChanged();
                NotifyAffectedDevices(affectedDevices);
                _main.ConfigChanged();
            }
        }
    }

    public string SceneSpeedText => $"{TargetLighting.SceneSpeed:0.0}×";

    public bool SpatialScenes
    {
        get => TargetLighting.SpatialScenes;
        set
        {
            if (TargetLighting.SpatialScenes != value)
            {
                var (lightings, affectedDevices) = GetOrCreateEditableTargets();
                foreach (var editable in lightings)
                {
                    editable.SpatialScenes = value;
                }

                OnPropertyChanged();
                OnPropertyChanged(nameof(SpatialModeText));
                NotifyOverridePropertiesChanged();
                NotifyAffectedDevices(affectedDevices);
                _main.ConfigChanged();
            }
        }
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

            var normalized = Math.Round(value) % 360.0;
            if (normalized < 0.0)
            {
                normalized += 360.0;
            }

            if (normalized >= 360.0)
            {
                normalized = 0.0;
            }

            if (Math.Abs(TargetLighting.SceneDirectionDegrees - normalized) > 1e-6)
            {
                var (lightings, affectedDevices) = GetOrCreateEditableTargets();
                foreach (var editable in lightings)
                {
                    editable.SceneDirectionDegrees = normalized;
                }

                OnPropertyChanged();
                OnPropertyChanged(nameof(SceneDirectionText));
                NotifyOverridePropertiesChanged();
                NotifyAffectedDevices(affectedDevices);
                _main.ConfigChanged();
            }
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

    public string KelvinText => $"{_kelvin:0}K";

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
                    SetSolidColor(parsed);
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
            _hexColor = TargetLighting.SolidColor.ToHex();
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
        var cleared = false;
        if (_selectedTarget.Device is { } device)
        {
            cleared = device.ClearLightingOverride(notify: false);
        }
        else if (_selectedTarget.IsRoom)
        {
            foreach (var roomDevice in GetSelectedRoomDevices())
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
            ClearOverrideUndo();
            _main.ConfigChanged();
            if (_main.IsSyncing)
            {
                _main.Host.Engine.UpdateConfig(_main.Host.Config.Clone());
            }

            _main.RefreshLightingStatus();
            SyncControlsFromTarget();
        }
    }

    [RelayCommand]
    private void ClearAllOverrides()
    {
        var snapshot = _main.HasAnyLightingOverrides ? CaptureOverrideUndoSnapshot() : null;
        if (_main.ClearAllLightingOverrides())
        {
            if (snapshot is not null)
            {
                var count = snapshot.ClearedCount;
                ShowOverrideUndo(snapshot, $"Cleared {count} custom {(count == 1 ? "override" : "overrides")}.");
            }

            SyncControlsFromTarget();
        }
    }

    [RelayCommand]
    private void UndoOverrideClear()
    {
        if (_overrideUndoSnapshot is not { } snapshot)
        {
            return;
        }

        ClearOverrideUndo();
        _main.Host.Config.Lighting = snapshot.GlobalLighting.Clone();
        foreach (var device in _main.Devices)
        {
            if (snapshot.DeviceOverrides.TryGetValue(device.Id, out var savedOverride) && savedOverride is not null)
            {
                device.SetLightingOverride(savedOverride.Clone(), notify: false);
            }
            else
            {
                device.ClearLightingOverride(notify: false);
            }
        }

        _main.ConfigChanged();
        if (_main.IsSyncing)
        {
            _main.Host.Engine.UpdateConfig(_main.Host.Config.Clone());
        }

        _main.RefreshLightingStatus();
        if (_main.IsSyncing)
        {
            _main.NotifySyncStateChanged();
        }

        SyncControlsFromTarget();
    }

    [RelayCommand]
    private void DismissOverrideUndo() => ClearOverrideUndo();

    private void OnOverrideUndoTimerTick(object? sender, EventArgs e) => ClearOverrideUndo();

    private OverrideUndoSnapshot CaptureOverrideUndoSnapshot()
    {
        var overrides = new Dictionary<string, LightingSettings?>(_main.Devices.Count, StringComparer.Ordinal);
        var count = 0;
        foreach (var device in _main.Devices)
        {
            var cloned = device.Model.LightingOverride?.Clone();
            overrides[device.Id] = cloned;
            if (cloned is not null)
            {
                count++;
            }
        }

        return new OverrideUndoSnapshot(_main.Host.Config.Lighting.Clone(), overrides, count);
    }

    private void ShowOverrideUndo(OverrideUndoSnapshot snapshot, string message)
    {
        if (_disposed)
        {
            return;
        }

        _overrideUndoSnapshot = snapshot;
        OverrideUndoBannerText = message;
        OnPropertyChanged(nameof(HasOverrideUndo));
        _overrideUndoTimer.Stop();
        _overrideUndoTimer.Start();
    }

    private void ClearOverrideUndo()
    {
        _overrideUndoTimer.Stop();
        var hadUndo = _overrideUndoSnapshot is not null;
        _overrideUndoSnapshot = null;
        OverrideUndoBannerText = string.Empty;
        if (hadUndo)
        {
            OnPropertyChanged(nameof(HasOverrideUndo));
        }
    }

    [RelayCommand]
    private Task RequestAmbientAllAsync()
    {
        if (_main.HasAnyLightingOverrides)
        {
            OnPropertyChanged(nameof(AmbientAllConfirmationText));
            IsAmbientAllConfirmationOpen = true;
            return Task.CompletedTask;
        }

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
        ClearOverrideUndo();
        await _main.SetLightingModeAsync(_activeAmbientTab, startIfStopped: true);
        NotifyState();
    }

    [RelayCommand]
    private async Task ToggleAmbientAsync()
    {
        if (_selectedTarget.Device is { } targetDevice)
        {
            if (_main.IsSyncing && targetDevice.IsAmbientEffective)
            {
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
                _main.Host.Engine.UpdateConfig(_main.Host.Config.Clone());
                _main.RefreshLightingStatus();
                SyncControlsFromTarget();
                return;
            }

            var (lightings, affectedDevices) = GetOrCreateEditableTargets();
            foreach (var editable in lightings)
            {
                editable.Mode = _activeAmbientTab;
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
                ClearOverrideUndo();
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
                _main.Host.Engine.UpdateConfig(_main.Host.Config.Clone());
                _main.RefreshLightingStatus();
                SyncControlsFromTarget();
                return;
            }

            var (lightings, affectedDevices) = GetOrCreateEditableTargets();
            foreach (var editable in lightings)
            {
                editable.Mode = _activeAmbientTab;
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

        await _main.SetLightingModeAsync(_activeAmbientTab, startIfStopped: true);
        NotifyState();
    }

    public void SelectSwatch(LightingSwatch swatch) => SelectSwatch(swatch.Color, swatch.Kelvin, swatch.Name);

    public void SelectSwatch(Rgb color) => SelectSwatch(color, kelvin: null, presetLabel: color.ToHex());

    private void SelectSwatch(Rgb color, int? kelvin, string? presetLabel)
    {
        _activeAmbientTab = LightingMode.SolidColor;
        var snapshot = IsTargetingAllLights && _main.HasAnyLightingOverrides
            ? CaptureOverrideUndoSnapshot()
            : null;
        var cleared = IsTargetingAllLights && _main.ClearAllLightingOverrides(notify: false);
        var (lightings, affectedDevices) = GetOrCreateEditableTargets();
        var modeChanged = cleared || lightings.Any(l => l.Mode != LightingMode.SolidColor);
        foreach (var editable in lightings)
        {
            editable.Mode = LightingMode.SolidColor;
        }

        SetSolidColor(color, activate: false, solidKelvin: kelvin);
        if (cleared && snapshot is not null)
        {
            var label = string.IsNullOrWhiteSpace(presetLabel) ? color.ToHex() : presetLabel;
            var count = snapshot.ClearedCount;
            ShowOverrideUndo(snapshot, $"Applied {label} to all lights and cleared {count} custom {(count == 1 ? "override" : "overrides")}.");
        }

        OnPropertyChanged(nameof(IsSolidMode));
        OnPropertyChanged(nameof(IsSceneMode));
        NotifyOverridePropertiesChanged();
        NotifyAffectedDevices(affectedDevices);
        _ = EnsureAmbientRunningAsync(modeChanged);
    }

    public void SelectScene(string sceneId)
    {
        _activeAmbientTab = LightingMode.Scene;
        var snapshot = IsTargetingAllLights && _main.HasAnyLightingOverrides
            ? CaptureOverrideUndoSnapshot()
            : null;
        var cleared = IsTargetingAllLights && _main.ClearAllLightingOverrides(notify: false);
        var (lightings, affectedDevices) = GetOrCreateEditableTargets();
        var modeChanged = cleared || lightings.Any(l => l.Mode != LightingMode.Scene);
        var scene = LightingScenes.Find(sceneId);
        var resolvedSceneId = scene.Id;
        foreach (var editable in lightings)
        {
            editable.Mode = LightingMode.Scene;
            editable.SceneId = resolvedSceneId;
        }

        if (cleared && snapshot is not null)
        {
            var count = snapshot.ClearedCount;
            ShowOverrideUndo(snapshot, $"Applied {scene.Name} to all lights and cleared {count} custom {(count == 1 ? "override" : "overrides")}.");
        }

        OnPropertyChanged(nameof(ActiveSceneId));
        OnPropertyChanged(nameof(IsSolidMode));
        OnPropertyChanged(nameof(IsSceneMode));
        NotifyOverridePropertiesChanged();
        NotifyAffectedDevices(affectedDevices);
        RefreshSelections();
        _ = EnsureAmbientRunningAsync(modeChanged);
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
            OnPropertyChanged(nameof(SelectedTarget));
            OnPropertyChanged(nameof(IsTargetingAllLights));
            OnPropertyChanged(nameof(HasIndividualTarget));
            NotifyOverridePropertiesChanged();
            SyncControlsFromTarget();
        }
    }

    public void OnDeviceModelChanged(DeviceViewModel device, DeviceChangeScope scope = DeviceChangeScope.All)
    {
        if ((scope & DeviceChangeScope.IdentityRoom) != 0)
        {
            var existing = Targets.FirstOrDefault(t => ReferenceEquals(t.Device, device));
            if (existing is not null && !string.Equals(existing.Label, device.Title, StringComparison.Ordinal))
            {
                RefreshTargets();
            }

            if (IsDeviceInSelectedRoom(device) && (scope & DeviceChangeScope.LightingState) == 0)
            {
                NotifyState();
            }
        }

        if (ReferenceEquals(_selectedTarget.Device, device) || IsDeviceInSelectedRoom(device))
        {
            NotifyEffectiveBrightnessChanged();
        }

        if ((scope & DeviceChangeScope.LightingState) != 0)
        {
            ClearOverrideUndo();
            var matchesSelected = ReferenceEquals(_selectedTarget.Device, device) || IsDeviceInSelectedRoom(device);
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
        if (TargetLighting.Mode is LightingMode.SolidColor or LightingMode.Scene)
        {
            _activeAmbientTab = TargetLighting.Mode;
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
        OnPropertyChanged(nameof(IsSceneMode));
        OnPropertyChanged(nameof(IsWhiteTemperatureActive));
        OnPropertyChanged(nameof(SpatialScenes));
        OnPropertyChanged(nameof(SpatialModeText));
        OnPropertyChanged(nameof(SceneDirectionDegrees));
        OnPropertyChanged(nameof(SceneDirectionText));
        OnPropertyChanged(nameof(ActiveSceneId));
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
    }

    private void NotifyOverridePropertiesChanged()
    {
        OnPropertyChanged(nameof(SelectedTargetHasOverride));
        OnPropertyChanged(nameof(HasAnyOverrides));
        OnPropertyChanged(nameof(ShowResetAllOverrides));
        OnPropertyChanged(nameof(ResetAllOverridesText));
        OnPropertyChanged(nameof(ShowAmbientAllButton));
        OnPropertyChanged(nameof(AmbientAllConfirmationText));
    }

    public void SyncFromGlobalLighting()
    {
        if (IsTargetingAllLights)
        {
            SyncControlsFromTarget();
        }
        else
        {
            NotifyOverridePropertiesChanged();
            OnPropertyChanged(nameof(IsAmbientActive));
            OnPropertyChanged(nameof(AmbientPowerText));
            OnPropertyChanged(nameof(AmbientPowerToolTip));
            OnPropertyChanged(nameof(AmbientHeadline));
        }
    }

    private void SyncControlsFromTarget()
    {
        var target = TargetLighting;
        if (target.Mode is LightingMode.SolidColor or LightingMode.Scene)
        {
            _activeAmbientTab = target.Mode;
        }

        SyncFromSolidColor(target.SolidColor, target.SolidKelvin);
        OnPropertyChanged(nameof(BrightnessPercent));
        OnPropertyChanged(nameof(SceneSpeedPercent));
        OnPropertyChanged(nameof(SceneSpeedText));
        NotifyState();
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
            _main.Host.Engine.UpdateConfig(_main.Host.Config.Clone());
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

        _activeAmbientTab = mode;
        OnPropertyChanged(nameof(IsSolidMode));
        OnPropertyChanged(nameof(IsSceneMode));

        if (IsTargetingAllLights)
        {
            if (_main.IsAmbientOnlyActive || (!_main.IsSyncing && TargetLighting.Mode is LightingMode.SolidColor or LightingMode.Scene))
            {
                _ = _main.SetLightingModeAsync(mode, startIfStopped: false);
                return;
            }

            NotifyState();
            return;
        }

        if (IsAmbientActive || (!_main.IsSyncing && TargetLighting.Mode is LightingMode.SolidColor or LightingMode.Scene))
        {
            var (lightings, affectedDevices) = GetOrCreateEditableTargets();
            var modeChanged = lightings.Any(l => l.Mode != mode);
            foreach (var editable in lightings)
            {
                editable.Mode = mode;
            }

            NotifyAffectedDevices(affectedDevices);
            _main.Host.Engine.UpdateConfig(_main.Host.Config.Clone());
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
        SetSolidColor(color, updateHsb: false);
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
        OnPropertyChanged(nameof(AmbientHeadline));
        NotifyOverridePropertiesChanged();
        NotifyAffectedDevices(affectedDevices);
        var shouldActivate = activate && (IsTargetingAllLights
            ? (!IsAmbientActive || TargetLighting.Mode != LightingMode.SolidColor)
            : (!_main.IsSyncing || lightings.Any(l => l.Mode != LightingMode.SolidColor)));
        if (shouldActivate)
        {
            _activeAmbientTab = LightingMode.SolidColor;
            var modeChanged = lightings.Any(l => l.Mode != LightingMode.SolidColor);
            foreach (var editable in lightings)
            {
                editable.Mode = LightingMode.SolidColor;
            }

            NotifyAffectedDevices(affectedDevices);
            OnPropertyChanged(nameof(IsSolidMode));
            OnPropertyChanged(nameof(IsSceneMode));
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
                new GradientStop(Color.FromRgb(0xF1, 0xF5, 0xF9), 0.0),
                new GradientStop(hueColor, 1.0),
            ],
        };
    }

    private void RefreshSelections()
    {
        RefreshSwatchSelections();
        RefreshSceneSelections();
    }

    private void RefreshSwatchSelections()
    {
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
