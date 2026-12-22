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
    private const int MaxQuickScenes = 4;

    private readonly Action _openWindow;
    private readonly Action _quit;
    private IReadOnlyList<LightingSceneItemViewModel> _quickScenes;
    private ModeResetUndoSnapshot? _undoSnapshot;
    private bool _isApplyingTrayModeChange;
    private bool _disposed;

    public TrayFlyoutViewModel(MainViewModel main, Action openWindow, Action quit)
    {
        Main = main;
        _openWindow = openWindow;
        _quit = quit;

        QuickSwatches = BuildQuickSwatches(main.AmbientPage);
        _quickScenes = BuildQuickScenes(main.AmbientPage, main.Host.Config.Lighting.SceneId);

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

    /// <summary>Non-null only in mixed mode so dual brightness sliders are instantiated only while mixed mode is active.</summary>
    public TrayFlyoutViewModel? MixedBrightnessContext => IsMixedMode ? this : null;

    public int CustomOverrideCount => Main.Devices.Count(static d => d.HasLightingOverride);

    public string MixedModeNoticeText => CustomOverrideCount == 1
        ? "Mixed mode · 1 custom light"
        : $"Mixed mode · {CustomOverrideCount} custom lights";

    public bool HasUndoModeReset => _undoSnapshot is not null;

    public string UndoModeResetText => _undoSnapshot is { } snapshot
        ? (snapshot.ClearedOverrides.Count == 1
            ? "Cleared 1 custom light mode"
            : $"Cleared {snapshot.ClearedOverrides.Count} custom light modes")
        : string.Empty;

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

    /// <summary>Mode-aware power button label: "Mixed on/off" in mixed mode, "Sync on/off" in screen sync, "Ambient on/off" in ambient modes.</summary>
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

    /// <summary>Mode-aware brightness: edits ColorSettings.Brightness in ScreenSync and LightingSettings.Brightness in ambient-only modes.</summary>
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

    public double SyncBrightnessPercent
    {
        get => Main.SettingsPage.BrightnessPercent;
        set => Main.SettingsPage.BrightnessPercent = value;
    }

    public double AmbientBrightnessPercent
    {
        get => Main.AmbientPage.BrightnessPercent;
        set => Main.AmbientPage.BrightnessPercent = value;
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

    /// <summary>Clears all per-light overrides while keeping a one-click undo snapshot.</summary>
    [RelayCommand]
    private void ResetOverrides()
    {
        var snapshot = CaptureOverrideSnapshot();
        if (snapshot is null)
        {
            return;
        }

        _isApplyingTrayModeChange = true;
        try
        {
            SetUndoSnapshot(snapshot);
            Main.ClearAllLightingOverrides(notify: true);
        }
        finally
        {
            _isApplyingTrayModeChange = false;
        }
    }

    /// <summary>Restores the prior global mode and every per-light override cleared by the last tray mode switch.</summary>
    [RelayCommand]
    private void UndoModeReset()
    {
        if (_undoSnapshot is not { } snapshot)
        {
            return;
        }

        _isApplyingTrayModeChange = true;
        try
        {
            ClearUndoSnapshot();
            Main.RestoreLightingModeAndOverrides(snapshot.PriorGlobalMode, snapshot.ClearedOverrides);
        }
        finally
        {
            _isApplyingTrayModeChange = false;
        }
    }

    [RelayCommand]
    private void DismissUndoModeReset() => ClearUndoSnapshot();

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

    private void SetLightingMode(LightingMode mode)
    {
        var snapshot = CaptureOverrideSnapshot();
        _isApplyingTrayModeChange = true;
        try
        {
            if (snapshot is not null)
            {
                SetUndoSnapshot(snapshot);
            }
            else
            {
                ClearUndoSnapshot();
            }

            _ = Main.SetLightingModeAsync(mode, startIfStopped: false);
        }
        finally
        {
            _isApplyingTrayModeChange = false;
        }
    }

    private ModeResetUndoSnapshot? CaptureOverrideSnapshot()
    {
        var overrides = new List<(string DeviceId, LightingSettings Override)>();
        foreach (var device in Main.Devices)
        {
            if (device.Model.LightingOverride is { } lightingOverride)
            {
                overrides.Add((device.Id, lightingOverride.Clone()));
            }
        }

        return overrides.Count > 0
            ? new ModeResetUndoSnapshot(Main.Host.Config.Lighting.Mode, overrides)
            : null;
    }

    private void SetUndoSnapshot(ModeResetUndoSnapshot snapshot)
    {
        _undoSnapshot = snapshot;
        OnPropertyChanged(nameof(HasUndoModeReset));
        OnPropertyChanged(nameof(UndoModeResetText));
    }

    private void ClearUndoSnapshot()
    {
        if (_undoSnapshot is null)
        {
            return;
        }

        _undoSnapshot = null;
        OnPropertyChanged(nameof(HasUndoModeReset));
        OnPropertyChanged(nameof(UndoModeResetText));
    }

    private void OnMainPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_isApplyingTrayModeChange
            && _undoSnapshot is not null
            && (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(MainViewModel.HasAnyLightingOverrides))
            && Main.HasAnyLightingOverrides)
        {
            ClearUndoSnapshot();
        }

        if (string.IsNullOrEmpty(e.PropertyName)
            || e.PropertyName is nameof(MainViewModel.IsSyncing)
                or nameof(MainViewModel.LightingMode)
                or nameof(MainViewModel.IsMixedMode)
                or nameof(MainViewModel.HasAnyLightingOverrides)
                or nameof(MainViewModel.IsScreenSyncActive)
                or nameof(MainViewModel.IsAmbientActive))
        {
            NotifyModeState();
        }
        else if (e.PropertyName == nameof(MainViewModel.ActiveBrightnessPercent))
        {
            OnPropertyChanged(nameof(BrightnessPercent));
            OnPropertyChanged(nameof(SyncBrightnessPercent));
            OnPropertyChanged(nameof(AmbientBrightnessPercent));
        }
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(SettingsPageViewModel.BrightnessPercent))
        {
            OnPropertyChanged(nameof(SyncBrightnessPercent));
            if (IsScreenSyncMode || IsMixedMode)
            {
                OnPropertyChanged(nameof(BrightnessPercent));
            }
        }
    }

    private void OnAmbientPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(AmbientPageViewModel.BrightnessPercent))
        {
            OnPropertyChanged(nameof(AmbientBrightnessPercent));
            if (!IsScreenSyncMode && !IsMixedMode)
            {
                OnPropertyChanged(nameof(BrightnessPercent));
            }
        }

        RefreshQuickScenes();
    }

    private void NotifyModeState()
    {
        OnPropertyChanged(nameof(IsMixedMode));
        OnPropertyChanged(nameof(MixedBrightnessContext));
        OnPropertyChanged(nameof(CustomOverrideCount));
        OnPropertyChanged(nameof(MixedModeNoticeText));
        OnPropertyChanged(nameof(IsScreenSyncMode));
        OnPropertyChanged(nameof(IsSolidColorMode));
        OnPropertyChanged(nameof(IsSceneMode));
        OnPropertyChanged(nameof(PowerButtonText));
        OnPropertyChanged(nameof(PowerButtonToolTip));
        OnPropertyChanged(nameof(BrightnessPercent));
        OnPropertyChanged(nameof(SyncBrightnessPercent));
        OnPropertyChanged(nameof(AmbientBrightnessPercent));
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
        _undoSnapshot = null;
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

    private static List<LightingSceneItemViewModel> BuildQuickScenes(AmbientPageViewModel ambient, string? activeSceneId)
    {
        var scenes = ambient.Scenes;
        if (scenes.Count <= MaxQuickScenes)
        {
            return [.. scenes];
        }

        var result = new List<LightingSceneItemViewModel>(MaxQuickScenes);
        for (var i = 0; i < MaxQuickScenes; i++)
        {
            result.Add(scenes[i]);
        }

        if (!string.IsNullOrWhiteSpace(activeSceneId)
            && !result.Any(s => string.Equals(s.Id, activeSceneId, StringComparison.OrdinalIgnoreCase)))
        {
            var active = scenes.FirstOrDefault(s => string.Equals(s.Id, activeSceneId, StringComparison.OrdinalIgnoreCase));
            if (active is not null)
            {
                result[MaxQuickScenes - 1] = active;
            }
        }

        return result;
    }

    private sealed record ModeResetUndoSnapshot(
        LightingMode PriorGlobalMode,
        IReadOnlyList<(string DeviceId, LightingSettings Override)> ClearedOverrides);
}
