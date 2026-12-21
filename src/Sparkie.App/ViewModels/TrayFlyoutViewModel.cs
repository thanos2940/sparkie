using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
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
    private IReadOnlyList<LightingSceneItemViewModel> _quickScenes;
    private bool _disposed;

    public TrayFlyoutViewModel(MainViewModel main, Action openWindow, Action quit)
    {
        Main = main;
        _openWindow = openWindow;
        _quit = quit;

        QuickSwatches = BuildQuickSwatches(main.AmbientPage);
        _quickScenes = [.. main.AmbientPage.Scenes];

        Main.PropertyChanged += OnMainPropertyChanged;
        Main.SettingsPage.PropertyChanged += OnSettingsPropertyChanged;
        Main.AmbientPage.PropertyChanged += OnAmbientPropertyChanged;
    }

    public MainViewModel Main { get; }

    /// <summary>Curated quick white and colour swatches shown in Solid mode.</summary>
    public IReadOnlyList<LightingSwatchItemViewModel> QuickSwatches { get; }

    /// <summary>Compact scene presets shown in Scenes mode, promoting the active scene into the fourth slot when outside the first four.</summary>
    public IReadOnlyList<LightingSceneItemViewModel> QuickScenes
    {
        get => _quickScenes;
        private set => SetProperty(ref _quickScenes, value);
    }

    /// <summary>Raised before the flyout hands off to the app, so the window can hide itself first.</summary>
    public event Action? CloseRequested;

    public bool IsMixedMode => Main.IsMixedMode;

    public bool IsScreenSyncMode
    {
        get => !Main.IsMixedMode && Main.Host.Config.Lighting.Mode == LightingMode.ScreenSync;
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
        get => !Main.IsMixedMode && Main.Host.Config.Lighting.Mode == LightingMode.SolidColor;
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
        get => !Main.IsMixedMode && Main.Host.Config.Lighting.Mode == LightingMode.Scene;
        set
        {
            if (value)
            {
                SetLightingMode(LightingMode.Scene);
            }
        }
    }

    /// <summary>Mode-aware power button label: "Sync on/off" in screen sync, "Ambient on/off" in ambient modes, "Lights on/off" in mixed mode.</summary>
    public string PowerButtonText => IsMixedMode
        ? (Main.IsSyncing ? "Lights on" : "Lights off")
        : IsScreenSyncMode
            ? (Main.IsSyncing ? "Sync on" : "Sync off")
            : (Main.IsSyncing ? "Ambient on" : "Ambient off");

    public string PowerButtonToolTip => IsMixedMode
        ? "Turn mixed lighting on or off. When it is off your lights go back to normal."
        : IsScreenSyncMode
            ? "Turn screen sync on or off. When it is off your lights go back to normal."
            : "Turn ambient lighting on or off. When it is off your lights go back to normal.";

    /// <summary>Mode-aware brightness: edits ColorSettings.Brightness in ScreenSync/Mixed and LightingSettings.Brightness in ambient-only modes.</summary>
    public double BrightnessPercent
    {
        get => (IsScreenSyncMode || IsMixedMode) ? Main.SettingsPage.BrightnessPercent : Main.AmbientPage.BrightnessPercent;
        set
        {
            if (IsScreenSyncMode || IsMixedMode)
            {
                Main.SettingsPage.BrightnessPercent = value;
            }
            else
            {
                Main.AmbientPage.BrightnessPercent = value;
            }
        }
    }

    public string BrightnessToolTip => (IsScreenSyncMode || IsMixedMode)
        ? "How bright the synced colours are"
        : "How bright the ambient lighting is";

    /// <summary>Turns lighting off or back on while preserving the current <see cref="LightingMode"/>.</summary>
    [RelayCommand]
    private Task TogglePowerAsync()
    {
        if (Main.IsSyncing)
        {
            return Main.StopSyncAsync();
        }

        return Main.StartSyncAsync();
    }

    [RelayCommand]
    private void OpenSparkie()
    {
        CloseRequested?.Invoke();
        _openWindow();
    }

    /// <summary>Hides the flyout and opens the main window directly on the Ambient Scenes tab.</summary>
    [RelayCommand]
    private void OpenAmbient()
    {
        Main.AmbientPage.IsSceneMode = true;
        Main.CurrentPage = AppPage.Ambient;
        CloseRequested?.Invoke();
        _openWindow();
    }

    /// <summary>Opens Sparkie directly on the Ambient page with the Scenes tab selected.</summary>
    [RelayCommand]
    private void OpenAllScenes() => OpenAmbient();

    /// <summary>Installs the downloaded update: Sparkie closes and opens again as the new version.</summary>
    [RelayCommand]
    private void RestartAndUpdate()
    {
        CloseRequested?.Invoke();
        Main.InstallUpdateCommand.Execute(null);
    }

    [RelayCommand]
    private void Quit()
    {
        CloseRequested?.Invoke();
        _quit();
    }

    private void SetLightingMode(LightingMode mode) =>
        _ = Main.SetLightingModeAsync(mode, startIfStopped: false);

    private void OnMainPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName)
            || e.PropertyName is nameof(MainViewModel.IsSyncing)
                or nameof(MainViewModel.LightingMode)
                or nameof(MainViewModel.IsMixedMode)
                or nameof(MainViewModel.IsScreenSyncActive)
                or nameof(MainViewModel.IsAmbientActive))
        {
            NotifyModeState();
        }
        else if (e.PropertyName == nameof(MainViewModel.ActiveBrightnessPercent))
        {
            OnPropertyChanged(nameof(BrightnessPercent));
        }
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if ((string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(SettingsPageViewModel.BrightnessPercent))
            && (IsScreenSyncMode || IsMixedMode))
        {
            OnPropertyChanged(nameof(BrightnessPercent));
        }
    }

    private void OnAmbientPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if ((string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(AmbientPageViewModel.BrightnessPercent))
            && !IsScreenSyncMode && !IsMixedMode)
        {
            OnPropertyChanged(nameof(BrightnessPercent));
        }

        RefreshQuickScenes();
    }

    private void NotifyModeState()
    {
        OnPropertyChanged(nameof(IsMixedMode));
        OnPropertyChanged(nameof(IsScreenSyncMode));
        OnPropertyChanged(nameof(IsSolidColorMode));
        OnPropertyChanged(nameof(IsSceneMode));
        OnPropertyChanged(nameof(PowerButtonText));
        OnPropertyChanged(nameof(PowerButtonToolTip));
        OnPropertyChanged(nameof(BrightnessPercent));
        OnPropertyChanged(nameof(BrightnessToolTip));
        RefreshQuickScenes();
    }

    private void RefreshQuickScenes()
    {
        var updated = BuildQuickScenes(Main.AmbientPage, Main.Host.Config.Lighting.SceneId);
        if (!updated.SequenceEqual(_quickScenes))
        {
            QuickScenes = updated;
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

    private static List<LightingSwatchItemViewModel> BuildQuickSwatches(AmbientPageViewModel ambient)
    {
        var result = new List<LightingSwatchItemViewModel>(8);
        AddIfPresent(ambient.WhiteSwatches, "Warm White");
        AddIfPresent(ambient.WhiteSwatches, "Soft White");
        AddIfPresent(ambient.WhiteSwatches, "Daylight");
        AddIfPresent(ambient.ColorSwatches, "Coral");
        AddIfPresent(ambient.ColorSwatches, "Amber");
        AddIfPresent(ambient.ColorSwatches, "Emerald");
        AddIfPresent(ambient.ColorSwatches, "Ocean");
        AddIfPresent(ambient.ColorSwatches, "Violet");
        return result;

        void AddIfPresent(IEnumerable<LightingSwatchItemViewModel> source, string name)
        {
            var match = source.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                result.Add(match);
            }
        }
    }

    private static List<LightingSceneItemViewModel> BuildQuickScenes(AmbientPageViewModel ambient, string? activeSceneId) =>
        [.. ambient.Scenes];
}
