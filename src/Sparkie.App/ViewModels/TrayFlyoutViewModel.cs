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
    private bool _updatingAmbientBrightness;
    private static readonly IReadOnlyList<GradientStop> FallbackGradientStops = LightingSettings.CreateDefaultGradientStops();
    private bool _disposed;
    private bool _isActive = true;
    private bool _dirtyWhileInactive;
    private string? _notifiedHardwareSummary;

    public TrayFlyoutViewModel(MainViewModel main, Action openWindow, Action quit)
    {
        Main = main;
        _openWindow = openWindow;
        _quit = quit;

        QuickSwatches = BuildQuickSwatches(SelectGlobalSwatch);
        QuickGradients = [.. LightingGradients.Presets.Select(preset => new GradientPresetItemViewModel(preset, SelectGlobalGradient))];
        QuickScenes = [.. LightingScenes.All.Select(scene => new LightingSceneItemViewModel(scene, SelectGlobalScene))];
        RefreshSelections();

        Main.PropertyChanged += OnMainPropertyChanged;
        Main.DeviceScenePickerOpened += OnDeviceScenePickerOpened;
        Main.SettingsPage.PropertyChanged += OnSettingsPropertyChanged;
        Main.AmbientPage.PropertyChanged += OnAmbientPropertyChanged;
        Main.AmbientPage.HardwareTelemetryApplied += OnHardwareTelemetryApplied;
        UpdateHardwareDemand();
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
            NotifyCaptureAlertState();
            NotifyPowerOffState();
            OnPropertyChanged(nameof(IsOverrideUndoVisible));
            OnPropertyChanged(nameof(OverrideUndoText));
        }

        UpdateHardwareDemand();
    }

    /// <summary>Sensors are read for the tray only while it is open and shows a reading.</summary>
    private void UpdateHardwareDemand() =>
        Main.AmbientPage.SetTrayShowsHardware(!_disposed && _isActive && IsHardwareMode);

    private void OnHardwareTelemetryApplied()
    {
        // The Ambient page may be showing another light's sensor, so its own notifications aren't enough here.
        var summary = _isActive ? HardwareSummaryText : null;
        if (summary is not null && summary != _notifiedHardwareSummary)
        {
            _notifiedHardwareSummary = summary;
            OnPropertyChanged(nameof(HardwareSummaryText));
        }
    }

    public MainViewModel Main { get; }

    /// <summary>Tray-owned quick white and colour swatches shown in Solid mode (always target global lighting).</summary>
    public IReadOnlyList<LightingSwatchItemViewModel> QuickSwatches { get; }

    /// <summary>Tray-owned gradient presets shown in Gradient mode (always target global lighting).</summary>
    public IReadOnlyList<GradientPresetItemViewModel> QuickGradients { get; }

    /// <summary>Tray-owned scene presets shown in Scenes mode (always target global lighting).</summary>
    public IReadOnlyList<LightingSceneItemViewModel> QuickScenes { get; }

    /// <summary>True when a recently cleared set of per-light overrides can be restored via Undo.</summary>
    public bool IsOverrideUndoVisible => Main.IsOverrideUndoVisible;

    /// <summary>Plain-language summary of the cleared per-light overrides available to undo.</summary>
    public string OverrideUndoText => Main.OverrideUndoText;

    /// <summary>Raised before the flyout hands off to the app, so the window can hide itself first.</summary>
    public event Action? CloseRequested;

    public bool IsMixedMode => Main.EffectiveLightingSummary.IsMixed;

    public bool HasMixedEffectiveLighting
    {
        get
        {
            if (IsMixedMode)
            {
                return true;
            }

            return LightingProjection.Summarize(Main.Devices, Main.Host.Config.Lighting, filterActive: true).IsMixed;
        }
    }

    public string MixedModeSummaryText
    {
        get
        {
            var summary = Main.EffectiveLightingSummary;
            if (!summary.IsMixed)
            {
                var state = LightingProjection.Summarize(Main.Devices, Main.Host.Config.Lighting, filterActive: true);
                return state.IsMixed ? state.MixedLabel : string.Empty;
            }

            var parts = new List<string>(6);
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

            if (summary.HardwareMetricCount > 0)
            {
                parts.Add($"{summary.HardwareMetricCount} on Hardware");
            }

            if (summary.DeviceSceneCount > 0)
            {
                parts.Add($"{summary.DeviceSceneCount} on Device scenes");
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

    public bool IsGradientMode
    {
        get => Main.EffectiveLightingSummary.IsUniformGradient;
        set
        {
            if (value)
            {
                SetLightingMode(LightingMode.Gradient);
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

    public bool IsHardwareMode
    {
        get => Main.EffectiveLightingSummary.IsUniformHardwareMetric;
        set
        {
            if (value)
            {
                SetLightingMode(LightingMode.HardwareMetric);
            }
        }
    }

    /// <summary>Every light plays its own firmware scene. Scenes are picked on the Ambient page, so this has no mode tile.</summary>
    public bool IsDeviceSceneMode => Main.EffectiveLightingSummary.IsUniformDeviceScene;

    public string DeviceSceneSummaryText
    {
        get
        {
            var state = LightingProjection.Summarize(Main.Devices, Main.Host.Config.Lighting, filterActive: true);
            return state.IsMixed
                ? "Different scenes, playing on the lights"
                : $"{state.Representative.DeviceScene?.DisplayName ?? "Device scene"} · playing on the lights";
        }
    }

    /// <summary>Sparkie doesn't send colours to lights that play their own scene, so it can't dim them.</summary>
    public bool ShowBrightness => !IsDeviceSceneMode;

    public Avalonia.Media.IBrush HardwareSummaryBrush => Main.AmbientPage.HardwareLiveSwatchBrush;

    public string HardwareSummaryText
    {
        get
        {
            var hw = Main.Host.Config.Lighting.HardwareMetric ?? new HardwareMetricSettings();
            var name = HardwareMetricSettings.GetDisplayName(hw.Metric);
            var live = Main.Host.Telemetry.Current.GetValue(hw.Metric);
            if (live is double v && double.IsFinite(v))
            {
                return $"{name} · {HardwareMetricSettings.FormatValue(hw.Metric, v)}";
            }

            return Main.Host.Telemetry.IsMetricSupported(hw.Metric)
                ? $"{name} · Waiting…"
                : $"{name} · Unavailable";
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

    /// <summary>Effective ambient brightness across active ambient lights. Updates global LightingSettings.Brightness and active ambient LightingOverride.Brightness, persisting without auto-starting when stopped.</summary>
    public double AmbientBrightnessPercent
    {
        get
        {
            var sum = 0.0;
            var count = 0;
            foreach (var device in GetActiveAmbientDevices())
            {
                sum += device.EffectiveLighting.Brightness * 100;
                count++;
            }

            return count > 0
                ? Math.Round(sum / count)
                : Math.Round(Main.Host.Config.Lighting.Brightness * 100);
        }
        set
        {
            if (!double.IsFinite(value))
            {
                return;
            }

            var clamped = Math.Clamp(Math.Round(value) / 100.0, LightingSettings.MinBrightness, LightingSettings.MaxBrightness);
            var changed = false;

            if (Math.Abs(Main.Host.Config.Lighting.Brightness - clamped) > 1e-6)
            {
                Main.Host.Config.Lighting.Brightness = clamped;
                changed = true;
            }

            List<DeviceViewModel>? updatedOverrides = null;
            foreach (var device in GetActiveAmbientDevices())
            {
                if (device.Model.LightingOverride is { } lightingOverride
                    && Math.Abs(lightingOverride.Brightness - clamped) > 1e-6)
                {
                    lightingOverride.Brightness = clamped;
                    (updatedOverrides ??= []).Add(device);
                    changed = true;
                }
            }

            if (!changed)
            {
                return;
            }

            OnPropertyChanged();
            if (!UsesScreenSyncBrightness)
            {
                OnPropertyChanged(nameof(BrightnessPercent));
            }

            _updatingAmbientBrightness = true;
            try
            {
                if (updatedOverrides is not null)
                {
                    foreach (var device in updatedOverrides)
                    {
                        device.NotifyLightingModeChanged();
                    }
                }

                Main.AmbientPage.NotifyGlobalBrightnessChanged();
            }
            finally
            {
                _updatingAmbientBrightness = false;
            }

            Main.ConfigChanged(rebuildLayers: false);
        }
    }

    private IEnumerable<DeviceViewModel> GetActiveAmbientDevices() =>
        Main.Devices.Where(d => d.Enabled && !d.IsSessionPoweredOff && !string.IsNullOrWhiteSpace(d.Address) && d.IsAmbientEffective);

    public string BrightnessToolTip => UsesScreenSyncBrightness
        ? "How bright the synced colours are"
        : "How bright the ambient lighting is";

    public bool ShowCaptureAlert => Main.IsCaptureInterrupted;

    public bool IsCaptureAlertWarning => Main.IsCapturePaused;

    public bool IsCaptureAlertError => Main.IsCaptureError;

    public string CaptureAlertText => Main.IsCaptureError
        ? (!string.IsNullOrWhiteSpace(Main.CaptureError)
            ? $"Capture error: {Main.CaptureError}"
            : "Screen capture problem — retry or choose another target.")
        : (!string.IsNullOrWhiteSpace(Main.CaptureNotice)
            ? Main.CaptureNotice
            : "Capture paused — restore the target window or choose another target.");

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

    public bool IsPoweringOffAllLights => Main.IsPoweringOffAny;

    public bool CanPowerOffAllLights => Main.CanPowerOffAllLights;

    public string PowerOffAllLightsText => IsPoweringOffAllLights ? "Powering off…" : "Power off all lights";

    public string PowerOffAllLightsToolTip => IsPoweringOffAllLights
        ? "Powering off lights…"
        : !Main.HasAddressedDevices
            ? "Add a light with a valid address to power off lights"
            : Main.IsBusy
                ? "Wait for lighting to finish changing state"
                : "Stop lighting and turn all lights physically off";

    public bool HasPowerOffFailure => Main.HasPowerOffFailure;

    public string PowerOffFailureText => Main.PowerOffFailureSummary;

    public bool CanRetryPowerOffFailures => Main.CanRetryPowerOffFailures;

    /// <summary>Stops active lighting if running and sends hardware power-off to all configured lights.</summary>
    [RelayCommand(CanExecute = nameof(CanPowerOffAllLights))]
    private Task PowerOffAllLightsAsync() => Main.PowerOffAllLightsAsync();

    /// <summary>Retries hardware power-off only for lights that failed in the last attempt.</summary>
    [RelayCommand(CanExecute = nameof(CanRetryPowerOffFailures))]
    private Task RetryPowerOffFailuresAsync() => Main.RetryPowerOffFailuresAsync();

    [RelayCommand]
    private void ResetAllOverrides()
    {
        var snapshot = Main.CaptureOverridesSnapshot(previousSharedMode: null);
        if (Main.ClearAllLightingOverrides())
        {
            Main.SetOverrideUndoSnapshot(snapshot);
            Main.AmbientPage.SyncFromGlobalLighting();
        }
    }

    [RelayCommand]
    private Task UndoClearedOverridesAsync() => Main.UndoClearedOverridesAsync();

    [RelayCommand]
    private void DismissOverrideUndo() => Main.ClearOverrideUndoSnapshot();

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
        else if (mode == LightingMode.Gradient)
        {
            Main.AmbientPage.IsGradientMode = true;
        }
        else if (mode == LightingMode.HardwareMetric)
        {
            Main.AmbientPage.IsHardwareMode = true;
        }
        else if (mode == LightingMode.DeviceScene)
        {
            Main.AmbientPage.IsDeviceSceneMode = true;
        }
        else
        {
            Main.AmbientPage.IsSceneMode = true;
        }

        Main.CurrentPage = AppPage.Ambient;
        CloseRequested?.Invoke();
        _openWindow();
    }

    private void OnDeviceScenePickerOpened()
    {
        CloseRequested?.Invoke();
        _openWindow();
    }

    /// <summary>Hides the flyout and opens Settings at the Screen capture section.</summary>
    [RelayCommand]
    private void ChooseCaptureTarget()
    {
        Main.OpenCaptureTargetSettings();
        CloseRequested?.Invoke();
        _openWindow();
    }

    /// <summary>Triggers immediate capture recreation in the running engine without waiting for backoff.</summary>
    [RelayCommand]
    private void RetryCapture() => Main.RetryCaptureCommand.Execute(null);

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
        var previousMode = Main.Host.Config.Lighting.Mode;
        var modeLabel = mode switch
        {
            LightingMode.ScreenSync => "Live sync",
            LightingMode.SolidColor => "Solid",
            LightingMode.Gradient => "Gradient",
            LightingMode.Scene => "Scenes",
            LightingMode.HardwareMetric => "Hardware",
            _ => "Live sync",
        };
        var snapshot = Main.CaptureOverridesSnapshot(
            previousSharedMode: previousMode != mode ? previousMode : null,
            actionSummary: $"All lights switched to {modeLabel}.");
        _ = Main.SetLightingModeAsync(mode, startIfStopped: false, clearOverrides: true);
        if (snapshot is not null && !Main.HasAnyLightingOverrides)
        {
            Main.SetOverrideUndoSnapshot(snapshot);
        }
    }

    private void SelectGlobalSwatch(LightingSwatch swatch)
    {
        var previousMode = Main.Host.Config.Lighting.Mode;
        var snapshot = Main.CaptureOverridesSnapshot(
            previousSharedMode: previousMode != LightingMode.SolidColor ? previousMode : null,
            actionSummary: $"All lights switched to {swatch.Name}.");
        var cleared = Main.ClearAllLightingOverrides(notify: false);
        var lighting = Main.Host.Config.Lighting;
        var modeChanged = cleared || lighting.Mode != LightingMode.SolidColor;
        lighting.Mode = LightingMode.SolidColor;
        lighting.SolidColor = swatch.Color;
        lighting.SolidKelvin = swatch.Kelvin;
        ApplyGlobalAmbientEdit(modeChanged);
        if (cleared && snapshot is not null)
        {
            Main.SetOverrideUndoSnapshot(snapshot);
        }
    }

    private void SelectGlobalGradient(LightingGradientPreset preset)
    {
        var previousMode = Main.Host.Config.Lighting.Mode;
        var snapshot = Main.CaptureOverridesSnapshot(
            previousSharedMode: previousMode != LightingMode.Gradient ? previousMode : null,
            actionSummary: $"All lights switched to {preset.Name}.");
        var cleared = Main.ClearAllLightingOverrides(notify: false);
        var lighting = Main.Host.Config.Lighting;
        var modeChanged = cleared || lighting.Mode != LightingMode.Gradient;
        lighting.Mode = LightingMode.Gradient;
        lighting.GradientStops = [.. LightingSettings.NormalizeGradientStops([.. preset.Stops])];
        ApplyGlobalAmbientEdit(modeChanged);
        if (cleared && snapshot is not null)
        {
            Main.SetOverrideUndoSnapshot(snapshot);
        }
    }

    private void SelectGlobalScene(string sceneId)
    {
        var previousMode = Main.Host.Config.Lighting.Mode;
        var resolved = LightingScenes.Find(sceneId);
        var snapshot = Main.CaptureOverridesSnapshot(
            previousSharedMode: previousMode != LightingMode.Scene ? previousMode : null,
            actionSummary: $"All lights switched to {resolved.Name}.");
        var cleared = Main.ClearAllLightingOverrides(notify: false);
        var lighting = Main.Host.Config.Lighting;
        var modeChanged = cleared || lighting.Mode != LightingMode.Scene;
        lighting.Mode = LightingMode.Scene;
        lighting.SceneId = resolved.Id;
        ApplyGlobalAmbientEdit(modeChanged);
        if (cleared && snapshot is not null)
        {
            Main.SetOverrideUndoSnapshot(snapshot);
        }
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
            Main.Host.Engine.UpdateConfig(Main.BuildEngineConfigSnapshot());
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
        else if (e.PropertyName is nameof(MainViewModel.IsBusy)
            or nameof(MainViewModel.HasAddressableLights)
            or nameof(MainViewModel.HasAddressedDevices)
            or nameof(MainViewModel.IsPoweringOffAny)
            or nameof(MainViewModel.CanPowerOffAllLights)
            or nameof(MainViewModel.HasPowerOffFailure)
            or nameof(MainViewModel.PowerOffFailureSummary)
            or nameof(MainViewModel.CanRetryPowerOffFailures)
            or nameof(MainViewModel.IsRetryingNotice))
        {
            NotifyPowerOffState();
        }
        else if (e.PropertyName is nameof(MainViewModel.IsOverrideUndoVisible) or nameof(MainViewModel.OverrideUndoText))
        {
            OnPropertyChanged(nameof(IsOverrideUndoVisible));
            OnPropertyChanged(nameof(OverrideUndoText));
        }
        else if (e.PropertyName is nameof(MainViewModel.CaptureState)
            or nameof(MainViewModel.CaptureError)
            or nameof(MainViewModel.CaptureNotice)
            or nameof(MainViewModel.IsCapturePaused)
            or nameof(MainViewModel.IsCaptureError)
            or nameof(MainViewModel.IsCaptureInterrupted))
        {
            NotifyCaptureAlertState();
        }
    }

    private void NotifyPowerOffState()
    {
        OnPropertyChanged(nameof(IsPoweringOffAllLights));
        OnPropertyChanged(nameof(CanPowerOffAllLights));
        OnPropertyChanged(nameof(PowerOffAllLightsText));
        OnPropertyChanged(nameof(PowerOffAllLightsToolTip));
        OnPropertyChanged(nameof(HasPowerOffFailure));
        OnPropertyChanged(nameof(PowerOffFailureText));
        OnPropertyChanged(nameof(CanRetryPowerOffFailures));
        PowerOffAllLightsCommand.NotifyCanExecuteChanged();
        RetryPowerOffFailuresCommand.NotifyCanExecuteChanged();
    }

    private void NotifyCaptureAlertState()
    {
        OnPropertyChanged(nameof(ShowCaptureAlert));
        OnPropertyChanged(nameof(IsCaptureAlertWarning));
        OnPropertyChanged(nameof(IsCaptureAlertError));
        OnPropertyChanged(nameof(CaptureAlertText));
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
        if (_updatingAmbientBrightness)
        {
            return;
        }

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
                or nameof(AmbientPageViewModel.IsGradientMode)
                or nameof(AmbientPageViewModel.GradientStops)
                or nameof(AmbientPageViewModel.IsSceneMode)
                or nameof(AmbientPageViewModel.IsHardwareMode)
                or nameof(AmbientPageViewModel.HexColor)
                or nameof(AmbientPageViewModel.KelvinText))
        {
            RefreshSelections();
            OnPropertyChanged(nameof(HasMixedEffectiveLighting));
            OnPropertyChanged(nameof(MixedModeSummaryText));
        }

        if (string.IsNullOrEmpty(propertyName)
            || propertyName is nameof(AmbientPageViewModel.HardwareLiveSwatchBrush)
                or nameof(AmbientPageViewModel.HardwareLiveValueText)
                or nameof(AmbientPageViewModel.HardwareLiveStatusText)
                or nameof(AmbientPageViewModel.ActiveHardwareMetric))
        {
            OnPropertyChanged(nameof(HardwareSummaryBrush));
            OnPropertyChanged(nameof(HardwareSummaryText));
        }
    }

    private void NotifyModeState()
    {
        OnPropertyChanged(nameof(IsMixedMode));
        OnPropertyChanged(nameof(HasMixedEffectiveLighting));
        OnPropertyChanged(nameof(MixedModeSummaryText));
        OnPropertyChanged(nameof(IsScreenSyncMode));
        OnPropertyChanged(nameof(IsSolidColorMode));
        OnPropertyChanged(nameof(IsGradientMode));
        OnPropertyChanged(nameof(IsSceneMode));
        OnPropertyChanged(nameof(IsHardwareMode));
        OnPropertyChanged(nameof(IsDeviceSceneMode));
        OnPropertyChanged(nameof(DeviceSceneSummaryText));
        OnPropertyChanged(nameof(ShowBrightness));
        OnPropertyChanged(nameof(HardwareSummaryBrush));
        OnPropertyChanged(nameof(HardwareSummaryText));
        OnPropertyChanged(nameof(PowerButtonText));
        OnPropertyChanged(nameof(PowerButtonToolTip));
        OnPropertyChanged(nameof(ShowDualBrightnessSliders));
        OnPropertyChanged(nameof(BrightnessLabel));
        OnPropertyChanged(nameof(BrightnessPercent));
        OnPropertyChanged(nameof(AmbientBrightnessPercent));
        OnPropertyChanged(nameof(BrightnessToolTip));
        NotifyCaptureAlertState();
        RefreshSelections();
        UpdateHardwareDemand();
    }

    internal void RefreshSelections()
    {
        RefreshSelectionsCount++;

        var summary = Main.EffectiveLightingSummary;
        var aggregate = LightingProjection.Summarize(Main.Devices, Main.Host.Config.Lighting, filterActive: true);

        // Diverging per-light solid colours: clear all swatch highlights so we never misreport selection.
        if (summary.IsUniformSolidColor && aggregate.IsMixed && !aggregate.AllSameSolidColor)
        {
            for (var i = 0; i < QuickSwatches.Count; i++)
            {
                QuickSwatches[i].IsSelected = false;
            }
        }
        else
        {
            var solidSource = summary.IsUniformSolidColor && aggregate.AllSameSolidColor
                ? aggregate.Representative
                : Main.Host.Config.Lighting;
            var solidColor = solidSource.SolidColor;
            var solidKelvin = solidSource.SolidKelvin;
            for (var i = 0; i < QuickSwatches.Count; i++)
            {
                var swatch = QuickSwatches[i];
                swatch.IsSelected = solidKelvin is int kelvin
                    ? swatch.Kelvin == kelvin
                    : swatch.Rgb == solidColor;
            }
        }

        if (summary.IsUniformScene)
        {
            if (aggregate.IsMixed && !aggregate.AllSameScene)
            {
                for (var i = 0; i < QuickScenes.Count; i++)
                {
                    QuickScenes[i].IsSelected = false;
                }
            }
            else
            {
                var sceneId = LightingScenes.Find(aggregate.Representative.SceneId).Id;
                for (var i = 0; i < QuickScenes.Count; i++)
                {
                    var scene = QuickScenes[i];
                    scene.IsSelected = string.Equals(scene.Id, sceneId, StringComparison.OrdinalIgnoreCase);
                }
            }
        }

        if (summary.IsUniformGradient)
        {
            if (aggregate.IsMixed && !aggregate.AllSameGradientStops)
            {
                for (var i = 0; i < QuickGradients.Count; i++)
                {
                    QuickGradients[i].IsSelected = false;
                }
            }
            else
            {
                var gradientStops = EffectiveGradientStops(aggregate.Representative);
                for (var i = 0; i < QuickGradients.Count; i++)
                {
                    var preset = QuickGradients[i];
                    preset.IsSelected = GradientStopsEqual(gradientStops, preset.Model.Stops);
                }
            }
        }
    }

    private static IReadOnlyList<GradientStop> EffectiveGradientStops(LightingSettings lighting) =>
        lighting.GradientStops is { Count: >= LightingSettings.MinGradientStops } stops
            ? stops
            : FallbackGradientStops;

    private static bool GradientStopsEqual(IReadOnlyList<GradientStop> a, GradientStop[] b)
    {
        if (a.Count != b.Length)
        {
            return false;
        }

        for (var i = 0; i < a.Count; i++)
        {
            if (a[i].Color != b[i].Color || Math.Abs(a[i].Position - b[i].Position) > 1e-3)
            {
                return false;
            }
        }

        return true;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Main.PropertyChanged -= OnMainPropertyChanged;
        Main.DeviceScenePickerOpened -= OnDeviceScenePickerOpened;
        Main.SettingsPage.PropertyChanged -= OnSettingsPropertyChanged;
        Main.AmbientPage.PropertyChanged -= OnAmbientPropertyChanged;
        Main.AmbientPage.HardwareTelemetryApplied -= OnHardwareTelemetryApplied;
        UpdateHardwareDemand();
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
