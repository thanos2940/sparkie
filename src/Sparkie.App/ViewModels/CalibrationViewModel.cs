using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sparkie.Core.Color;
using Sparkie.Core.Devices;

namespace Sparkie.App.ViewModels;

/// <summary>One clickable reference colour swatch pill within a guided calibration step.</summary>
public sealed partial class CalibrationSwatchViewModel : ObservableObject
{
    private readonly Action<CalibrationSwatchViewModel> _select;

    public CalibrationSwatchViewModel(CalibrationSwatch model, Action<CalibrationSwatchViewModel> select)
    {
        Model = model;
        _select = select;
        SwatchBrush = new ImmutableSolidColorBrush(Color.FromRgb(model.Color.R, model.Color.G, model.Color.B));
    }

    public CalibrationSwatch Model { get; }

    public string Label => Model.Label;

    public Rgb Rgb => Model.Color;

    public IBrush SwatchBrush { get; }

    [RelayCommand]
    private void Select() => _select(this);

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}

/// <summary>
/// Inline 5-step guided per-light colour calibration flow backed by <see cref="CalibrationPresets.Steps"/>.
/// Drives the selected light live with each step's reference colour through the colour pipeline so tuning
/// Warmth, Brightness, Gamma, and Red/Green/Blue sliders is immediately visible on the wall.
/// </summary>
public sealed partial class GuidedCalibrationViewModel : ObservableObject, IDisposable
{
    private readonly MainViewModel _main;
    private readonly Func<bool, Task> _onClose;
    private readonly WizardLifetime _lifetime = new();
    private readonly double _initialBrightness;
    private readonly float _initialRelativeBrightness;
    private readonly double _initialRedGain;
    private readonly double _initialGreenGain;
    private readonly double _initialBlueGain;
    private readonly int _initialColorTemperatureK;
    private readonly float _initialGamma;
    private readonly double _initialBlackThreshold;
    private readonly double _initialMinBrightnessPercent;
    private readonly double _initialSaturationPercent;
    private bool _restored;

    public GuidedCalibrationViewModel(MainViewModel main, DeviceViewModel device, Func<bool, Task> onClose)
    {
        _main = main;
        Device = device;
        _onClose = onClose;
        _initialBrightness = device.Model.Brightness;
        _initialRelativeBrightness = device.Model.RelativeBrightness;
        _initialRedGain = device.Model.RedGain;
        _initialGreenGain = device.Model.GreenGain;
        _initialBlueGain = device.Model.BlueGain;
        _initialColorTemperatureK = device.Model.ColorTemperatureK;
        _initialGamma = device.Model.Gamma;
        _initialBlackThreshold = Settings.BlackThreshold;
        _initialMinBrightnessPercent = Settings.MinBrightnessPercent;
        _initialSaturationPercent = Settings.SaturationPercent;
        Settings.PropertyChanged += OnSettingsPropertyChanged;
        Device.PropertyChanged += OnDevicePropertyChanged;
        SelectedSwatch = BuildSwatches(0);
    }

    public DeviceViewModel Device { get; }

    public SettingsPageViewModel Settings => _main.SettingsPage;

    public ObservableCollection<CalibrationSwatchViewModel> Swatches { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(CurrentStep),
        nameof(StepHeader),
        nameof(Guidance),
        nameof(TargetControlHint),
        nameof(CanGoPrevious),
        nameof(CanGoNext),
        nameof(ShowWarmthControl),
        nameof(ShowGammaControl),
        nameof(ShowBrightnessControl),
        nameof(ShowRgbGainControls),
        nameof(ShowBlackLevelControls),
        nameof(ShowSaturationControl),
        nameof(ShowPrimaryLightSliders),
        nameof(ShowGlobalControlsSection),
        nameof(ShowMoreWarmthControl),
        nameof(ShowMoreBrightnessControl),
        nameof(ShowMoreRelativeBrightnessControl),
        nameof(ShowMoreGammaControl),
        nameof(ShowMoreRgbGainControls),
        nameof(ResetStepLabel))]
    public partial int StepIndex { get; private set; }

    [ObservableProperty]
    public partial bool IsMoreSlidersExpanded { get; set; }

    public bool ShowWarmthControl =>
        string.Equals(CurrentStep.Id, "white-balance", StringComparison.Ordinal)
        || string.Equals(CurrentStep.Id, "skin-tones-warm", StringComparison.Ordinal);

    public bool ShowGammaControl => string.Equals(CurrentStep.Id, "mid-grey-gamma", StringComparison.Ordinal);

    public bool ShowBrightnessControl => string.Equals(CurrentStep.Id, "mid-grey-gamma", StringComparison.Ordinal);

    public bool ShowRgbGainControls =>
        string.Equals(CurrentStep.Id, "white-balance", StringComparison.Ordinal)
        || string.Equals(CurrentStep.Id, "primaries-saturation", StringComparison.Ordinal);

    public bool ShowBlackLevelControls => string.Equals(CurrentStep.Id, "dark-scene-black", StringComparison.Ordinal);

    public bool ShowSaturationControl =>
        string.Equals(CurrentStep.Id, "primaries-saturation", StringComparison.Ordinal)
        || string.Equals(CurrentStep.Id, "skin-tones-warm", StringComparison.Ordinal);

    public bool ShowPrimaryLightSliders =>
        ShowWarmthControl || ShowGammaControl || ShowBrightnessControl || ShowRgbGainControls;

    public bool ShowGlobalControlsSection => ShowBlackLevelControls || ShowSaturationControl;

    public bool ShowMoreWarmthControl => !ShowWarmthControl;

    public bool ShowMoreBrightnessControl => !ShowBrightnessControl;

    public bool ShowMoreRelativeBrightnessControl => StepIndex >= 2;

    public bool ShowMoreGammaControl => !ShowGammaControl;

    public bool ShowMoreRgbGainControls => !ShowRgbGainControls;

    public bool HasGlobalChanges =>
        Math.Abs(Settings.BlackThreshold - _initialBlackThreshold) > 0.001
        || Math.Abs(Settings.MinBrightnessPercent - _initialMinBrightnessPercent) > 0.001
        || Math.Abs(Settings.SaturationPercent - _initialSaturationPercent) > 0.001;

    public CalibrationStep CurrentStep => CalibrationPresets.Steps[StepIndex];

    public string StepHeader => $"Step {CurrentStep.StepNumber} of {CalibrationPresets.Steps.Count}: {CurrentStep.Title}";

    public string Guidance => CurrentStep.Guidance;

    public string TargetControlHint => CurrentStep.TargetControlHint;

    public bool HasMultipleSwatches => Swatches.Count > 1;

    public bool CanGoPrevious => StepIndex > 0;

    public bool CanGoNext => StepIndex < CalibrationPresets.Steps.Count - 1;

    public string ResetStepLabel => ShowBlackLevelControls ? "Reset black level" : "Reset light";

    public bool HasCalibrationError => Device.State == OutputState.Unavailable;

    public string CalibrationErrorText => Device.StatusText;

    public bool ShowOpenConnectionAction => HasCalibrationError && Device.IsAddressEmpty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReferenceSwatchBrush), nameof(ReferenceSwatchLabel), nameof(ReferenceSwatchHex))]
    public partial CalibrationSwatchViewModel SelectedSwatch { get; private set; }

    public IBrush ReferenceSwatchBrush => SelectedSwatch.SwatchBrush;

    public string ReferenceSwatchLabel => SelectedSwatch.Label;

    public string ReferenceSwatchHex => $"#{SelectedSwatch.Rgb.R:X2}{SelectedSwatch.Rgb.G:X2}{SelectedSwatch.Rgb.B:X2}";

    public Task StartAsync()
    {
        if (_lifetime.IsClosed)
        {
            return Task.CompletedTask;
        }

        return _main.RunCalibrationColorAsync(Device, SelectedSwatch.Rgb, _lifetime.Token);
    }

    [RelayCommand]
    public Task PreviousStepAsync() => StepIndex > 0 ? GoToStepAsync(StepIndex - 1) : Task.CompletedTask;

    [RelayCommand]
    public Task NextStepAsync() => StepIndex < CalibrationPresets.Steps.Count - 1 ? GoToStepAsync(StepIndex + 1) : Task.CompletedTask;

    [RelayCommand]
    public Task RetryAsync() => StartAsync();

    [RelayCommand]
    public void OpenConnectionTab()
    {
        if (_lifetime.IsClosed)
        {
            return;
        }

        _main.LightsPage.SelectedDetailTab = DevicesPageViewModel.ConnectionTab;
    }

    [RelayCommand]
    public void ResetStep()
    {
        if (_lifetime.IsDisposed)
        {
            return;
        }

        if (ShowBlackLevelControls)
        {
            var defaults = new ColorSettings();
            Settings.BlackThreshold = defaults.BlackThreshold;
            Settings.MinBrightnessPercent = Math.Round(defaults.MinBrightness * 100);
            return;
        }

        Device.ResetColorCalibration();
    }

    [RelayCommand]
    public void RestoreGlobalSettings()
    {
        if (_lifetime.IsDisposed)
        {
            return;
        }

        Settings.BlackThreshold = _initialBlackThreshold;
        Settings.MinBrightnessPercent = _initialMinBrightnessPercent;
        Settings.SaturationPercent = _initialSaturationPercent;
        if (!_lifetime.IsClosed)
        {
            OnPropertyChanged(nameof(HasGlobalChanges));
        }
    }

    /// <summary>Restores all per-light and global colour settings to their pre-session snapshot.</summary>
    public void RestoreSnapshot()
    {
        if (_restored || _lifetime.IsDisposed)
        {
            return;
        }

        _restored = true;
        Device.RestoreColorCalibration(
            _initialBrightness,
            _initialRelativeBrightness,
            _initialRedGain,
            _initialGreenGain,
            _initialBlueGain,
            _initialColorTemperatureK,
            _initialGamma);
        RestoreGlobalSettings();
    }

    [RelayCommand]
    public Task DoneAsync() => _lifetime.IsClosed ? Task.CompletedTask : _onClose(true);

    [RelayCommand]
    public Task CancelAsync()
    {
        if (_lifetime.IsClosed)
        {
            return Task.CompletedTask;
        }

        Abort();
        RestoreSnapshot();
        return _onClose(false);
    }

    public Task GoToStepAsync(int index)
    {
        if (_lifetime.IsClosed)
        {
            return Task.CompletedTask;
        }

        var clamped = Math.Clamp(index, 0, CalibrationPresets.Steps.Count - 1);
        IsMoreSlidersExpanded = false;
        StepIndex = clamped;
        SelectedSwatch = BuildSwatches(clamped);
        return _main.RunCalibrationColorAsync(Device, SelectedSwatch.Rgb, _lifetime.Token);
    }

    /// <summary>Stops driving the light (called by the page when calibration is closed from outside).</summary>
    internal void Abort() => _lifetime.TryClose();

    public void Dispose() => _lifetime.Dispose(() =>
    {
        Settings.PropertyChanged -= OnSettingsPropertyChanged;
        Device.PropertyChanged -= OnDevicePropertyChanged;
    });

    private void OnDevicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_lifetime.IsClosed)
        {
            return;
        }

        if (string.IsNullOrEmpty(e.PropertyName)
            || e.PropertyName is nameof(DeviceViewModel.State)
                or nameof(DeviceViewModel.StatusText)
                or nameof(DeviceViewModel.Address)
                or nameof(DeviceViewModel.IsAddressEmpty))
        {
            OnPropertyChanged(nameof(HasCalibrationError));
            OnPropertyChanged(nameof(CalibrationErrorText));
            OnPropertyChanged(nameof(ShowOpenConnectionAction));
        }
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_lifetime.IsClosed)
        {
            return;
        }

        if (string.IsNullOrEmpty(e.PropertyName)
            || e.PropertyName is nameof(SettingsPageViewModel.BlackThreshold)
                or nameof(SettingsPageViewModel.MinBrightnessPercent)
                or nameof(SettingsPageViewModel.SaturationPercent)
                or nameof(SettingsPageViewModel.Saturation))
        {
            OnPropertyChanged(nameof(HasGlobalChanges));
        }
    }

    private CalibrationSwatchViewModel BuildSwatches(int stepIndex)
    {
        Swatches.Clear();
        var step = CalibrationPresets.Steps[stepIndex];
        foreach (var swatch in step.Swatches)
        {
            Swatches.Add(new CalibrationSwatchViewModel(swatch, OnSwatchSelected));
        }

        var first = Swatches[0];
        first.IsSelected = true;
        OnPropertyChanged(nameof(HasMultipleSwatches));
        return first;
    }

    private void OnSwatchSelected(CalibrationSwatchViewModel swatch)
    {
        if (_lifetime.IsClosed)
        {
            return;
        }

        foreach (var item in Swatches)
        {
            item.IsSelected = ReferenceEquals(item, swatch);
        }

        SelectedSwatch = swatch;
        _ = _main.RunCalibrationColorAsync(Device, swatch.Rgb, _lifetime.Token);
    }
}
