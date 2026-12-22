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
    private ModeResetUndoSnapshot? _undoSnapshot;
    private bool _isApplyingTrayModeChange;
    private bool _disposed;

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

            if (summary.SceneCount > 0)
            {
                parts.Add($"{summary.SceneCount} on Scenes");
            }

            return string.Join(" · ", parts);
        }
    }

    /// <summary>Non-null only in mixed mode so dual brightness sliders are instantiated only while mixed mode is active.</summary>
    public TrayFlyoutViewModel? MixedBrightnessContext => IsMixedMode ? this : null;

    public bool HasUndoModeReset => _undoSnapshot is not null;

    public string UndoModeResetText => _undoSnapshot is { } snapshot
        ? (snapshot.ClearedOverrides.Count == 1
            ? "Cleared 1 custom light mode"
            : $"Cleared {snapshot.ClearedOverrides.Count} custom light modes")
        : string.Empty;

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

    /// <summary>Mode-aware global brightness: edits ColorSettings.Brightness when screen sync lights are active and global LightingSettings.Brightness in ambient-only modes.</summary>
    public double BrightnessPercent
    {
        get => UsesScreenSyncBrightness
            ? Main.SettingsPage.BrightnessPercent
            : Math.Round(Main.Host.Config.Lighting.Brightness * 100);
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

            SetGlobalAmbientBrightness(value);
        }
    }

    public double SyncBrightnessPercent
    {
        get => Main.SettingsPage.BrightnessPercent;
        set => Main.SettingsPage.BrightnessPercent = value;
    }

    public double AmbientBrightnessPercent
    {
        get => Math.Round(Main.Host.Config.Lighting.Brightness * 100);
        set
        {
            if (double.IsFinite(value))
            {
                SetGlobalAmbientBrightness(value);
            }
        }
    }

    public string BrightnessToolTip => UsesScreenSyncBrightness
        ? "How bright the synced colours are"
        : "How bright the ambient lighting is";

    private void SetGlobalAmbientBrightness(double value)
    {
        var clamped = Math.Clamp(Math.Round(value) / 100.0, LightingSettings.MinBrightness, LightingSettings.MaxBrightness);
        if (Math.Abs(Main.Host.Config.Lighting.Brightness - clamped) > 1e-6)
        {
            Main.Host.Config.Lighting.Brightness = clamped;
            OnPropertyChanged(nameof(BrightnessPercent));
            OnPropertyChanged(nameof(AmbientBrightnessPercent));
            Main.AmbientPage.SyncFromGlobalLighting();
            if (!Main.IsSyncing)
            {
                Main.ConfigChanged();
                _ = Main.StartSyncAsync();
            }
            else
            {
                Main.ConfigChanged();
                Main.Host.Engine.UpdateConfig(Main.Host.Config.Clone());
            }
        }
    }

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

    /// <summary>Clears all per-light overrides while keeping a one-click undo snapshot.</summary>
    [RelayCommand]
    private void ResetAllOverrides()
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
            if (Main.ClearAllLightingOverrides())
            {
                Main.AmbientPage.SyncFromGlobalLighting();
            }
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
            Main.AmbientPage.SyncFromGlobalLighting();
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

    /// <summary>Installs the downloaded update: Sparkie closes and opens again as the new version.</summary>
    [RelayCommand]
    private void RestartAndUpdate() => Main.InstallUpdateCommand.Execute(null);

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
                or nameof(MainViewModel.EffectiveLightingSummary)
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
            if (UsesScreenSyncBrightness)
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
            if (!UsesScreenSyncBrightness)
            {
                OnPropertyChanged(nameof(BrightnessPercent));
            }
        }

        RefreshSelections();
    }

    private void NotifyModeState()
    {
        OnPropertyChanged(nameof(IsMixedMode));
        OnPropertyChanged(nameof(MixedModeSummaryText));
        OnPropertyChanged(nameof(MixedBrightnessContext));
        OnPropertyChanged(nameof(IsScreenSyncMode));
        OnPropertyChanged(nameof(IsSolidColorMode));
        OnPropertyChanged(nameof(IsSceneMode));
        OnPropertyChanged(nameof(PowerButtonText));
        OnPropertyChanged(nameof(PowerButtonToolTip));
        OnPropertyChanged(nameof(BrightnessPercent));
        OnPropertyChanged(nameof(SyncBrightnessPercent));
        OnPropertyChanged(nameof(AmbientBrightnessPercent));
        OnPropertyChanged(nameof(BrightnessToolTip));
        RefreshSelections();
    }

    private void RefreshSelections()
    {
        var active = Main.Devices.Where(d => d.Enabled && !string.IsNullOrWhiteSpace(d.Address)).ToList();

        var solidColor = Main.Host.Config.Lighting.SolidColor;
        var solidKelvin = Main.Host.Config.Lighting.SolidKelvin;
        if (IsSolidColorMode && active.Count > 0)
        {
            var firstSolid = active[0].EffectiveLighting.SolidColor;
            var firstKelvin = active[0].EffectiveLighting.SolidKelvin;
            if (active.All(d => d.EffectiveLighting.SolidColor == firstSolid && d.EffectiveLighting.SolidKelvin == firstKelvin))
            {
                solidColor = firstSolid;
                solidKelvin = firstKelvin;
            }
        }

        foreach (var swatch in QuickSwatches)
        {
            swatch.IsSelected = solidKelvin is int kelvin
                ? swatch.Kelvin == kelvin
                : swatch.Rgb == solidColor;
        }

        var sceneId = LightingScenes.Find(Main.Host.Config.Lighting.SceneId).Id;
        if (IsSceneMode && active.Count > 0)
        {
            var firstScene = LightingScenes.Find(active[0].EffectiveLighting.SceneId).Id;
            if (active.All(d => string.Equals(LightingScenes.Find(d.EffectiveLighting.SceneId).Id, firstScene, StringComparison.OrdinalIgnoreCase)))
            {
                sceneId = firstScene;
            }
        }

        foreach (var scene in QuickScenes)
        {
            scene.IsSelected = string.Equals(scene.Id, sceneId, StringComparison.OrdinalIgnoreCase);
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
    private sealed record ModeResetUndoSnapshot(
        LightingMode PriorGlobalMode,
        IReadOnlyList<(string DeviceId, LightingSettings Override)> ClearedOverrides);
}
