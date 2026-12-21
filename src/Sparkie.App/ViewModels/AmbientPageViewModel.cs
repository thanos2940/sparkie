using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sparkie.Core.Color;
using Sparkie.Core.Lighting;

namespace Sparkie.App.ViewModels;

public sealed class LightingSwatchItemViewModel : ObservableObject
{
    private bool _isSelected;

    public LightingSwatchItemViewModel(LightingSwatch model, Action<Rgb> select)
    {
        Model = model;
        Brush = new ImmutableSolidColorBrush(Color.FromRgb(model.Color.R, model.Color.G, model.Color.B));
        SelectCommand = new RelayCommand(() => select(model.Color));
    }

    public LightingSwatch Model { get; }

    public string Name => Model.Name;

    public string? Subtitle => Model.Subtitle;

    public bool HasSubtitle => !string.IsNullOrEmpty(Model.Subtitle);

    public Rgb Rgb => Model.Color;

    public IBrush Brush { get; }

    public IRelayCommand SelectCommand { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed class LightingSceneItemViewModel : ObservableObject
{
    private bool _isSelected;

    public LightingSceneItemViewModel(LightingScene model, Action<string> select)
    {
        Model = model;
        SelectCommand = new RelayCommand(() => select(model.Id));
    }

    public LightingScene Model { get; }

    public string Id => Model.Id;

    public string Name => Model.Name;

    public string Category => Model.Category;

    public string Description => Model.Description;

    public IReadOnlyList<Rgb> PreviewColors => Model.PreviewColors;

    public IRelayCommand SelectCommand { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

/// <summary>Generic lighting page: solid colour, white temperature, brightness, and animated scenes.</summary>
public sealed partial class AmbientPageViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private LightingMode _activeAmbientTab = LightingMode.SolidColor;
    private double _hue;
    private double _saturation = 100;
    private string _hexColor = string.Empty;
    private bool _isHexColorInvalid;
    private IBrush _previewBrush = Brushes.Transparent;
    private IBrush _hueBrush = Brushes.Red;
    private IBrush _saturationTrackBrush = Brushes.Transparent;
    private Color? _lastHueColor;
    private bool _updatingColor;

    public AmbientPageViewModel(MainViewModel main)
    {
        _main = main;
        if (Lighting.Mode == LightingMode.Scene)
        {
            _activeAmbientTab = LightingMode.Scene;
        }

        WhiteSwatches = [.. LightingScenes.WhiteSwatches.Select(s => new LightingSwatchItemViewModel(s, SelectSwatch))];
        ColorSwatches = [.. LightingScenes.ColorSwatches.Select(s => new LightingSwatchItemViewModel(s, SelectSwatch))];
        Scenes = [.. LightingScenes.All.Select(s => new LightingSceneItemViewModel(s, SelectScene))];

        SyncFromSolidColor(Lighting.SolidColor);
        RefreshSelections();
    }

    public MainViewModel Main => _main;

    public ObservableCollection<LightingSwatchItemViewModel> WhiteSwatches { get; }

    public ObservableCollection<LightingSwatchItemViewModel> ColorSwatches { get; }

    public ObservableCollection<LightingSceneItemViewModel> Scenes { get; }

    private LightingSettings Lighting => _main.Host.Config.Lighting;

    public bool IsAmbientActive => _main.IsAmbientActive;

    public string AmbientPowerText => IsAmbientActive ? "Ambient on"
        : _main.IsScreenSyncActive ? "Switch to ambient"
        : "Ambient off";

    public string AmbientHeadline
    {
        get
        {
            if (!_main.IsSyncing)
            {
                return "Off — turn on to set a colour or scene";
            }

            return Lighting.Mode switch
            {
                LightingMode.SolidColor => $"Showing solid colour {Lighting.SolidColor.ToHex()} at {BrightnessPercent:0}%",
                LightingMode.Scene => $"Playing {LightingScenes.Find(Lighting.SceneId).Name} at {BrightnessPercent:0}%",
                _ => "Screen sync is running — pick a colour or scene to switch",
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
        get => Math.Round(Lighting.Brightness * 100);
        set
        {
            if (!double.IsFinite(value) || _updatingColor)
            {
                return;
            }

            var clamped = Math.Clamp(Math.Round(value) / 100.0, LightingSettings.MinBrightness, LightingSettings.MaxBrightness);
            if (Math.Abs(Lighting.Brightness - clamped) > 1e-6)
            {
                Lighting.Brightness = clamped;
                OnPropertyChanged();
                OnPropertyChanged(nameof(AmbientHeadline));
                if (!IsAmbientActive && !_main.IsScreenSyncActive)
                {
                    Lighting.Mode = _activeAmbientTab;
                    _ = EnsureAmbientRunningAsync();
                }
                else
                {
                    _main.ConfigChanged();
                }
            }
        }
    }

    public double SceneSpeedPercent
    {
        get => Math.Round(Lighting.SceneSpeed * 100);
        set
        {
            if (!double.IsFinite(value))
            {
                return;
            }

            var clamped = Math.Clamp(Math.Round(value) / 100.0, LightingSettings.MinSceneSpeed, LightingSettings.MaxSceneSpeed);
            if (Math.Abs(Lighting.SceneSpeed - clamped) > 1e-6)
            {
                Lighting.SceneSpeed = clamped;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SceneSpeedText));
                _main.ConfigChanged();
            }
        }
    }

    public string SceneSpeedText => $"{Lighting.SceneSpeed:0.0}×";

    public bool SpatialScenes
    {
        get => Lighting.SpatialScenes;
        set
        {
            if (Lighting.SpatialScenes != value)
            {
                Lighting.SpatialScenes = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SpatialModeText));
                _main.ConfigChanged();
            }
        }
    }

    public string SpatialModeText => Lighting.SpatialScenes ? "Room sync" : "Per device";

    public double SceneDirectionDegrees
    {
        get => Math.Round(Lighting.SceneDirectionDegrees);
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

            if (Math.Abs(Lighting.SceneDirectionDegrees - normalized) > 1e-6)
            {
                Lighting.SceneDirectionDegrees = normalized;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SceneDirectionText));
                _main.ConfigChanged();
            }
        }
    }

    public string SceneDirectionText
    {
        get
        {
            var deg = Math.Round(Lighting.SceneDirectionDegrees) % 360;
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
                    SetSolidColor(parsed, activate: true);
                }
                else
                {
                    IsHexColorInvalid = true;
                }
            }
        }
    }

    public bool IsHexColorInvalid
    {
        get => _isHexColorInvalid;
        private set
        {
            if (SetProperty(ref _isHexColorInvalid, value))
            {
                OnPropertyChanged(nameof(HexColorHint));
            }
        }
    }

    public string HexColorHint => _isHexColorInvalid
        ? "Invalid hex — use #RRGGBB"
        : "Use 6-digit hex, e.g. #FFA85C";

    public IBrush PreviewBrush
    {
        get => _previewBrush;
        private set => SetProperty(ref _previewBrush, value);
    }

    public IBrush HueBrush
    {
        get => _hueBrush;
        private set => SetProperty(ref _hueBrush, value);
    }

    public IBrush SaturationTrackBrush
    {
        get => _saturationTrackBrush;
        private set => SetProperty(ref _saturationTrackBrush, value);
    }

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
            _hexColor = Lighting.SolidColor.ToHex();
            OnPropertyChanged(nameof(HexColor));
            IsHexColorInvalid = false;
        }
        finally
        {
            _updatingColor = false;
        }
    }

    [RelayCommand]
    private async Task ToggleAmbientAsync()
    {
        if (IsAmbientActive)
        {
            await _main.StopSyncAsync();
            NotifyState();
            return;
        }

        Lighting.Mode = _activeAmbientTab;
        _main.ConfigChanged();
        if (!_main.IsSyncing)
        {
            await _main.StartSyncAsync();
        }
        else
        {
            _main.Host.Engine.UpdateConfig(_main.Host.Config.Clone());
            _main.RefreshLightingStatus();
        }

        NotifyState();
    }

    public void SelectSwatch(Rgb color)
    {
        _activeAmbientTab = LightingMode.SolidColor;
        Lighting.Mode = LightingMode.SolidColor;
        SetSolidColor(color, activate: false);
        OnPropertyChanged(nameof(IsSolidMode));
        OnPropertyChanged(nameof(IsSceneMode));
        _ = EnsureAmbientRunningAsync();
    }

    public void SelectScene(string sceneId)
    {
        _activeAmbientTab = LightingMode.Scene;
        Lighting.Mode = LightingMode.Scene;
        Lighting.SceneId = LightingScenes.Find(sceneId).Id;
        OnPropertyChanged(nameof(IsSolidMode));
        OnPropertyChanged(nameof(IsSceneMode));
        RefreshSceneSelections();
        _ = EnsureAmbientRunningAsync();
    }

    public void NotifyState()
    {
        if (IsAmbientActive && Lighting.Mode is LightingMode.SolidColor or LightingMode.Scene)
        {
            _activeAmbientTab = Lighting.Mode;
        }

        OnPropertyChanged(nameof(IsAmbientActive));
        OnPropertyChanged(nameof(AmbientPowerText));
        OnPropertyChanged(nameof(AmbientHeadline));
        OnPropertyChanged(nameof(IsSolidMode));
        OnPropertyChanged(nameof(IsSceneMode));
        OnPropertyChanged(nameof(SpatialScenes));
        OnPropertyChanged(nameof(SpatialModeText));
        OnPropertyChanged(nameof(SceneDirectionDegrees));
        OnPropertyChanged(nameof(SceneDirectionText));
        RefreshSelections();
    }

    private async Task EnsureAmbientRunningAsync()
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

        if (IsAmbientActive)
        {
            Lighting.Mode = mode;
            _main.Host.Engine.UpdateConfig(_main.Host.Config.Clone());
            _main.RefreshLightingStatus();
            _main.ConfigChanged();
        }

        NotifyState();
    }

    private void ApplyHsb()
    {
        var color = Rgb.FromHsv(_hue / 360.0, _saturation / 100.0, 1.0);
        SetSolidColor(color, activate: true, updateHsb: false);
    }

    private void SetSolidColor(Rgb color, bool activate, bool updateHsb = true)
    {
        Lighting.SolidColor = color;
        SyncFromSolidColor(color, updateHsb);
        RefreshSwatchSelections();
        OnPropertyChanged(nameof(AmbientHeadline));
        if (activate && !_main.IsScreenSyncActive && (!IsAmbientActive || Lighting.Mode != LightingMode.SolidColor))
        {
            var tabChanged = _activeAmbientTab != LightingMode.SolidColor;
            _activeAmbientTab = LightingMode.SolidColor;
            Lighting.Mode = LightingMode.SolidColor;
            if (tabChanged)
            {
                OnPropertyChanged(nameof(IsSolidMode));
                OnPropertyChanged(nameof(IsSceneMode));
            }

            _ = EnsureAmbientRunningAsync();
        }
        else
        {
            _main.ConfigChanged();
        }
    }

    private void SyncFromSolidColor(Rgb color, bool updateHsb = true)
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
        var solid = Lighting.SolidColor;
        foreach (var item in WhiteSwatches)
        {
            item.IsSelected = item.Rgb == solid;
        }

        foreach (var item in ColorSwatches)
        {
            item.IsSelected = item.Rgb == solid;
        }
    }

    private void RefreshSceneSelections()
    {
        var sceneId = LightingScenes.Find(Lighting.SceneId).Id;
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
