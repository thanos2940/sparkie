using System.Runtime.CompilerServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sparkie.App.Services;
using Sparkie.Core.Capture;
using Sparkie.Core.Color;
using Sparkie.Core.Config;
using Sparkie.Core.Logging;

namespace Sparkie.App.ViewModels;

/// <summary>Capture, colour and startup settings.</summary>
public sealed partial class SettingsPageViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private string _extraLanAddresses;
    private string? _startupProblem;

    public SettingsPageViewModel(MainViewModel main)
    {
        _main = main;
        _extraLanAddresses = string.Join(Environment.NewLine, Config.ExtraLanAddresses);
        Backends = Choices.Backends.Where(b => main.Host.Platform.Capture.SupportedBackends.Contains(b.Value)).ToList();
        RefreshMonitors();
    }

    public MainViewModel Main => _main;

    public IReadOnlyList<Choice<CaptureBackendKind>> Backends { get; }

    public IReadOnlyList<Choice<int>> SampleWidths => Choices.SampleWidths;

    public IReadOnlyList<Choice<string?>> Monitors { get; private set; } = [];

    public Choice<string?> Monitor
    {
        get => Monitors.FirstOrDefault(m => m.Value == Capture.MonitorId) ?? Monitors[0];
        set => Set(Capture.MonitorId, value?.Value, v => Capture.MonitorId = v);
    }

    public Choice<CaptureBackendKind> Backend
    {
        get => Choices.Find(Backends, Capture.Backend);
        set => Set(Capture.Backend, value?.Value ?? Capture.Backend, v => Capture.Backend = v, [nameof(IsTestPattern)]);
    }

    public bool IsTestPattern => Capture.Backend is CaptureBackendKind.TestEdges or CaptureBackendKind.TestRainbow;

    public double TargetFps
    {
        get => Capture.TargetFps;
        set => Set(Capture.TargetFps, (int)Math.Clamp(Math.Round(value), 5, 120), v => Capture.TargetFps = v);
    }

    public Choice<int> SampleWidth
    {
        get => Choices.Find(SampleWidths, Capture.SampleWidth);
        set => Set(Capture.SampleWidth, value?.Value ?? Capture.SampleWidth, v => Capture.SampleWidth = v);
    }

    public bool LetterboxDetection
    {
        get => Capture.LetterboxDetection;
        set => Set(Capture.LetterboxDetection, value, v => Capture.LetterboxDetection = v);
    }

    public double Saturation
    {
        get => Color.Saturation;
        set => Set(Color.Saturation, Math.Round(value, 2), v => Color.Saturation = v);
    }

    public double Gamma
    {
        get => Color.Gamma;
        set => Set(Color.Gamma, Math.Round(value, 2), v => Color.Gamma = v);
    }

    public double BrightnessPercent
    {
        get => Math.Round(Color.Brightness * 100);
        set => Set(Color.Brightness, Math.Clamp(Math.Round(value) / 100, 0.05, 1), v => Color.Brightness = v);
    }

    public double RelativeBrightnessPercent
    {
        get => Math.Round(Color.RelativeBrightness * 100);
        set
        {
            var clamped = double.IsFinite(value) ? (float)Math.Clamp(Math.Round(value) / 100.0, 0.0, 1.0) : 0f;
            Set(Color.RelativeBrightness, clamped, v => Color.RelativeBrightness = v);
        }
    }

    public double BlackThreshold
    {
        get => Color.BlackThreshold;
        set => Set(Color.BlackThreshold, (int)Math.Round(value), v => Color.BlackThreshold = v);
    }

    public double MinBrightnessPercent
    {
        get => Math.Round(Color.MinBrightness * 100);
        set => Set(Color.MinBrightness, (float)Math.Clamp(Math.Round(value) / 100.0, 0.0, 0.25), v => Color.MinBrightness = v);
    }

    public double SmoothingMs
    {
        get => Color.SmoothingMs;
        set => Set(Color.SmoothingMs, Math.Round(value / 10) * 10, v => Color.SmoothingMs = v);
    }

    public bool AdaptiveSmoothing
    {
        get => Color.AdaptiveSmoothing;
        set => Set(Color.AdaptiveSmoothing, value, v => Color.AdaptiveSmoothing = v);
    }

    public double FastChangeThreshold
    {
        get => Color.FastChangeThreshold;
        set => Set(Color.FastChangeThreshold, (int)Math.Round(value), v => Color.FastChangeThreshold = v);
    }

    public bool StartSyncOnLaunch
    {
        get => Config.StartSyncOnLaunch;
        set => Set(Config.StartSyncOnLaunch, value, v => Config.StartSyncOnLaunch = v);
    }

    public bool StartMinimized
    {
        get => Config.StartMinimized;
        set => Set(Config.StartMinimized, value, v => Config.StartMinimized = v);
    }

    public bool MinimizeToTray
    {
        get => Config.MinimizeToTray;
        set => Set(Config.MinimizeToTray, value, v => Config.MinimizeToTray = v);
    }

    public bool CanStartWithWindows => _main.Host.Platform.Startup is not null;

    public bool StartWithWindows
    {
        get => _main.Host.Platform.Startup?.IsEnabled ?? false;
        set
        {
            if (_main.Host.Platform.Startup is not { } startup || startup.IsEnabled == value)
            {
                return;
            }

            try
            {
                startup.SetEnabled(value);
                StartupProblem = null;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidOperationException or System.Security.SecurityException)
            {
                StartupProblem = $"Couldn't change the startup setting: {ex.Message}";
            }

            OnPropertyChanged();
        }
    }

    public string? StartupProblem
    {
        get => _startupProblem;
        private set => SetProperty(ref _startupProblem, value);
    }

    /// <summary>Lights to ask directly, one IP per line: for lights on another subnet or networks that block multicast.</summary>
    public string ExtraLanAddresses
    {
        get => _extraLanAddresses;
        set
        {
            if (SetProperty(ref _extraLanAddresses, value ?? string.Empty))
            {
                Config.ExtraLanAddresses = _extraLanAddresses
                    .Split([',', ';', ' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .ToList();
                _main.Host.ApplyLanScanTargets();
                _main.ConfigChanged();
            }
        }
    }

    public string ConfigPath => _main.Host.ConfigPath;

    public string Version => typeof(SettingsPageViewModel).Assembly.GetName().Version?.ToString(3) ?? "dev";

    private AppConfig Config => _main.Host.Config;

    private CaptureSettings Capture => Config.Capture;

    private ColorSettings Color => Config.Color;

    [RelayCommand]
    private void ResetColor()
    {
        Config.Color = new ColorSettings();
        OnPropertyChanged(string.Empty);
        _main.ConfigChanged();
    }

    [RelayCommand]
    private void RefreshMonitors()
    {
        var monitors = new List<Choice<string?>> { new(null, "Main display") };
        try
        {
            monitors.AddRange(_main.Host.Platform.Capture.GetMonitors().Select(m =>
                new Choice<string?>(m.Id, $"{m.Name}: {m.Width} × {m.Height}{(m.IsPrimary ? " (main)" : string.Empty)}")));
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _main.Host.Log.Warn("Capture", "Couldn't list displays", ex);
        }

        Monitors = monitors;
        OnPropertyChanged(nameof(Monitors));
        OnPropertyChanged(nameof(Monitor));
    }

    [RelayCommand]
    private void OpenSettingsFolder() => ShellLauncher.Open(Path.GetDirectoryName(ConfigPath) ?? ConfigPath);

    private void Set<T>(T current, T value, Action<T> assign, string[]? alsoChanged = null, [CallerMemberName] string? property = null)
    {
        if (EqualityComparer<T>.Default.Equals(current, value))
        {
            return;
        }

        assign(value);
        OnPropertyChanged(property);
        foreach (var other in alsoChanged ?? [])
        {
            OnPropertyChanged(other);
        }

        _main.ConfigChanged();
    }
}
