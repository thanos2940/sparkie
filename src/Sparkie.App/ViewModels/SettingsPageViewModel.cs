using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Runtime.CompilerServices;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sparkie.App.Services;
using Sparkie.Core.Capture;
using Sparkie.Core.Color;
using Sparkie.Core.Config;
using Sparkie.Core.Logging;

namespace Sparkie.App.ViewModels;

/// <summary>Capture, colour and startup settings.</summary>
public sealed partial class SettingsPageViewModel : ViewModelBase, IDisposable
{
    private readonly MainViewModel _main;
    private readonly Func<string, ShellLaunchResult>? _openFolder;
    private readonly object _windowRefreshLock = new();
    private CancellationTokenSource? _windowRefreshCts;
    private int _windowRefreshGeneration;
    private int _backupRefreshGeneration;
    private bool _windowRefreshInFlight;
    private bool _windowRefreshPending;
    private bool _autoSelectFirstWindowOnRefresh;
    private bool _isRefreshingWindows;
    private bool _hasCompletedWindowScan;
    private bool _syncingWindows;
    private bool _disposed;
    private string _extraLanAddresses;
    private string[] _invalidLanAddresses = [];
    private readonly List<Choice<CaptureBackendKind>> _allSupportedBackends;
    private CaptureBackendKind _lastLiveBackend = CaptureBackendKind.Auto;
    private CaptureBackendKind _savedDisplayBackend;
    private bool _isUpdatingTargetKind;
    private ColorSettings? _colorResetSnapshot;
    private AppConfig? _stagedImportConfig;
    private string? _stagedImportFileName;
    private AppConfig? _lastImportUndoSnapshot;
    private string? _lastImportedFileName;
    private bool _showRestoreInStatusBanner;
    private SyncPresetKind _lastNotifiedPreset;
    private float _lastNonZeroSceneAdaptation = ColorSettings.DefaultSceneAdaptation;

    public SettingsPageViewModel(MainViewModel main, Func<string, ShellLaunchResult>? openFolder = null)
    {
        _main = main;
        _openFolder = openFolder;
        StartupProblem = main.Host.Platform.Startup?.StartupProblem;
        _extraLanAddresses = string.Join(Environment.NewLine, Config.ExtraLanAddresses);
        _invalidLanAddresses = FindInvalidLanAddresses(Config.ExtraLanAddresses);
        _allSupportedBackends = Choices.Backends.Where(b => main.Host.Platform.Capture.SupportedBackends.Contains(b.Value)).ToList();
        _savedDisplayBackend = ResolveSavedDisplayBackend();
        Backends = new ObservableCollection<Choice<CaptureBackendKind>>(BuildBackendsForTarget(Capture.TargetKind));
        _lastLiveBackend = IsTestPatternBackend(Capture.Backend) ? CaptureBackendKind.Auto : Capture.Backend;
        _lastNotifiedPreset = SyncPresets.Detect(Color);
        _lastNonZeroSceneAdaptation = Color.SceneAdaptation > 0f ? Color.SceneAdaptation : ColorSettings.DefaultSceneAdaptation;
        RefreshMonitors();
        SeedWindows();
        if (Capture.TargetKind == CaptureTargetKind.Window)
        {
            RequestWindowRefresh(autoSelectFirstIfUnset: false);
        }

        RefreshBackupAvailability();
    }

    [ObservableProperty]
    public partial bool ShowAdvancedCapture { get; set; }

    /// <summary>Raised when navigation targets the Screen capture section at the top of Settings.</summary>
    public event Action? ScrollToCaptureRequested;

    /// <summary>Requests the Settings view to scroll back to the Screen capture card.</summary>
    public void RequestScrollToCapture() => ScrollToCaptureRequested?.Invoke();

    [ObservableProperty]
    public partial bool ShowAdvancedColour { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFolderError))]
    public partial string? FolderError { get; private set; }

    public bool HasFolderError => !string.IsNullOrWhiteSpace(FolderError);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasConfigTransferStatus))]
    [NotifyPropertyChangedFor(nameof(ShowPlainConfigTransferStatus))]
    [NotifyPropertyChangedFor(nameof(ShowStatusRestoreButton))]
    [NotifyPropertyChangedFor(nameof(ShowActionBarRestoreButton))]
    public partial string? ConfigTransferStatus { get; private set; }

    public bool HasConfigTransferStatus => !string.IsNullOrWhiteSpace(ConfigTransferStatus);

    public bool ShowPlainConfigTransferStatus => HasConfigTransferStatus && !CanUndoImport;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasConfigTransferError))]
    public partial string? ConfigTransferError { get; private set; }

    public bool HasConfigTransferError => !string.IsNullOrWhiteSpace(ConfigTransferError);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingTransfer))]
    [NotifyPropertyChangedFor(nameof(ShowImportUndoBanner))]
    [NotifyPropertyChangedFor(nameof(ShowBannerRestoreButton))]
    [NotifyPropertyChangedFor(nameof(ShowActionBarRestoreButton))]
    public partial bool HasPendingImport { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingTransfer))]
    [NotifyPropertyChangedFor(nameof(PendingTransferConfirmText))]
    [NotifyPropertyChangedFor(nameof(PendingTransferBackupNote))]
    [NotifyPropertyChangedFor(nameof(ShowImportUndoBanner))]
    [NotifyPropertyChangedFor(nameof(ShowBannerRestoreButton))]
    [NotifyPropertyChangedFor(nameof(ShowActionBarRestoreButton))]
    public partial bool HasPendingRestore { get; private set; }

    public bool HasPendingTransfer => HasPendingImport || HasPendingRestore;

    public string PendingTransferConfirmText => HasPendingRestore ? "Restore settings" : "Replace settings";

    public string PendingTransferBackupNote => HasPendingRestore
        ? "Your current settings will be saved to backup so you can switch back."
        : "Your current setup will be saved to a timestamped backup and can be undone in one click.";

    [ObservableProperty]
    public partial string PendingImportTitle { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string PendingImportCurrentSummary { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string PendingImportIncomingSummary { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string? PendingImportLightsSummary { get; private set; }

    [ObservableProperty]
    public partial string? PendingImportCaptureSummary { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowImportUndoBanner))]
    [NotifyPropertyChangedFor(nameof(ShowBannerRestoreButton))]
    [NotifyPropertyChangedFor(nameof(ShowPlainConfigTransferStatus))]
    [NotifyPropertyChangedFor(nameof(ShowActionBarRestoreButton))]
    public partial bool CanUndoImport { get; private set; }

    public bool ShowImportUndoBanner => CanUndoImport && !HasPendingTransfer;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowStatusRestoreButton))]
    [NotifyPropertyChangedFor(nameof(ShowBannerRestoreButton))]
    [NotifyPropertyChangedFor(nameof(ShowActionBarRestoreButton))]
    public partial bool CanRestoreBackup { get; private set; }

    public bool ShowStatusRestoreButton => CanRestoreBackup && HasConfigTransferStatus && _showRestoreInStatusBanner;

    public bool ShowBannerRestoreButton => ShowStatusRestoreButton && !ShowImportUndoBanner;

    public bool ShowActionBarRestoreButton => CanRestoreBackup && !ShowImportUndoBanner && !ShowStatusRestoreButton && !HasPendingRestore;

    public IAsyncRelayCommand ConfirmImportSettingsCommand => ConfirmImportCommand;

    public IRelayCommand CancelPendingImportCommand => CancelImportCommand;

    /// <summary>Injectable file-picker delegate for Export settings (wired to Avalonia StorageProvider by the view, or stubbed in tests).</summary>
    internal Func<Task<string?>>? PickExportPathAsync { get; set; }

    /// <summary>Injectable file-picker delegate for Import settings (wired to Avalonia StorageProvider by the view, or stubbed in tests).</summary>
    internal Func<Task<string?>>? PickImportPathAsync { get; set; }

    public MainViewModel Main => _main;

    public ObservableCollection<Choice<CaptureBackendKind>> Backends { get; }

    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Exposed as an instance property for Avalonia compiled bindings.")]
    public IReadOnlyList<Choice<int>> SampleWidths => Choices.SampleWidths;

    public IReadOnlyList<Choice<string?>> Monitors { get; private set; } = [];

    public Choice<string?> Monitor
    {
        get => Monitors.FirstOrDefault(m => m.Value == Capture.MonitorId) ?? Monitors[0];
        set => Set(Capture.MonitorId, value?.Value, v => Capture.MonitorId = v);
    }

    public CaptureTargetKind TargetKind
    {
        get => Capture.TargetKind;
        set
        {
            if (Capture.TargetKind == value)
            {
                return;
            }

            _isUpdatingTargetKind = true;
            try
            {
                Capture.TargetKind = value;

                if (value == CaptureTargetKind.Window)
                {
                    _savedDisplayBackend = Capture.Backend;
                    Capture.DisplayBackend = Capture.Backend;
                    if (!IsWindowSupportedBackend(Capture.Backend) &&
                        _allSupportedBackends.Any(b => b.Value == CaptureBackendKind.WindowsGraphicsCapture))
                    {
                        Capture.Backend = CaptureBackendKind.WindowsGraphicsCapture;
                        OnPropertyChanged(nameof(Backend));
                    }

                    SyncBackendsCollection(BuildBackendsForTarget(value));
                    RequestWindowRefresh(autoSelectFirstIfUnset: true);
                }
                else
                {
                    CancelPendingWindowRefresh();
                    SyncBackendsCollection(BuildBackendsForTarget(value));
                    Capture.Backend = _savedDisplayBackend;
                    Capture.DisplayBackend = _savedDisplayBackend;
                    OnPropertyChanged(nameof(Backend));
                }

                OnPropertyChanged();
                OnPropertyChanged(nameof(IsDisplayTarget));
                OnPropertyChanged(nameof(IsWindowTarget));
                OnPropertyChanged(nameof(Backend));
                OnPropertyChanged(nameof(IsTestPattern));
                OnPropertyChanged(nameof(CanExitTestPattern));
                OnPropertyChanged(nameof(IsCaptureSourceEnabled));
                OnPropertyChanged(nameof(CanSelectWindow));
                OnPropertyChanged(nameof(ShowWindowEmptyState));
                OnPropertyChanged(nameof(IsRefreshingActiveTarget));
                OnPropertyChanged(nameof(ActiveTargetRefreshButtonText));
                OnPropertyChanged(nameof(CaptureMethodCaption));
                OnPropertyChanged(nameof(HasCaptureMethodCaption));
                OnPropertyChanged(nameof(Window));
            }
            finally
            {
                _isUpdatingTargetKind = false;
            }

            OnModelChanged();
        }
    }

    /// <summary>For a two-way bound RadioButton: setting false is ignored so the other button decides.</summary>
    public bool IsDisplayTarget
    {
        get => TargetKind == CaptureTargetKind.Display;
        set
        {
            if (value)
            {
                TargetKind = CaptureTargetKind.Display;
            }
        }
    }

    /// <summary>For a two-way bound RadioButton: setting false is ignored so the other button decides.</summary>
    public bool IsWindowTarget
    {
        get => TargetKind == CaptureTargetKind.Window;
        set
        {
            if (value)
            {
                TargetKind = CaptureTargetKind.Window;
            }
        }
    }

    public IReadOnlyList<Choice<WindowDescriptor?>> Windows { get; private set; } = [];

    public bool HasWindows { get; private set; }

    public bool IsRefreshingWindows => _isRefreshingWindows;

    public bool HasCompletedWindowScan => _hasCompletedWindowScan;

    public bool IsRefreshingActiveTarget => IsWindowTarget && _isRefreshingWindows;

    public string WindowRefreshButtonText => _isRefreshingWindows ? "Scanning..." : "Refresh";

    public string ActiveTargetRefreshButtonText => IsRefreshingActiveTarget ? "Scanning..." : "Refresh";

    public bool ShowWindowEmptyState => IsWindowTarget && _hasCompletedWindowScan && !_isRefreshingWindows && !HasWindows;

    public string CaptureMethodCaption => IsTestPattern
        ? "Using test pattern"
        : IsWindowTarget
            ? "Using Windows Graphics Capture"
            : string.Empty;

    public bool HasCaptureMethodCaption => !string.IsNullOrEmpty(CaptureMethodCaption);

    public Choice<WindowDescriptor?> Window
    {
        get => _syncingWindows ? null! : FindSelectedWindowChoice();
        set
        {
            var selected = value?.Value;
            if (selected is null)
            {
                return;
            }

            if (Capture.WindowHandle == selected.Handle &&
                string.Equals(Capture.WindowProcessName, selected.ProcessName, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Capture.WindowTitle, selected.Title, StringComparison.Ordinal))
            {
                return;
            }

            Capture.WindowHandle = selected.Handle;
            Capture.WindowProcessName = selected.ProcessName;
            Capture.WindowTitle = selected.Title;
            OnPropertyChanged();
            OnModelChanged();
        }
    }

    public Choice<CaptureBackendKind> Backend
    {
        get => Choices.Find(Backends, Capture.Backend);
        set
        {
            if (value is null || _isUpdatingTargetKind)
            {
                return;
            }

            var next = value.Value;
            if (!IsTestPatternBackend(next))
            {
                _lastLiveBackend = next;
            }
            else if (!IsTestPatternBackend(Capture.Backend))
            {
                _lastLiveBackend = Capture.Backend;
            }

            if (TargetKind == CaptureTargetKind.Display)
            {
                _savedDisplayBackend = next;
                Capture.DisplayBackend = next;
            }

            Set(
                Capture.Backend,
                next,
                v => Capture.Backend = v,
                [
                    nameof(IsTestPattern),
                    nameof(CanExitTestPattern),
                    nameof(IsCaptureSourceEnabled),
                    nameof(CanSelectWindow),
                    nameof(CaptureMethodCaption),
                    nameof(HasCaptureMethodCaption),
                ]);
        }
    }

    public bool IsTestPattern => IsTestPatternBackend(Capture.Backend);

    public bool CanExitTestPattern => IsTestPattern && FirstLiveBackend is not null;

    public bool IsCaptureSourceEnabled => !IsTestPattern;

    public bool CanSelectWindow => !IsTestPattern && HasWindows;

    public bool CanUndoColorReset => _colorResetSnapshot is not null;

    private Choice<CaptureBackendKind>? FirstLiveBackend =>
        Backends.FirstOrDefault(b => b.Value == CaptureBackendKind.Auto)
        ?? Backends.FirstOrDefault(b => !IsTestPatternBackend(b.Value));

    private static bool IsTestPatternBackend(CaptureBackendKind kind) =>
        kind is CaptureBackendKind.TestEdges or CaptureBackendKind.TestRainbow;

    private static bool IsWindowSupportedBackend(CaptureBackendKind kind) =>
        kind is CaptureBackendKind.WindowsGraphicsCapture or CaptureBackendKind.TestRainbow or CaptureBackendKind.TestEdges;

    private bool IsSupportedBackend(CaptureBackendKind kind) =>
        _allSupportedBackends.Any(b => b.Value == kind);

    private CaptureBackendKind ResolveSavedDisplayBackend()
    {
        if (Capture.DisplayBackend is { } saved && IsSupportedBackend(saved))
        {
            return saved;
        }

        if (Capture.TargetKind == CaptureTargetKind.Display)
        {
            return Capture.Backend;
        }

        if (IsSupportedBackend(CaptureBackendKind.Auto))
        {
            return CaptureBackendKind.Auto;
        }

        return _allSupportedBackends.Count > 0
            ? _allSupportedBackends[0].Value
            : Capture.Backend;
    }

    private List<Choice<CaptureBackendKind>> BuildBackendsForTarget(CaptureTargetKind targetKind)
    {
        if (targetKind != CaptureTargetKind.Window)
        {
            return _allSupportedBackends;
        }

        var windowBackends = _allSupportedBackends.Where(b => IsWindowSupportedBackend(b.Value)).ToList();
        return windowBackends.Count > 0 ? windowBackends : _allSupportedBackends;
    }

    private void SyncBackendsCollection(List<Choice<CaptureBackendKind>> desired)
    {
        for (var i = Backends.Count - 1; i >= 0; i--)
        {
            if (!desired.Contains(Backends[i]))
            {
                Backends.RemoveAt(i);
            }
        }

        for (var i = 0; i < desired.Count; i++)
        {
            if (i >= Backends.Count || !Equals(Backends[i], desired[i]))
            {
                Backends.Insert(i, desired[i]);
            }
        }
    }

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
        set => SetColor(Color.Saturation, Math.Round(value, 2), v => Color.Saturation = v, [nameof(SaturationPercent)]);
    }

    /// <summary>Saturation as a percentage (50..200) for the friendly slider; the stored multiplier is unchanged.</summary>
    public double SaturationPercent
    {
        get => Math.Round(Saturation * 100);
        set
        {
            if (double.IsFinite(value))
            {
                Saturation = Math.Clamp(value, 50, 200) / 100;
            }
        }
    }

    /// <summary>Part: each segment follows the screen area beside it. All: every light shows the screen's average colour.</summary>
    public SyncMode SyncMode
    {
        get => Color.SyncMode;
        set => SetColor(Color.SyncMode, value, v => Color.SyncMode = v, [nameof(IsPartMode), nameof(IsAllMode), nameof(SyncModeCaption)]);
    }

    /// <summary>For a two-way bound RadioButton: setting false is ignored so the other button decides.</summary>
    public bool IsPartMode
    {
        get => SyncMode == SyncMode.Part;
        set
        {
            if (value)
            {
                SyncMode = SyncMode.Part;
            }
        }
    }

    /// <summary>For a two-way bound RadioButton: setting false is ignored so the other button decides.</summary>
    public bool IsAllMode
    {
        get => SyncMode == SyncMode.All;
        set
        {
            if (value)
            {
                SyncMode = SyncMode.All;
            }
        }
    }

    public string SyncModeCaption => SyncMode == SyncMode.All
        ? "Every light shows the screen's average colour."
        : "Each segment follows the part of the screen beside it.";

    /// <summary>How each screen zone picks its colour: Faithful (Natural), Balanced, or Vivid.</summary>
    public ColorExtractionMode ExtractionMode
    {
        get => Color.ExtractionMode;
        set => SetColor(
            Color.ExtractionMode,
            value,
            v => Color.ExtractionMode = v,
            [
                nameof(IsFaithfulExtraction),
                nameof(IsBalancedExtraction),
                nameof(IsVividExtraction),
                nameof(ExtractionModeDescription),
            ]);
    }

    public bool IsFaithfulExtraction
    {
        get => ExtractionMode == ColorExtractionMode.Faithful;
        set
        {
            if (value)
            {
                ExtractionMode = ColorExtractionMode.Faithful;
            }
        }
    }

    public bool IsBalancedExtraction
    {
        get => ExtractionMode == ColorExtractionMode.Balanced;
        set
        {
            if (value)
            {
                ExtractionMode = ColorExtractionMode.Balanced;
            }
        }
    }

    public bool IsVividExtraction
    {
        get => ExtractionMode == ColorExtractionMode.Vivid;
        set
        {
            if (value)
            {
                ExtractionMode = ColorExtractionMode.Vivid;
            }
        }
    }

    public string ExtractionModeDescription => ExtractionMode switch
    {
        ColorExtractionMode.Balanced => "Follows the main colours.",
        ColorExtractionMode.Vivid => "Picks out the boldest colours.",
        _ => "Blends everything on screen.",
    };

    /// <summary>Quick toggle on Live sync: turns scene adaptation on (restoring last non-zero strength or 50%) or off (0%).</summary>
    public bool IsSceneAdaptationEnabled
    {
        get => Color.SceneAdaptation > 0f;
        set
        {
            if (value == IsSceneAdaptationEnabled)
            {
                return;
            }

            var next = value
                ? (_lastNonZeroSceneAdaptation > 0f ? _lastNonZeroSceneAdaptation : ColorSettings.DefaultSceneAdaptation)
                : 0f;
            SetColor(Color.SceneAdaptation, next, v => Color.SceneAdaptation = v, [nameof(SceneAdaptationPercent)]);
        }
    }

    /// <summary>Scene adaptation strength (0..100%) in Advanced colour tuning.</summary>
    public double SceneAdaptationPercent
    {
        get => Math.Round(Color.SceneAdaptation * 100);
        set
        {
            var clamped = double.IsFinite(value) ? (float)Math.Clamp(Math.Round(value) / 100.0, 0.0, 1.0) : 0f;
            if (clamped > 0f)
            {
                _lastNonZeroSceneAdaptation = clamped;
            }

            SetColor(Color.SceneAdaptation, clamped, v => Color.SceneAdaptation = v, [nameof(IsSceneAdaptationEnabled)]);
        }
    }

    /// <summary>LED vibrance boost (0..100%) in Advanced colour tuning.</summary>
    public double VibrancePercent
    {
        get => Math.Round(Color.Vibrance * 100);
        set
        {
            var clamped = double.IsFinite(value) ? (float)Math.Clamp(Math.Round(value) / 100.0, 0.0, 1.0) : 0f;
            SetColor(Color.Vibrance, clamped, v => Color.Vibrance = v);
        }
    }

    /// <summary>Scene-cut blend-speed boost (0..100%) in Advanced colour tuning.</summary>
    public double SceneCutBoostPercent
    {
        get => Math.Round(Color.SceneCutBoost * 100);
        set
        {
            var clamped = double.IsFinite(value) ? (float)Math.Clamp(Math.Round(value) / 100.0, 0.0, 1.0) : 0f;
            SetColor(Color.SceneCutBoost, clamped, v => Color.SceneCutBoost = v);
        }
    }

    public double Gamma
    {
        get => Color.Gamma;
        set => SetColor(Color.Gamma, Math.Round(value, 2), v => Color.Gamma = v);
    }

    public double BrightnessPercent
    {
        get => Math.Round(Color.Brightness * 100);
        set => SetColor(Color.Brightness, Math.Clamp(Math.Round(value) / 100, 0.05, 1), v => Color.Brightness = v);
    }

    public double RelativeBrightnessPercent
    {
        get => Math.Round(Color.RelativeBrightness * 100);
        set
        {
            var clamped = double.IsFinite(value) ? (float)Math.Clamp(Math.Round(value) / 100.0, 0.0, 1.0) : 0f;
            SetColor(Color.RelativeBrightness, clamped, v => Color.RelativeBrightness = v);
        }
    }

    public double BlackThreshold
    {
        get => Color.BlackThreshold;
        set => SetColor(Color.BlackThreshold, (int)Math.Round(value), v => Color.BlackThreshold = v);
    }

    public double MinBrightnessPercent
    {
        get => Math.Round(Color.MinBrightness * 100);
        set => SetColor(Color.MinBrightness, (float)Math.Clamp(Math.Round(value) / 100.0, 0.0, 0.25), v => Color.MinBrightness = v);
    }

    /// <summary>
    /// Reaction speed, 0 (smooth) .. 100 (instant), mapped onto <see cref="ColorConfig.SmoothingMs"/>. It writes the
    /// smoothing time directly (to 0.1 ms) so the slider moves smoothly without coarse step jumps.
    /// </summary>
    public double ReactionSpeed
    {
        get => ReactionSpeedScale.FromSmoothingMs(Color.SmoothingMs);
        set => SetColor(Color.SmoothingMs, ReactionSpeedScale.ToSmoothingMs(value), v => Color.SmoothingMs = v, [nameof(ReactionSpeedText)]);
    }

    /// <summary>Calm, Balanced, Fast or Instant.</summary>
    public string ReactionSpeedText => ReactionSpeedScale.Describe(ReactionSpeed);

    /// <summary>Smooth blend: every change fades with an eased start and finish, like Govee's own sync.</summary>
    public bool IsBlendTransition
    {
        get => Color.Transition == TransitionStyle.Blend;
        set => SetTransition(value ? TransitionStyle.Blend : TransitionStyle.Responsive);
    }

    /// <summary>Responsive: adaptive smoothing and instant scene cuts.</summary>
    public bool IsResponsiveTransition
    {
        get => Color.Transition == TransitionStyle.Responsive;
        set
        {
            if (value)
            {
                SetTransition(TransitionStyle.Responsive);
            }
        }
    }

    private void SetTransition(TransitionStyle style) =>
        SetColor(Color.Transition, style, v => Color.Transition = v, [nameof(IsBlendTransition), nameof(IsResponsiveTransition)], nameof(IsBlendTransition));

    /// <summary>
    /// "Ignore small changes", 0 (follow every change) .. 100 (only big changes start a fade), mapped quadratically onto
    /// <see cref="ColorSettings.BlendDeadband"/> so the low end, where noise lives, gets most of the slider.
    /// </summary>
    public double IgnoreSmallChanges
    {
        get => Math.Round(100 * Math.Sqrt(Math.Clamp(Color.BlendDeadband, 0f, ColorSettings.MaxBlendDeadband) / ColorSettings.MaxBlendDeadband), 1);
        set
        {
            var p = double.IsFinite(value) ? Math.Clamp(value, 0, 100) / 100 : 0;
            var deadband = (float)Math.Round(ColorSettings.MaxBlendDeadband * p * p, 4);
            SetColor(Color.BlendDeadband, deadband, v => Color.BlendDeadband = v, [nameof(IgnoreSmallChangesText)]);
        }
    }

    /// <summary>Off, Low, Medium or Strong.</summary>
    public string IgnoreSmallChangesText => IgnoreSmallChanges switch
    {
        < 1 => "Off",
        < 45 => "Low",
        < 75 => "Medium",
        _ => "Strong",
    };

    public bool AdaptiveSmoothing
    {
        get => Color.AdaptiveSmoothing;
        set => SetColor(Color.AdaptiveSmoothing, value, v => Color.AdaptiveSmoothing = v);
    }

    public double FastChangeThreshold
    {
        get => Color.FastChangeThreshold;
        set => SetColor(Color.FastChangeThreshold, (int)Math.Round(value), v => Color.FastChangeThreshold = v);
    }

    public double ChromaWeightPercent
    {
        get => Math.Round(Color.ChromaWeight * 100);
        set
        {
            var clamped = double.IsFinite(value) ? (float)Math.Clamp(Math.Round(value) / 100.0, 0.0, 1.0) : 0f;
            SetColor(Color.ChromaWeight, clamped, v => Color.ChromaWeight = v);
        }
    }

    public double SpatialBlendPercent
    {
        get => Math.Round(Color.SpatialBlend * 100);
        set
        {
            var clamped = double.IsFinite(value) ? (float)Math.Clamp(Math.Round(value) / 100.0, 0.0, 1.0) : 0f;
            SetColor(Color.SpatialBlend, clamped, v => Color.SpatialBlend = v);
        }
    }

    public double EdgeInsetPercent
    {
        get => Math.Round(Color.EdgeInset * 100);
        set
        {
            var clamped = double.IsFinite(value) ? (float)Math.Clamp(Math.Round(value) / 100.0, 0.0, 0.10) : 0f;
            SetColor(Color.EdgeInset, clamped, v => Color.EdgeInset = v);
        }
    }

    public bool EyeComfortDamping
    {
        get => Color.EyeComfortDamping;
        set => SetColor(Color.EyeComfortDamping, value, v => Color.EyeComfortDamping = v);
    }

    public SyncPresetKind ActivePreset => SyncPresets.Detect(Color);

    public bool IsMoviePreset => ActivePreset == SyncPresetKind.Movie;

    public bool IsGamePreset => ActivePreset == SyncPresetKind.Game;

    public bool IsRelaxPreset => ActivePreset == SyncPresetKind.Relax;

    public bool IsAccuratePreset => ActivePreset == SyncPresetKind.Accurate;

    public bool IsCustomPreset => ActivePreset == SyncPresetKind.Custom;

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

    public bool CheckForUpdatesOnLaunch
    {
        get => Config.CheckForUpdatesOnLaunch;
        set => Set(Config.CheckForUpdatesOnLaunch, value, v => Config.CheckForUpdatesOnLaunch = v);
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

    [ObservableProperty]
    public partial string? StartupProblem { get; private set; }

    /// <summary>Lights to ask directly, one IP per line: for lights on another subnet or networks that block multicast.</summary>
    public string ExtraLanAddresses
    {
        get => _extraLanAddresses;
        set
        {
            if (SetProperty(ref _extraLanAddresses, value ?? string.Empty))
            {
                var tokens = _extraLanAddresses
                    .Split([',', ';', ' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .ToList();
                Config.ExtraLanAddresses = tokens;
                _invalidLanAddresses = FindInvalidLanAddresses(tokens);
                OnPropertyChanged(nameof(InvalidLanAddresses));
                OnPropertyChanged(nameof(HasInvalidLanAddresses));
                OnPropertyChanged(nameof(ExtraLanAddressesWarning));
                _main.Host.ApplyLanScanTargets();
                _main.ConfigChanged(rebuildLayers: false);
            }
        }
    }

    /// <summary>Tokens in <see cref="ExtraLanAddresses"/> that are not valid IPv4 or IPv6 addresses.</summary>
    public IReadOnlyList<string> InvalidLanAddresses => _invalidLanAddresses;

    public bool HasInvalidLanAddresses => _invalidLanAddresses.Length > 0;

    public string? ExtraLanAddressesWarning => _invalidLanAddresses.Length switch
    {
        0 => null,
        1 => $"Ignored invalid IP address: {_invalidLanAddresses[0]} (enter IPv4 or IPv6 addresses, one per line).",
        _ => $"Ignored invalid IP addresses: {string.Join(", ", _invalidLanAddresses)} (enter IPv4 or IPv6 addresses, one per line).",
    };

    private static string[] FindInvalidLanAddresses(IEnumerable<string> tokens) =>
        tokens
            .Select(t => t.Trim())
            .Where(t => t.Length > 0 && !IPAddress.TryParse(t, out _))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    public string ConfigPath => _main.Host.ConfigPath;

    public bool IsPortableConfig => _main.Host.IsPortableConfig;

    public bool IsCustomConfigDirectory => _main.Host.ConfigSource != ConfigDirectorySource.Default;

    public string ConfigModeBadgeText => _main.Host.ConfigSource switch
    {
        ConfigDirectorySource.PortableMarker or ConfigDirectorySource.SiblingConfig => "Portable mode",
        ConfigDirectorySource.CommandLine => "Custom folder",
        _ => string.Empty,
    };

    public string ConfigModeCaption => _main.Host.ConfigSource switch
    {
        ConfigDirectorySource.PortableMarker => "Portable mode is active (sparkie.portable found next to Sparkie).",
        ConfigDirectorySource.SiblingConfig => "Portable mode is active (config.json found next to Sparkie).",
        ConfigDirectorySource.CommandLine => "Using custom settings folder from --config-dir.",
        _ => string.Empty,
    };

    public bool HasConfigModeCaption => !string.IsNullOrWhiteSpace(ConfigModeCaption);

    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Exposed as an instance property for Avalonia compiled bindings.")]
    public string Version => typeof(SettingsPageViewModel).Assembly.GetName().Version?.ToString(3) ?? "dev";

    private AppConfig Config => _main.Host.Config;

    private CaptureSettings Capture => Config.Capture;

    private ColorSettings Color => Config.Color;

    [RelayCommand]
    private void ApplyPreset(SyncPresetKind kind)
    {
        _colorResetSnapshot = null;
        SyncPresets.Apply(Color, kind);
        if (Color.SceneAdaptation > 0f)
        {
            _lastNonZeroSceneAdaptation = Color.SceneAdaptation;
        }

        _lastNotifiedPreset = SyncPresets.Detect(Color);
        OnPropertyChanged(string.Empty);
        _main.ConfigChanged(rebuildLayers: false);
    }

    [RelayCommand]
    private void ResetColor()
    {
        _colorResetSnapshot = Color.Clone();
        Color.ResetAdvancedDefaults();
        _lastNotifiedPreset = SyncPresets.Detect(Color);
        OnPropertyChanged(string.Empty);
        _main.ConfigChanged(rebuildLayers: false);
    }

    [RelayCommand]
    private void UndoColorReset()
    {
        if (_colorResetSnapshot is null)
        {
            return;
        }

        Config.Color = _colorResetSnapshot.Clone();
        _colorResetSnapshot = null;
        if (Color.SceneAdaptation > 0f)
        {
            _lastNonZeroSceneAdaptation = Color.SceneAdaptation;
        }

        _lastNotifiedPreset = SyncPresets.Detect(Color);
        OnPropertyChanged(string.Empty);
        _main.ConfigChanged(rebuildLayers: false);
    }

    [RelayCommand]
    private void UseLiveScreen()
    {
        var target = !IsTestPatternBackend(_lastLiveBackend) && Backends.Any(b => b.Value == _lastLiveBackend)
            ? _lastLiveBackend
            : FirstLiveBackend?.Value ?? CaptureBackendKind.Auto;
        _lastLiveBackend = target;
        if (TargetKind == CaptureTargetKind.Display)
        {
            _savedDisplayBackend = target;
            Capture.DisplayBackend = target;
        }

        Set(
            Capture.Backend,
            target,
            v => Capture.Backend = v,
            [
                nameof(IsTestPattern),
                nameof(CanExitTestPattern),
                nameof(IsCaptureSourceEnabled),
                nameof(CanSelectWindow),
                nameof(CaptureMethodCaption),
                nameof(HasCaptureMethodCaption),
            ],
            nameof(Backend));
    }

    [RelayCommand]
    private void SwitchToDisplay() => TargetKind = CaptureTargetKind.Display;

    [RelayCommand]
    private void RefreshActiveTarget()
    {
        if (IsWindowTarget)
        {
            RefreshWindows();
        }
        else
        {
            RefreshMonitors();
        }
    }

    private void SetColor<T>(T current, T value, Action<T> assign, string[]? alsoChanged = null, [CallerMemberName] string? property = null)
    {
        if (EqualityComparer<T>.Default.Equals(current, value))
        {
            return;
        }

        ClearColorResetSnapshot();
        Set(current, value, assign, alsoChanged, property);
    }

    private void ClearColorResetSnapshot()
    {
        if (_colorResetSnapshot is null)
        {
            return;
        }

        _colorResetSnapshot = null;
        OnPropertyChanged(nameof(CanUndoColorReset));
    }

    [RelayCommand]
    public void RefreshMonitors()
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
    public void RefreshWindows() => RequestWindowRefresh(autoSelectFirstIfUnset: false);

    internal void RefreshWindowsIfIdle()
    {
        lock (_windowRefreshLock)
        {
            if (_disposed || _windowRefreshInFlight)
            {
                return;
            }
        }

        RequestWindowRefresh(autoSelectFirstIfUnset: false);
    }

    public void Dispose()
    {
        lock (_windowRefreshLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _windowRefreshGeneration++;
            _backupRefreshGeneration++;
            _windowRefreshPending = false;
            _autoSelectFirstWindowOnRefresh = false;
            _windowRefreshCts?.Cancel();
            _windowRefreshCts?.Dispose();
            _windowRefreshCts = null;
        }

        _isRefreshingWindows = false;
    }

    private void SeedWindows() => ApplyWindowChoices([]);

    private void RequestWindowRefresh(bool autoSelectFirstIfUnset)
    {
        int generation;
        CancellationToken token;
        lock (_windowRefreshLock)
        {
            if (_disposed)
            {
                return;
            }

            _autoSelectFirstWindowOnRefresh |= autoSelectFirstIfUnset;
            if (_windowRefreshInFlight)
            {
                _windowRefreshPending = true;
                generation = 0;
                token = CancellationToken.None;
            }
            else
            {
                _windowRefreshInFlight = true;
                _windowRefreshPending = false;
                generation = ++_windowRefreshGeneration;
                _windowRefreshCts?.Cancel();
                _windowRefreshCts?.Dispose();
                _windowRefreshCts = new CancellationTokenSource();
                token = _windowRefreshCts.Token;
            }
        }

        SetIsRefreshingWindows(true);

        if (generation != 0)
        {
            _ = RefreshWindowsAsync(generation, token);
        }
    }

    private void CancelPendingWindowRefresh()
    {
        lock (_windowRefreshLock)
        {
            if (_disposed)
            {
                return;
            }

            _windowRefreshGeneration++;
            _windowRefreshPending = false;
            _autoSelectFirstWindowOnRefresh = false;
            _windowRefreshCts?.Cancel();
            _windowRefreshCts?.Dispose();
            _windowRefreshCts = null;
        }

        SetIsRefreshingWindows(false);
    }

    private void SetIsRefreshingWindows(bool refreshing)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplyIsRefreshingWindowsOnUiThread(refreshing);
        }
        else
        {
            Dispatcher.UIThread.Post(() => ApplyIsRefreshingWindowsOnUiThread(refreshing));
        }
    }

    private void ApplyIsRefreshingWindowsOnUiThread(bool refreshing)
    {
        lock (_windowRefreshLock)
        {
            if (_disposed)
            {
                return;
            }
        }

        if (_isRefreshingWindows == refreshing)
        {
            return;
        }

        _isRefreshingWindows = refreshing;
        if (refreshing && !HasWindows)
        {
            UpdateEmptyWindowPlaceholder();
        }

        NotifyWindowRefreshStateChanged();
        OnPropertyChanged(nameof(ShowWindowEmptyState));
    }

    private void NotifyWindowRefreshStateChanged()
    {
        OnPropertyChanged(nameof(IsRefreshingWindows));
        OnPropertyChanged(nameof(IsRefreshingActiveTarget));
        OnPropertyChanged(nameof(WindowRefreshButtonText));
        OnPropertyChanged(nameof(ActiveTargetRefreshButtonText));
    }

    private void UpdateEmptyWindowPlaceholder()
    {
        var placeholder = GetEmptyWindowPlaceholderText();
        if (Windows.Count == 1 && Windows[0].Value is null && string.Equals(Windows[0].Label, placeholder, StringComparison.Ordinal))
        {
            return;
        }

        Windows = [new Choice<WindowDescriptor?>(null, placeholder)];
        _syncingWindows = true;
        try
        {
            OnPropertyChanged(nameof(Windows));
            OnPropertyChanged(nameof(Window));
        }
        finally
        {
            _syncingWindows = false;
        }

        OnPropertyChanged(nameof(Window));
    }

    private string GetEmptyWindowPlaceholderText() =>
        !_hasCompletedWindowScan || _isRefreshingWindows
            ? "Scanning open windows..."
            : "No capturable windows found";

    private async Task RefreshWindowsAsync(int generation, CancellationToken token)
    {
        try
        {
            while (true)
            {
                var discovered = await Task.Run(FetchWindowsSafe, CancellationToken.None).ConfigureAwait(false);

                var shouldPost = false;
                var capturedGeneration = generation;
                lock (_windowRefreshLock)
                {
                    if (_disposed)
                    {
                        _windowRefreshInFlight = false;
                        return;
                    }

                    if (_windowRefreshPending)
                    {
                        _windowRefreshPending = false;
                        generation = ++_windowRefreshGeneration;
                        _windowRefreshCts?.Cancel();
                        _windowRefreshCts?.Dispose();
                        _windowRefreshCts = new CancellationTokenSource();
                        token = _windowRefreshCts.Token;
                        continue;
                    }

                    if (!token.IsCancellationRequested && generation == _windowRefreshGeneration)
                    {
                        shouldPost = true;
                    }

                    _windowRefreshInFlight = false;
                }

                if (shouldPost)
                {
                    Dispatcher.UIThread.Post(() => ApplyRefreshedWindows(discovered, capturedGeneration));
                }
                else
                {
                    Dispatcher.UIThread.Post(ClearIsRefreshingIfIdle);
                }

                return;
            }
        }
        catch
        {
            lock (_windowRefreshLock)
            {
                _windowRefreshInFlight = false;
            }

            Dispatcher.UIThread.Post(ClearIsRefreshingIfIdle);
            throw;
        }
    }

    private void ClearIsRefreshingIfIdle()
    {
        lock (_windowRefreshLock)
        {
            if (_disposed || _windowRefreshInFlight)
            {
                return;
            }
        }

        ApplyIsRefreshingWindowsOnUiThread(false);
    }

    private IReadOnlyList<WindowDescriptor> FetchWindowsSafe()
    {
        try
        {
            return _main.Host.Platform.Capture.GetWindows();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _main.Host.Log.Warn("Capture", "Couldn't list windows", ex);
            return [];
        }
    }

    private void ApplyRefreshedWindows(IReadOnlyList<WindowDescriptor> discovered, int generation)
    {
        bool autoSelectFirst;
        bool stillInFlight;
        lock (_windowRefreshLock)
        {
            if (_disposed || generation != _windowRefreshGeneration)
            {
                return;
            }

            autoSelectFirst = _autoSelectFirstWindowOnRefresh;
            _autoSelectFirstWindowOnRefresh = false;
            stillInFlight = _windowRefreshInFlight;
        }

        var completedChanged = !_hasCompletedWindowScan;
        var refreshingChanged = _isRefreshingWindows != stillInFlight;
        _hasCompletedWindowScan = true;
        _isRefreshingWindows = stillInFlight;

        ApplyWindowChoices(discovered);

        if (completedChanged)
        {
            OnPropertyChanged(nameof(HasCompletedWindowScan));
        }

        if (refreshingChanged)
        {
            NotifyWindowRefreshStateChanged();
        }

        var modelChanged = false;
        if (autoSelectFirst &&
            Capture.TargetKind == CaptureTargetKind.Window &&
            Capture.WindowHandle == 0 &&
            string.IsNullOrWhiteSpace(Capture.WindowTitle) &&
            Windows.FirstOrDefault(w => w.Value is not null)?.Value is { } firstWindow)
        {
            Capture.WindowHandle = firstWindow.Handle;
            Capture.WindowProcessName = firstWindow.ProcessName;
            Capture.WindowTitle = firstWindow.Title;
            modelChanged = true;
        }

        // Replacing ItemsSource causes Avalonia's ComboBox to clear SelectedItem to null;
        // notify null first so the TwoWay binding always pushes the resolved choice back.
        _syncingWindows = true;
        try
        {
            OnPropertyChanged(nameof(Windows));
            OnPropertyChanged(nameof(HasWindows));
            OnPropertyChanged(nameof(CanSelectWindow));
            OnPropertyChanged(nameof(ShowWindowEmptyState));
            OnPropertyChanged(nameof(Window));
        }
        finally
        {
            _syncingWindows = false;
        }

        OnPropertyChanged(nameof(Window));
        if (modelChanged)
        {
            OnModelChanged();
        }
    }

    private void ApplyWindowChoices(IReadOnlyList<WindowDescriptor> discovered)
    {
        var choices = new List<Choice<WindowDescriptor?>>(discovered.Count + 1);
        foreach (var window in discovered)
        {
            choices.Add(new Choice<WindowDescriptor?>(window, window.Label));
        }

        if ((Capture.WindowHandle != 0 || !string.IsNullOrWhiteSpace(Capture.WindowTitle)) &&
            !choices.Any(c => MatchesCaptureWindow(c.Value)))
        {
            var savedTitle = string.IsNullOrWhiteSpace(Capture.WindowTitle) ? "Saved window" : Capture.WindowTitle;
            var saved = new WindowDescriptor(
                Capture.WindowHandle,
                savedTitle,
                Capture.WindowProcessName ?? string.Empty,
                0,
                0);
            choices.Insert(0, new Choice<WindowDescriptor?>(saved, $"{saved.Label} (not open)"));
        }

        HasWindows = choices.Count > 0;
        if (choices.Count == 0)
        {
            choices.Add(new Choice<WindowDescriptor?>(null, GetEmptyWindowPlaceholderText()));
        }

        Windows = choices;
        OnPropertyChanged(nameof(Windows));
        OnPropertyChanged(nameof(HasWindows));
        OnPropertyChanged(nameof(CanSelectWindow));
        OnPropertyChanged(nameof(ShowWindowEmptyState));
        OnPropertyChanged(nameof(Window));
    }

    private Choice<WindowDescriptor?> FindSelectedWindowChoice()
    {
        var exact = Windows.FirstOrDefault(c => MatchesCaptureWindow(c.Value));
        return exact ?? Windows[0];
    }

    private bool MatchesCaptureWindow(WindowDescriptor? window)
    {
        if (window is null)
        {
            return false;
        }

        if (Capture.WindowHandle != 0 && window.Handle == Capture.WindowHandle)
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(Capture.WindowTitle) &&
            string.Equals(window.Title, Capture.WindowTitle, StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(Capture.WindowProcessName) ||
             string.Equals(window.ProcessName, Capture.WindowProcessName, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    [RelayCommand]
    private void OpenSettingsFolder()
    {
        var folder = Path.GetDirectoryName(ConfigPath) ?? ConfigPath;
        var result = (_openFolder ?? _main.OpenShell)(folder);
        if (result.Succeeded)
        {
            FolderError = null;
            return;
        }

        var reason = string.IsNullOrWhiteSpace(result.ErrorMessage) ? "Unknown error" : result.ErrorMessage;
        FolderError = $"Couldn't open settings folder ({folder}): {reason}";
        _main.Host.Log.Warn("Settings", FolderError);
    }

    [RelayCommand]
    private void DismissFolderError() => FolderError = null;

    [RelayCommand]
    private void DismissConfigTransferStatus()
    {
        ClearImportUndo();
        _showRestoreInStatusBanner = false;
        ConfigTransferStatus = null;
        OnPropertyChanged(nameof(ShowStatusRestoreButton));
        OnPropertyChanged(nameof(ShowBannerRestoreButton));
        OnPropertyChanged(nameof(ShowActionBarRestoreButton));
    }

    [RelayCommand]
    private void DismissConfigTransferError() => ConfigTransferError = null;

    [RelayCommand]
    private async Task ExportSettingsAsync()
    {
        if (PickExportPathAsync is null)
        {
            ConfigTransferStatus = null;
            ConfigTransferError = "File picker is unavailable.";
            return;
        }

        string? destinationPath;
        try
        {
            destinationPath = await PickExportPathAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        {
            ConfigTransferStatus = null;
            ConfigTransferError = "Couldn't open the save dialog. Open the log for details.";
            _main.Host.Log.Warn("Settings", ConfigTransferError, ex);
            return;
        }

        if (string.IsNullOrWhiteSpace(destinationPath))
        {
            return;
        }

        if (_main.HasPendingSave)
        {
            await _main.FlushSaveAsync();
        }

        var snapshot = _main.Host.Config.Clone();
        var (exported, error) = await Task.Run(() =>
        {
            var ok = _main.Host.ExportConfig(destinationPath, snapshot, out var err);
            return (ok, err);
        });
        if (exported)
        {
            ClearImportUndo();
            _showRestoreInStatusBanner = false;
            ConfigTransferError = null;
            ConfigTransferStatus = $"Settings exported to {Path.GetFileName(destinationPath)}.";
            OnPropertyChanged(nameof(ShowStatusRestoreButton));
            OnPropertyChanged(nameof(ShowActionBarRestoreButton));
        }
        else
        {
            _showRestoreInStatusBanner = false;
            ConfigTransferStatus = null;
            ConfigTransferError = error;
            OnPropertyChanged(nameof(ShowStatusRestoreButton));
            OnPropertyChanged(nameof(ShowActionBarRestoreButton));
        }
    }

    [RelayCommand]
    private async Task ImportSettingsAsync()
    {
        ClearPendingTransfer();

        if (PickImportPathAsync is null)
        {
            ClearImportUndo();
            _showRestoreInStatusBanner = false;
            ConfigTransferStatus = null;
            ConfigTransferError = "File picker is unavailable.";
            await RefreshBackupAvailabilityAsync();
            return;
        }

        string? sourcePath;
        try
        {
            sourcePath = await PickImportPathAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        {
            ClearImportUndo();
            _showRestoreInStatusBanner = false;
            ConfigTransferStatus = null;
            ConfigTransferError = "Couldn't open the file dialog. Open the log for details.";
            _main.Host.Log.Warn("Settings", ConfigTransferError, ex);
            await RefreshBackupAvailabilityAsync();
            return;
        }

        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            return;
        }

        var (loaded, candidate, error) = await Task.Run(() =>
        {
            var ok = ConfigStore.TryLoadForImport(sourcePath, out var cfg, out var err);
            return (ok, cfg, err);
        });
        if (!loaded || candidate is null)
        {
            _main.Host.Log.Warn("Settings", $"Couldn't read settings from {sourcePath}: {error}");
            ClearImportUndo();
            _showRestoreInStatusBanner = false;
            ConfigTransferStatus = null;
            ConfigTransferError = error;
            await RefreshBackupAvailabilityAsync();
            return;
        }

        var fileName = Path.GetFileName(sourcePath);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            fileName = "selected file";
        }

        _stagedImportConfig = candidate;
        _stagedImportFileName = fileName;
        PendingImportTitle = $"Replace current settings with {fileName}?";
        PendingImportCurrentSummary = $"Current: {FormatConfigSummary(_main.Host.Config)}";
        PendingImportIncomingSummary = $"Incoming: {FormatConfigSummary(candidate)}";
        PendingImportLightsSummary = BuildLightsSummary(Config, candidate);
        PendingImportCaptureSummary = BuildCaptureSummary(Config, candidate);
        _showRestoreInStatusBanner = false;
        ConfigTransferError = null;
        ConfigTransferStatus = null;
        HasPendingImport = true;
        await RefreshBackupAvailabilityAsync();
    }

    [RelayCommand]
    private async Task ConfirmImportAsync()
    {
        if (HasPendingRestore)
        {
            await ExecuteRestoreBackupAsync();
            return;
        }

        if (_stagedImportConfig is null)
        {
            return;
        }

        var stagedConfig = _stagedImportConfig;
        var fileName = _stagedImportFileName ?? "selected file";

        if (_main.HasPendingSave)
        {
            await _main.FlushSaveAsync();
        }

        var previousSnapshot = _main.Host.Config.Clone();
        var (imported, backupPath, error) = await Task.Run(() =>
        {
            var ok = _main.Host.ImportConfig(stagedConfig, fileName, out var bak, out var err);
            return (ok, bak, err);
        });
        if (!imported)
        {
            _showRestoreInStatusBanner = false;
            ConfigTransferError = error;
            await RefreshBackupAvailabilityAsync();
            return;
        }

        ClearPendingTransfer();
        await _main.ReloadFromHostConfigAsync();

        _lastImportUndoSnapshot = previousSnapshot;
        _lastImportedFileName = fileName;
        ConfigTransferError = null;
        _showRestoreInStatusBanner = backupPath is not null;
        await RefreshBackupAvailabilityAsync();
        ConfigTransferStatus = backupPath is not null
            ? $"Imported settings from {fileName}. Your previous settings were saved to {Path.GetFileName(backupPath)}."
            : $"Imported settings from {fileName}.";
        CanUndoImport = true;
        OnPropertyChanged(nameof(ShowStatusRestoreButton));
        OnPropertyChanged(nameof(ShowBannerRestoreButton));
        OnPropertyChanged(nameof(ShowActionBarRestoreButton));
    }

    [RelayCommand]
    private void CancelImport() => ClearPendingTransfer();

    [RelayCommand]
    private async Task UndoImportAsync()
    {
        if (_lastImportUndoSnapshot is null)
        {
            return;
        }

        var snapshot = _lastImportUndoSnapshot;
        var undoneFile = _lastImportedFileName;
        var (restored, error) = await Task.Run(() =>
        {
            var ok = _main.Host.RestoreConfig(snapshot, out var err);
            return (ok, err);
        });
        if (!restored)
        {
            ConfigTransferError = error;
            return;
        }

        ClearPendingTransfer();
        ClearImportUndo();
        _showRestoreInStatusBanner = false;
        await _main.ReloadFromHostConfigAsync();

        ConfigTransferError = null;
        await RefreshBackupAvailabilityAsync();
        ConfigTransferStatus = string.IsNullOrWhiteSpace(undoneFile)
            ? "Restored your previous settings."
            : $"Restored your previous settings (undid {undoneFile}).";
        OnPropertyChanged(nameof(ShowStatusRestoreButton));
        OnPropertyChanged(nameof(ShowBannerRestoreButton));
        OnPropertyChanged(nameof(ShowActionBarRestoreButton));
    }

    [RelayCommand]
    private void DismissImportUndo() => DismissConfigTransferStatus();

    [RelayCommand]
    private async Task RestoreBackupSettingsAsync()
    {
        ClearPendingTransfer();
        var backupPath = _main.Host.LatestBackupConfigPath;
        var (loaded, previewConfig, error) = await Task.Run(() =>
        {
            if (backupPath is null || !File.Exists(backupPath))
            {
                return (false, (AppConfig?)null, "No previous settings backup was found.");
            }

            var ok = ConfigStore.TryLoadForImport(backupPath, out var cfg, out var err);
            return ok
                ? (true, cfg, (string?)null)
                : (false, (AppConfig?)null, $"Previous settings backup is invalid: {err}");
        });
        if (!loaded || previewConfig is null || backupPath is null)
        {
            _main.Host.Log.Warn("Settings", $"Couldn't read settings from {backupPath ?? _main.Host.BackupConfigPath}: {error}");
            _showRestoreInStatusBanner = false;
            ConfigTransferStatus = null;
            ConfigTransferError = error;
            await RefreshBackupAvailabilityAsync();
            return;
        }

        PendingImportTitle = $"Restore previous settings from {Path.GetFileName(backupPath)}?";
        PendingImportCurrentSummary = $"Current: {FormatConfigSummary(_main.Host.Config)}";
        PendingImportIncomingSummary = $"Incoming: {FormatConfigSummary(previewConfig)}";
        PendingImportLightsSummary = BuildLightsSummary(Config, previewConfig);
        PendingImportCaptureSummary = BuildCaptureSummary(Config, previewConfig);
        HasPendingRestore = true;
        _showRestoreInStatusBanner = false;
        ConfigTransferError = null;
        ConfigTransferStatus = null;
        await RefreshBackupAvailabilityAsync();
    }

    private async Task ExecuteRestoreBackupAsync()
    {
        ClearPendingTransfer();

        if (_main.HasPendingSave)
        {
            await _main.FlushSaveAsync();
        }

        var (restored, error) = await Task.Run(() =>
        {
            var ok = _main.Host.RestoreBackupConfig(out var err);
            return (ok, err);
        });
        if (!restored)
        {
            _showRestoreInStatusBanner = false;
            ConfigTransferStatus = null;
            ConfigTransferError = error;
            await RefreshBackupAvailabilityAsync();
            return;
        }

        ClearImportUndo();
        _showRestoreInStatusBanner = false;
        await _main.ReloadFromHostConfigAsync();
        ConfigTransferError = null;
        await RefreshBackupAvailabilityAsync();
        ConfigTransferStatus = "Previous settings restored from backup.";
        OnPropertyChanged(nameof(ShowStatusRestoreButton));
        OnPropertyChanged(nameof(ShowBannerRestoreButton));
        OnPropertyChanged(nameof(ShowActionBarRestoreButton));
    }

    private void ClearImportUndo()
    {
        _lastImportUndoSnapshot = null;
        _lastImportedFileName = null;
        CanUndoImport = false;
    }

    private static string FormatConfigSummary(AppConfig config)
    {
        var lightCount = config.Devices.Count;
        var roomCount = config.Devices
            .Select(static d => (d.Room ?? string.Empty).Trim())
            .Where(static r => r.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        var lightsLabel = lightCount == 1 ? "1 light" : $"{lightCount} lights";
        var roomsLabel = roomCount == 1 ? "1 room" : $"{roomCount} rooms";
        var captureLabel = config.Capture.TargetKind == CaptureTargetKind.Window
            ? "Window capture"
            : "Display capture";

        return $"{lightsLabel}, {roomsLabel}, {captureLabel} ({config.Capture.TargetFps} FPS)";
    }

    public void ReloadFromConfig()
    {
        _colorResetSnapshot = null;
        ClearPendingTransfer();
        _extraLanAddresses = string.Join(Environment.NewLine, Config.ExtraLanAddresses);
        _invalidLanAddresses = FindInvalidLanAddresses(Config.ExtraLanAddresses);
        _savedDisplayBackend = ResolveSavedDisplayBackend();
        _lastLiveBackend = IsTestPatternBackend(Capture.Backend) ? CaptureBackendKind.Auto : Capture.Backend;
        _lastNotifiedPreset = SyncPresets.Detect(Color);

        _isUpdatingTargetKind = true;
        try
        {
            SyncBackendsCollection(BuildBackendsForTarget(Capture.TargetKind));
        }
        finally
        {
            _isUpdatingTargetKind = false;
        }
        RefreshMonitors();
        CancelPendingWindowRefresh();
        SeedWindows();
        if (Capture.TargetKind == CaptureTargetKind.Window)
        {
            RequestWindowRefresh(autoSelectFirstIfUnset: false);
        }

        RefreshBackupAvailability();
        OnPropertyChanged(string.Empty);
    }

    private void ClearPendingTransfer()
    {
        _stagedImportConfig = null;
        _stagedImportFileName = null;
        HasPendingImport = false;
        HasPendingRestore = false;
        PendingImportTitle = string.Empty;
        PendingImportCurrentSummary = string.Empty;
        PendingImportIncomingSummary = string.Empty;
        PendingImportLightsSummary = null;
        PendingImportCaptureSummary = null;
    }

    private void RefreshBackupAvailability() => _ = RefreshBackupAvailabilityAsync();

    private async Task RefreshBackupAvailabilityAsync()
    {
        int generation;
        lock (_windowRefreshLock)
        {
            if (_disposed)
            {
                return;
            }

            generation = ++_backupRefreshGeneration;
        }

        var hasValidBackup = await Task.Run(() => _main.Host.HasValidBackupConfig()).ConfigureAwait(false);

        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplyBackupAvailability(hasValidBackup, generation);
            return;
        }

        var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                ApplyBackupAvailability(hasValidBackup, generation);
            }
            finally
            {
                applied.TrySetResult();
            }
        });
        await applied.Task.ConfigureAwait(false);
    }

    private void ApplyBackupAvailability(bool hasValidBackup, int generation)
    {
        lock (_windowRefreshLock)
        {
            if (_disposed || generation != _backupRefreshGeneration)
            {
                return;
            }
        }

        CanRestoreBackup = hasValidBackup;
        OnPropertyChanged(nameof(ShowStatusRestoreButton));
        OnPropertyChanged(nameof(ShowActionBarRestoreButton));
    }

    private static string BuildLightsSummary(AppConfig current, AppConfig imported)
    {
        var rooms = imported.Devices
            .Select(d => d.Room?.Trim())
            .Where(r => !string.IsNullOrEmpty(r))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(4)
            .ToList();
        var roomsSuffix = rooms.Count > 0 ? $" ({string.Join(", ", rooms)})" : string.Empty;
        return $"Lights: {FormatLightCount(current.Devices.Count)} → {FormatLightCount(imported.Devices.Count)}{roomsSuffix}";
    }

    private static string FormatLightCount(int count) =>
        count == 1 ? "1 light" : $"{count} lights";

    private static string BuildCaptureSummary(AppConfig current, AppConfig imported) =>
        $"Screen capture: {FormatCaptureSummary(current.Capture)} → {FormatCaptureSummary(imported.Capture)}";

    private static string FormatCaptureSummary(CaptureSettings capture)
    {
        var target = capture.TargetKind == CaptureTargetKind.Window ? "Window" : "Display";
        return $"{target} ({FormatBackendName(capture.Backend)})";
    }

    private static string FormatBackendName(CaptureBackendKind backend) => backend switch
    {
        CaptureBackendKind.Auto => "Auto",
        CaptureBackendKind.DesktopDuplication => "Desktop Duplication",
        CaptureBackendKind.WindowsGraphicsCapture => "Windows Graphics Capture",
        CaptureBackendKind.Gdi => "GDI",
        CaptureBackendKind.TestRainbow => "Test pattern: rainbow",
        CaptureBackendKind.TestEdges => "Test pattern: coloured edges",
        _ => backend.ToString(),
    };

    protected override void OnModelChanged()
    {
        var detectedPreset = SyncPresets.Detect(Color);
        if (detectedPreset != _lastNotifiedPreset)
        {
            _lastNotifiedPreset = detectedPreset;
            OnPropertyChanged(nameof(ActivePreset));
            OnPropertyChanged(nameof(IsMoviePreset));
            OnPropertyChanged(nameof(IsGamePreset));
            OnPropertyChanged(nameof(IsRelaxPreset));
            OnPropertyChanged(nameof(IsAccuratePreset));
            OnPropertyChanged(nameof(IsCustomPreset));
        }

        _main.ConfigChanged(rebuildLayers: false);
    }
}
