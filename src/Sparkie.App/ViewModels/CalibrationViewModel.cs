using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sparkie.Core.Color;

namespace Sparkie.App.ViewModels;

/// <summary>One clickable reference colour swatch pill within a guided calibration step.</summary>
public sealed class CalibrationSwatchViewModel : ObservableObject
{
    private bool _isSelected;

    public CalibrationSwatchViewModel(CalibrationSwatch model, Action<CalibrationSwatchViewModel> select)
    {
        Model = model;
        SwatchBrush = new ImmutableSolidColorBrush(Color.FromRgb(model.Color.R, model.Color.G, model.Color.B));
        SelectCommand = new RelayCommand(() => select(this));
    }

    public CalibrationSwatch Model { get; }

    public string Label => Model.Label;

    public Rgb Rgb => Model.Color;

    public IBrush SwatchBrush { get; }

    public IRelayCommand SelectCommand { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

/// <summary>
/// Inline 5-step guided per-light colour calibration flow backed by <see cref="CalibrationPresets.Steps"/>.
/// Drives the selected light live with each step's reference colour through the colour pipeline so tuning
/// Warmth, Brightness, Gamma, and Red/Green/Blue sliders is immediately visible on the wall.
/// </summary>
public sealed partial class GuidedCalibrationViewModel : ObservableObject, IDisposable
{
    private readonly MainViewModel _main;
    private readonly Func<Task> _onDone;
    private readonly CancellationTokenSource _cts = new();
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
    private int _stepIndex;
    private bool _isMoreSlidersExpanded;
    private bool _closed;
    private bool _disposed;
    private CalibrationSwatchViewModel _selectedSwatch;

    public GuidedCalibrationViewModel(MainViewModel main, DeviceViewModel device, Func<Task> onDone)
    {
        _main = main;
        Device = device;
        _onDone = onDone;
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
        _selectedSwatch = BuildSwatches(0);
    }

    public DeviceViewModel Device { get; }

    public SettingsPageViewModel Settings => _main.SettingsPage;

    public ObservableCollection<CalibrationSwatchViewModel> Swatches { get; } = [];

    public int StepIndex
    {
        get => _stepIndex;
        private set
        {
            if (SetProperty(ref _stepIndex, value))
            {
                OnPropertyChanged(nameof(CurrentStep));
                OnPropertyChanged(nameof(StepHeader));
                OnPropertyChanged(nameof(Guidance));
                OnPropertyChanged(nameof(TargetControlHint));
                OnPropertyChanged(nameof(CanGoPrevious));
                OnPropertyChanged(nameof(CanGoNext));
                OnPropertyChanged(nameof(ShowWarmthControl));
                OnPropertyChanged(nameof(ShowGammaControl));
                OnPropertyChanged(nameof(ShowBrightnessControl));
                OnPropertyChanged(nameof(ShowRgbGainControls));
                OnPropertyChanged(nameof(ShowBlackLevelControls));
                OnPropertyChanged(nameof(ShowSaturationControl));
                OnPropertyChanged(nameof(ShowPrimaryLightSliders));
                OnPropertyChanged(nameof(ShowGlobalControlsSection));
                OnPropertyChanged(nameof(ShowMoreWarmthControl));
                OnPropertyChanged(nameof(ShowMoreBrightnessControl));
                OnPropertyChanged(nameof(ShowMoreRelativeBrightnessControl));
                OnPropertyChanged(nameof(ShowMoreGammaControl));
                OnPropertyChanged(nameof(ShowMoreRgbGainControls));
            }
        }
    }

    public bool IsMoreSlidersExpanded
    {
        get => _isMoreSlidersExpanded;
        set => SetProperty(ref _isMoreSlidersExpanded, value);
    }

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

    public CalibrationSwatchViewModel SelectedSwatch
    {
        get => _selectedSwatch;
        private set
        {
            if (SetProperty(ref _selectedSwatch, value))
            {
                OnPropertyChanged(nameof(ReferenceSwatchBrush));
                OnPropertyChanged(nameof(ReferenceSwatchLabel));
                OnPropertyChanged(nameof(ReferenceSwatchHex));
            }
        }
    }

    public IBrush ReferenceSwatchBrush => SelectedSwatch.SwatchBrush;

    public string ReferenceSwatchLabel => SelectedSwatch.Label;

    public string ReferenceSwatchHex => $"#{SelectedSwatch.Rgb.R:X2}{SelectedSwatch.Rgb.G:X2}{SelectedSwatch.Rgb.B:X2}";

    public Task StartAsync()
    {
        if (_closed || _disposed)
        {
            return Task.CompletedTask;
        }

        return _main.RunCalibrationColorAsync(Device, SelectedSwatch.Rgb, _cts.Token);
    }

    [RelayCommand]
    public Task PreviousStepAsync() => StepIndex > 0 ? GoToStepAsync(StepIndex - 1) : Task.CompletedTask;

    [RelayCommand]
    public Task NextStepAsync() => StepIndex < CalibrationPresets.Steps.Count - 1 ? GoToStepAsync(StepIndex + 1) : Task.CompletedTask;

    [RelayCommand]
    public void ResetToDefaults() => Device.ResetColorCalibration();

    [RelayCommand]
    public void RestoreGlobalSettings()
    {
        Settings.BlackThreshold = _initialBlackThreshold;
        Settings.MinBrightnessPercent = _initialMinBrightnessPercent;
        Settings.SaturationPercent = _initialSaturationPercent;
        OnPropertyChanged(nameof(HasGlobalChanges));
    }

    [RelayCommand]
    public Task DoneAsync() => _onDone();

    [RelayCommand]
    public Task CancelAsync()
    {
        Device.RestoreColorCalibration(
            _initialBrightness,
            _initialRelativeBrightness,
            _initialRedGain,
            _initialGreenGain,
            _initialBlueGain,
            _initialColorTemperatureK,
            _initialGamma);
        RestoreGlobalSettings();
        return _onDone();
    }

    public Task GoToStepAsync(int index)
    {
        if (_closed || _disposed)
        {
            return Task.CompletedTask;
        }

        var clamped = Math.Clamp(index, 0, CalibrationPresets.Steps.Count - 1);
        IsMoreSlidersExpanded = false;
        StepIndex = clamped;
        SelectedSwatch = BuildSwatches(clamped);
        return _main.RunCalibrationColorAsync(Device, SelectedSwatch.Rgb, _cts.Token);
    }

    /// <summary>Stops driving the light (called by the page when calibration is closed from outside).</summary>
    internal void Abort()
    {
        _closed = true;
        if (!_disposed)
        {
            _cts.Cancel();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _closed = true;
        _disposed = true;
        _cts.Cancel();
        _cts.Dispose();
        Settings.PropertyChanged -= OnSettingsPropertyChanged;
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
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
        if (_closed || _disposed)
        {
            return;
        }

        foreach (var item in Swatches)
        {
            item.IsSelected = ReferenceEquals(item, swatch);
        }

        SelectedSwatch = swatch;
        _ = _main.RunCalibrationColorAsync(Device, swatch.Rgb, _cts.Token);
    }
}
