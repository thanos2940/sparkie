using CommunityToolkit.Mvvm.ComponentModel;

namespace Sparkie.App.ViewModels;

/// <summary>Identifies a specific active global banner or queued notice source.</summary>
public enum NoticeKind
{
    None,
    ConfigSave,
    UiException,
    SyncStartError,
    CaptureError,
    UpdateInProgress,
    UpdateOutcomeFailed,
    PowerOffFailed,
    CapturePaused,
    LanListen,
    ConfigLoad,
    UpdateOutcomeRetryable,
    AllLightsDisabled,
    NoLightsConfigured,
    UpdateAvailable,
    UpdateOutcomeInstalled,
    General,
}

/// <summary>Represents a lower-priority notice queued behind the active top banner.</summary>
public sealed partial class QueuedBannerItem : ObservableObject
{
    public QueuedBannerItem(MainViewModel owner, NoticeKind kind)
    {
        Owner = owner;
        Kind = kind;
    }

    /// <summary>Owning main view model exposing parameterized notice commands.</summary>
    public MainViewModel Owner { get; }

    /// <summary>Notice source kind used as the command parameter for per-row actions.</summary>
    public NoticeKind Kind { get; }

    public bool IsUpdateBanner => Kind is NoticeKind.UpdateInProgress or NoticeKind.UpdateAvailable;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsInfo), nameof(IsSuccess), nameof(IsWarning), nameof(IsError))]
    public partial BannerSeverity Severity { get; private set; }

    public bool IsInfo => Severity == BannerSeverity.Info;

    public bool IsSuccess => Severity == BannerSeverity.Success;

    public bool IsWarning => Severity == BannerSeverity.Warning;

    public bool IsError => Severity == BannerSeverity.Error;

    [ObservableProperty]
    public partial string Title { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string Caption { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string Message { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial bool CanInstallUpdates { get; private set; }

    [ObservableProperty]
    public partial bool IsWaitingToInstall { get; private set; }

    [ObservableProperty]
    public partial bool HasReleaseNotes { get; private set; }

    [ObservableProperty]
    public partial double DownloadProgressPercent { get; set; }

    [ObservableProperty]
    public partial string? UpdateError { get; private set; }

    [ObservableProperty]
    public partial bool ShowUpdateError { get; private set; }

    [ObservableProperty]
    public partial bool CanRetry { get; internal set; }

    [ObservableProperty]
    public partial string RetryText { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsRetrying { get; set; }

    [ObservableProperty]
    public partial bool ShowOpenLightsAction { get; private set; }

    [ObservableProperty]
    public partial bool ShowReenableLightsAction { get; private set; }

    [ObservableProperty]
    public partial bool ShowLogAction { get; private set; }

    [ObservableProperty]
    public partial bool ShowChooseTargetAction { get; private set; }

    public void Update(
        BannerSeverity severity,
        string title,
        string caption,
        string message,
        bool canInstallUpdates,
        bool isWaitingToInstall,
        bool hasReleaseNotes,
        double downloadProgressPercent,
        string? updateError,
        bool showUpdateError,
        bool canRetry,
        string retryText,
        bool isRetrying,
        bool showOpenLightsAction,
        bool showLogAction,
        bool showChooseTargetAction = false,
        bool showReenableLightsAction = false)
    {
        Severity = severity;
        Title = title;
        Caption = caption;
        Message = message;
        CanInstallUpdates = canInstallUpdates;
        IsWaitingToInstall = isWaitingToInstall;
        HasReleaseNotes = hasReleaseNotes;
        DownloadProgressPercent = downloadProgressPercent;
        UpdateError = updateError;
        ShowUpdateError = showUpdateError;
        CanRetry = canRetry;
        RetryText = retryText;
        IsRetrying = isRetrying;
        ShowOpenLightsAction = showOpenLightsAction;
        ShowReenableLightsAction = showReenableLightsAction;
        ShowLogAction = showLogAction;
        ShowChooseTargetAction = showChooseTargetAction;
    }
}
