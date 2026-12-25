using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sparkie.Core.Color;
using Sparkie.Core.Lighting;

namespace Sparkie.App.ViewModels;

/// <summary>The quick controls that open from the tray icon: mode-preserving power, lighting mode switcher,
/// contextual controls (Part/All, swatches, or scenes), mode-aware brightness, each light's switch and a
/// downloaded update. Opening the main window and quitting are handed back to the app, which owns the window and the
/// full clean-up.</summary>
public sealed partial class TrayFlyoutViewModel : ObservableObject, IDisposable
{
    private readonly Action _openWindow;
    private readonly Action _quit;
    private bool _disposed;
    private bool _isActive = true;
    private bool _dirtyWhileInactive;

    public TrayFlyoutViewModel(MainViewModel main, Action openWindow, Action quit)
    {
        Main = main;
        _openWindow = openWindow;
        _quit = quit;

        QuickSwatches = BuildQuickSwatches(SelectGlobalSwatch);
        QuickScenes = [.. LightingScenes.All.Select(scene => new LightingSceneItemViewModel(scene, SelectGlobalScene))];
        RefreshSelections();

        Main.PropertyChanged += OnMainPropertyChanged;
        Main.SettingsPage.PropertyChanged += OnSettingsPropertyChanged;
        Main.AmbientPage.PropertyChanged += OnAmbientPropertyChanged;
    }

    internal int RefreshSelectionsCount { get; private set; }

    public void SetActive(bool active)
    {
        if (_disposed || _isActive == active)
        {
            return;
        }

        _isActive = active;
        if (active && _dirtyWhileInactive)
        {
            _dirtyWhileInactive = false;
            NotifyModeState();
        }
    }

    public MainViewModel Main { get; }

    /// <summary>Tray-owned quick white and colour swatches shown in Solid mode (always target global lighting).</summary>
    public IReadOnlyList<LightingSwatchItemViewModel> QuickSwatches { get; }

    /// <summary>Tray-owned scene presets shown in Scenes mode (always target global lighting).</summary>
    public IReadOnlyList<LightingSceneItemViewModel> QuickScenes { get; }

    /// <summary>Raised before the flyout hands off to the app, so the window can hide itself first.</summary>
    public event Action? CloseRequested;

    public bool IsMixedMode => Main.EffectiveLightingSummary.IsMixed;

    public string MixedModeSummaryText
    {
        get
        {
            var summary = Main.EffectiveLightingSummary;
            var parts = new List<string>(3);
            if (summary.ScreenSyncCount > 0)
            {
                parts.Add($"{summary.ScreenSyncCount} on Live sync");
            }

            if (summary.SolidColorCount > 0)
            {
                parts.Add($"{summary.SolidColorCount} on Solid");
            }

            if (summary.GradientCount > 0)
            {
                parts.Add($"{summary.GradientCount} on Gradient");
            }

            if (summary.SceneCount > 0)
            {
                parts.Add($"{summary.SceneCount} on Scenes");
            }

            return string.Join(" · ", parts);
        }
    }

    public bool IsScreenSyncMode
    {
        get => Main.EffectiveLightingSummary.IsUniformScreenSync;
        set
        {
            if (value)
            {
                SetLightingMode(LightingMode.ScreenSync);
            }
        }
    }

    public bool IsSolidColorMode
    {
        get => Main.EffectiveLightingSummary.IsUniformSolidColor;
        set
        {
            if (value)
            {
                SetLightingMode(LightingMode.SolidColor);
            }
        }
    }

    public bool IsSceneMode
    {
        get => Main.EffectiveLightingSummary.IsUniformScene;
        set
        {
            if (value)
            {
                SetLightingMode(LightingMode.Scene);
            }
        }
    }

    /// <summary>Mode-aware power button label: "Sync on/off", "Ambient on/off", or "Mixed on/off" derived from effective light modes.</summary>
    public string PowerButtonText => IsMixedMode
        ? (Main.IsSyncing ? "Mixed on" : "Mixed off")
        : IsScreenSyncMode
            ? (Main.IsSyncing ? "Sync on" : "Sync off")
            : (Main.IsSyncing ? "Ambient on" : "Ambient off");

    public string PowerButtonToolTip => IsMixedMode
        ? "Turn mixed lighting on or off. When it is off your lights go back to normal."
        : IsScreenSyncMode
            ? "Turn screen sync on or off. When it is off your lights go back to normal."
            : "Turn ambient lighting on or off. When it is off your lights go back to normal.";

    private bool UsesScreenSyncBrightness => Main.EffectiveLightingSummary.ScreenSyncCount > 0;

    /// <summary>True when enabled lights combine screen sync and ambient modes, requiring separate brightness sliders.</summary>
    public bool ShowDualBrightnessSliders => Main.EffectiveLightingSummary is { ScreenSyncCount: > 0, AmbientCount: > 0 };

    public string BrightnessLabel => ShowDualBrightnessSliders
        ? "Live sync brightness"
        : IsMixedMode && !UsesScreenSyncBrightness
            ? "Ambient brightness"
            : "Brightness";

    /// <summary>Mode-aware primary brightness: edits ColorSettings.Brightness when screen sync lights are active and global LightingSettings.Brightness in ambient-only modes.</summary>
    public double BrightnessPercent
    {
        get => UsesScreenSyncBrightness
            ? Main.SettingsPage.BrightnessPercent
            : AmbientBrightnessPercent;
        set
        {
            if (!double.IsFinite(value))
            {
                return;
            }

            if (UsesScreenSyncBrightness)
            {
                Main.SettingsPage.BrightnessPercent = value;
                return;
            }

            AmbientBrightnessPercent = value;
        }
    }

    /// <summary>Global ambient brightness (LightingSettings.Brightness). Persists changes without auto-starting when stopped.</summary>
    public double AmbientBrightnessPercent
    {
        get => Math.Round(Main.Host.Config.Lighting.Brightness * 100);
        set
        {
            if (!double.IsFinite(value))
            {
                return;
            }

            var clamped = Math.Clamp(Math.Round(value) / 100.0, LightingSettings.MinBrightness, LightingSettings.MaxBrightness);
            if (Math.Abs(Main.Host.Config.Lighting.Brightness - clamped) > 1e-6)
            {
                Main.Host.Config.Lighting.Brightness = clamped;
                OnPropertyChanged();
                if (!UsesScreenSyncBrightness)
                {
                    OnPropertyChanged(nameof(BrightnessPercent));
                }

                Main.AmbientPage.SyncFromGlobalLighting();
                Main.ConfigChanged();
                if (Main.IsSyncing)
                {
                    Main.Host.Engine.UpdateConfig(Main.Host.Config.Clone());
                }
            }
        }
    }

    public string BrightnessToolTip => UsesScreenSyncBrightness
        ? "How bright the synced colours are"
        : "How bright the ambient lighting is";

    /// <summary>Turns lighting off or back on while preserving the current <see cref="LightingMode"/> and per-light overrides.</summary>
    [RelayCommand]
    private Task TogglePowerAsync()
    {
        if (Main.IsSyncing)
        {
            return Main.StopSyncAsync();
        }

        return Main.StartSyncAsync();
    }

    /// <summary>Stops active lighting if running and sends hardware power-off to all configured lights.</summary>
    [RelayCommand]
    private Task PowerOffAllLightsAsync() => Main.PowerOffAllLightsAsync();

    [RelayCommand]
    private void ResetAllOverrides()
    {
        if (Main.ClearAllLightingOverrides())
        {
            Main.AmbientPage.SyncFromGlobalLighting();
        }
    }

    [RelayCommand]
    private void OpenSparkie()
    {
        CloseRequested?.Invoke();
        _openWindow();
    }

    /// <summary>Hides the flyout and opens the main window directly on the requested Ambient tab (defaults to Scenes).</summary>
    [RelayCommand]
    private void OpenAmbient(LightingMode? mode = null)
    {
        if (mode == LightingMode.SolidColor)
        {
            Main.AmbientPage.IsSolidMode = true;
        }
        else
        {
            Main.AmbientPage.IsSceneMode = true;
        }

        Main.CurrentPage = AppPage.Ambient;
        CloseRequested?.Invoke();
        _openWindow();
    }

    /// <summary>Installs the downloaded update: Sparkie closes and opens again as the new version.</summary>
    [RelayCommand]
    private void RestartAndUpdate() => Main.InstallUpdateCommand.Execute(null);

    [RelayCommand]
    private void Quit()
    {
        CloseRequested?.Invoke();
        _quit();
    }

    private void SetLightingMode(LightingMode mode) =>
        _ = Main.SetLightingModeAsync(mode, startIfStopped: false);

    private void SelectGlobalSwatch(LightingSwatch swatch)
    {
        var cleared = Main.ClearAllLightingOverrides(notify: false);
        var lighting = Main.Host.Config.Lighting;
        var modeChanged = cleared || lighting.Mode != LightingMode.SolidColor;
        lighting.Mode = LightingMode.SolidColor;
        lighting.SolidColor = swatch.Color;
        lighting.SolidKelvin = swatch.Kelvin;
        ApplyGlobalAmbientEdit(modeChanged);
    }

    private void SelectGlobalScene(string sceneId)
    {
        var cleared = Main.ClearAllLightingOverrides(notify: false);
        var lighting = Main.Host.Config.Lighting;
        var modeChanged = cleared || lighting.Mode != LightingMode.Scene;
        lighting.Mode = LightingMode.Scene;
        lighting.SceneId = LightingScenes.Find(sceneId).Id;
        ApplyGlobalAmbientEdit(modeChanged);
    }

    private void ApplyGlobalAmbientEdit(bool modeChanged)
    {
        Main.ConfigChanged();
        if (!Main.IsSyncing)
        {
            _ = Main.StartSyncAsync();
        }
        else
        {
            Main.Host.Engine.UpdateConfig(Main.Host.Config.Clone());
            Main.RefreshLightingStatus();
            if (modeChanged)
            {
                Main.NotifySyncStateChanged();
            }
        }

        Main.AmbientPage.SyncFromGlobalLighting();
        NotifyModeState();
    }

    private void OnMainPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_isActive)
        {
            _dirtyWhileInactive = true;
            return;
        }

        if (string.IsNullOrEmpty(e.PropertyName)
            || e.PropertyName is nameof(MainViewModel.IsSyncing)
                or nameof(MainViewModel.LightingMode)
                or nameof(MainViewModel.EffectiveLightingSummary)
                or nameof(MainViewModel.IsMixedMode)
                or nameof(MainViewModel.IsScreenSyncActive)
                or nameof(MainViewModel.IsAmbientActive))
        {
            NotifyModeState();
        }
        else if (e.PropertyName == nameof(MainViewModel.ActiveBrightnessPercent))
        {
            OnPropertyChanged(nameof(BrightnessPercent));
            OnPropertyChanged(nameof(AmbientBrightnessPercent));
        }
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_isActive)
        {
            _dirtyWhileInactive = true;
            return;
        }

        if ((string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(SettingsPageViewModel.BrightnessPercent))
            && UsesScreenSyncBrightness)
        {
            OnPropertyChanged(nameof(BrightnessPercent));
        }
    }

    private void OnAmbientPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_isActive)
        {
            _dirtyWhileInactive = true;
            return;
        }

        var propertyName = e.PropertyName;
        if (string.IsNullOrEmpty(propertyName) || propertyName == nameof(AmbientPageViewModel.BrightnessPercent))
        {
            OnPropertyChanged(nameof(AmbientBrightnessPercent));
            if (!UsesScreenSyncBrightness)
            {
                OnPropertyChanged(nameof(BrightnessPercent));
            }
        }

        if (string.IsNullOrEmpty(propertyName)
            || propertyName is nameof(AmbientPageViewModel.ActiveSceneId)
                or nameof(AmbientPageViewModel.IsSolidMode)
                or nameof(AmbientPageViewModel.IsSceneMode)
                or nameof(AmbientPageViewModel.HexColor)
                or nameof(AmbientPageViewModel.KelvinText))
        {
            RefreshSelections();
        }
    }

    private void NotifyModeState()
    {
        OnPropertyChanged(nameof(IsMixedMode));
        OnPropertyChanged(nameof(MixedModeSummaryText));
        OnPropertyChanged(nameof(IsScreenSyncMode));
        OnPropertyChanged(nameof(IsSolidColorMode));
        OnPropertyChanged(nameof(IsSceneMode));
        OnPropertyChanged(nameof(PowerButtonText));
        OnPropertyChanged(nameof(PowerButtonToolTip));
        OnPropertyChanged(nameof(ShowDualBrightnessSliders));
        OnPropertyChanged(nameof(BrightnessLabel));
        OnPropertyChanged(nameof(BrightnessPercent));
        OnPropertyChanged(nameof(AmbientBrightnessPercent));
        OnPropertyChanged(nameof(BrightnessToolTip));
        RefreshSelections();
    }

    internal void RefreshSelections()
    {
        RefreshSelectionsCount++;

        var summary = Main.EffectiveLightingSummary;
        var devices = Main.Devices;

        var solidColor = Main.Host.Config.Lighting.SolidColor;
        var solidKelvin = Main.Host.Config.Lighting.SolidKelvin;
        if (summary.IsUniformSolidColor)
        {
            var foundActive = false;
            var allMatch = true;
            Rgb firstSolid = default;
            int? firstKelvin = null;

            for (var i = 0; i < devices.Count; i++)
            {
                var d = devices[i];
                if (!d.Enabled || string.IsNullOrWhiteSpace(d.Address))
                {
                    continue;
                }

                var effective = d.EffectiveLighting;
                if (!foundActive)
                {
                    foundActive = true;
                    firstSolid = effective.SolidColor;
                    firstKelvin = effective.SolidKelvin;
                }
                else if (effective.SolidColor != firstSolid || effective.SolidKelvin != firstKelvin)
                {
                    allMatch = false;
                    break;
                }
            }

            if (foundActive && allMatch)
            {
                solidColor = firstSolid;
                solidKelvin = firstKelvin;
            }
        }

        for (var i = 0; i < QuickSwatches.Count; i++)
        {
            var swatch = QuickSwatches[i];
            swatch.IsSelected = solidKelvin is int kelvin
                ? swatch.Kelvin == kelvin
                : swatch.Rgb == solidColor;
        }

        if (summary.IsUniformScene)
        {
            var sceneId = LightingScenes.Find(Main.Host.Config.Lighting.SceneId).Id;
            var foundActive = false;
            var allMatch = true;
            string? firstScene = null;

            for (var i = 0; i < devices.Count; i++)
            {
                var d = devices[i];
                if (!d.Enabled || string.IsNullOrWhiteSpace(d.Address))
                {
                    continue;
                }

                var deviceScene = LightingScenes.Find(d.EffectiveLighting.SceneId).Id;
                if (!foundActive)
                {
                    foundActive = true;
                    firstScene = deviceScene;
                }
                else if (!string.Equals(deviceScene, firstScene, StringComparison.OrdinalIgnoreCase))
                {
                    allMatch = false;
                    break;
                }
            }

            if (foundActive && allMatch && firstScene is not null)
            {
                sceneId = firstScene;
            }

            for (var i = 0; i < QuickScenes.Count; i++)
            {
                var scene = QuickScenes[i];
                scene.IsSelected = string.Equals(scene.Id, sceneId, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Main.PropertyChanged -= OnMainPropertyChanged;
        Main.SettingsPage.PropertyChanged -= OnSettingsPropertyChanged;
        Main.AmbientPage.PropertyChanged -= OnAmbientPropertyChanged;
    }

    private static List<LightingSwatchItemViewModel> BuildQuickSwatches(Action<LightingSwatch> select)
    {
        var result = new List<LightingSwatchItemViewModel>(8);
        AddIfPresent(LightingScenes.WhiteSwatches, "Warm White");
        AddIfPresent(LightingScenes.WhiteSwatches, "Soft White");
        AddIfPresent(LightingScenes.WhiteSwatches, "Daylight");
        AddIfPresent(LightingScenes.ColorSwatches, "Coral");
        AddIfPresent(LightingScenes.ColorSwatches, "Amber");
        AddIfPresent(LightingScenes.ColorSwatches, "Emerald");
        AddIfPresent(LightingScenes.ColorSwatches, "Ocean");
        AddIfPresent(LightingScenes.ColorSwatches, "Violet");
        return result;

        void AddIfPresent(IEnumerable<LightingSwatch> source, string name)
        {
            var match = source.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                result.Add(new LightingSwatchItemViewModel(match, select));
            }
        }
    }
}
