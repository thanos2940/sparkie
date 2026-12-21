using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Sparkie.App.Services;
using Sparkie.Core.Logging;
using Sparkie.Core.Updates;

namespace Sparkie.App.ViewModels;

/// <summary>
/// Updates: found on GitHub Releases, downloaded in the background, and installed in place of this Sparkie.exe by
/// restarting into them, or quietly when Sparkie quits. The banner asks only once there's something to do.
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>The first automatic check, soon after Sparkie opens.</summary>
    public static readonly TimeSpan FirstUpdateCheck = TimeSpan.FromSeconds(2.5);

    /// <summary>Then twice a day, for a Sparkie that stays open in the tray.</summary>
    public static readonly TimeSpan UpdateCheckInterval = TimeSpan.FromHours(12);

    private UpdateRelease? _availableUpdate;
    private bool _updateBannerDismissed;
    private bool _isCheckingForUpdates;
    private bool _isDownloadingUpdate;
    private bool _isWaitingToInstall;
    private bool _downloadFailed;
    private double _downloadProgressPercent;
    private string? _updateStatusText;
    private string? _updateError;
    private string? _stagedUpdatePath;
    private bool _updateNeedsPermission;
    private CancellationTokenSource? _updateCts;
    private DispatcherTimer? _updateCheckTimer;
    private Task? _activeUpdateCheckTask;

    /// <summary>The update is downloaded and Restart &amp; update was chosen: Sparkie closes so it can be installed.</summary>
    public event Action? RestartForUpdateRequested;

    public static Version CurrentVersion { get; } = GitHubReleaseClient.CurrentAppVersion(typeof(MainViewModel).Assembly);

    public UpdateRelease? AvailableUpdate
    {
        get => _availableUpdate;
        private set
        {
            if (SetProperty(ref _availableUpdate, value))
            {
                OnPropertyChanged(nameof(HasAvailableUpdate));
                OnPropertyChanged(nameof(HasReleaseNotes));
                OnPropertyChanged(nameof(ShowInstallUpdateButton));
                OnUpdateStateChanged();
            }
        }
    }

    public bool HasAvailableUpdate => AvailableUpdate is not null;

    public bool HasReleaseNotes => AvailableUpdate is { ReleasePageUrl.Length: > 0 };

    /// <summary>This copy can replace itself (the published Sparkie.exe on Windows).</summary>
    public bool CanInstallUpdates => Host.Updater.CanInstall;

    public bool ShowInstallUpdateButton => HasAvailableUpdate && CanInstallUpdates;

    public bool UpdateBannerDismissed
    {
        get => _updateBannerDismissed;
        private set
        {
            if (SetProperty(ref _updateBannerDismissed, value))
            {
                OnPropertyChanged(nameof(ShowUpdateBanner));
                RefreshNotice();
            }
        }
    }

    /// <summary>
    /// Shown once there's something to do: the update is downloaded, it's downloading because Restart &amp; update was
    /// chosen, the download failed, or this copy can't download it at all. A download in the background is quiet.
    /// </summary>
    public bool ShowUpdateBanner =>
        HasAvailableUpdate && !UpdateBannerDismissed &&
        (IsUpdateReadyToInstall || IsWaitingToInstall || DownloadFailed || !CanInstallUpdates);

    public string UpdateBannerTitle => AvailableUpdate is not { } update
        ? string.Empty
        : IsUpdateReadyToInstall
            ? $"Sparkie {VersionText(update.Version)} is ready to install"
            : IsWaitingToInstall
                ? $"Downloading Sparkie {VersionText(update.Version)}…"
                : $"Sparkie {VersionText(update.Version)} is available";

    public string UpdateBannerCaption =>
        !CanInstallUpdates
            ? "This copy of Sparkie can't replace itself. The release page has the new Sparkie.exe."
            : IsWaitingToInstall
                ? "Sparkie restarts by itself once it's downloaded."
                : !IsUpdateReadyToInstall
                    ? "Restart & update downloads it, then installs it in a few seconds."
                    : _updateNeedsPermission
                        ? "Sparkie closes, updates and opens again where you left off. Windows asks for permission first, because Sparkie's folder is protected."
                        : "Sparkie closes, updates and opens again where you left off, in a few seconds. Later installs it when you quit Sparkie.";

    /// <summary>The tray menu's entry, shown once the update is downloaded.</summary>
    public string TrayUpdateText => AvailableUpdate is { } update ? $"Restart and update to {VersionText(update.Version)}" : string.Empty;

    public bool IsCheckingForUpdates
    {
        get => _isCheckingForUpdates;
        private set => SetProperty(ref _isCheckingForUpdates, value);
    }

    public bool IsDownloadingUpdate
    {
        get => _isDownloadingUpdate;
        private set => SetProperty(ref _isDownloadingUpdate, value);
    }

    /// <summary>Restart &amp; update was chosen before the download finished: the banner shows it coming.</summary>
    public bool IsWaitingToInstall
    {
        get => _isWaitingToInstall;
        private set
        {
            if (SetProperty(ref _isWaitingToInstall, value))
            {
                OnUpdateStateChanged();
            }
        }
    }

    public bool DownloadFailed
    {
        get => _downloadFailed;
        private set
        {
            if (SetProperty(ref _downloadFailed, value))
            {
                OnUpdateStateChanged();
            }
        }
    }

    public double DownloadProgressPercent
    {
        get => _downloadProgressPercent;
        private set => SetProperty(ref _downloadProgressPercent, value);
    }

    public string? UpdateStatusText
    {
        get => _updateStatusText;
        private set
        {
            if (SetProperty(ref _updateStatusText, value))
            {
                OnPropertyChanged(nameof(HasUpdateStatus));
            }
        }
    }

    public bool HasUpdateStatus => !string.IsNullOrWhiteSpace(UpdateStatusText);

    public string? UpdateError
    {
        get => _updateError;
        private set
        {
            if (SetProperty(ref _updateError, value))
            {
                OnPropertyChanged(nameof(HasUpdateError));
                RefreshNotice();
            }
        }
    }

    public bool HasUpdateError => !string.IsNullOrWhiteSpace(UpdateError);

    /// <summary>The downloaded, verified new Sparkie.exe, waiting to be installed.</summary>
    public string? StagedUpdatePath
    {
        get => _stagedUpdatePath;
        private set
        {
            if (SetProperty(ref _stagedUpdatePath, value))
            {
                OnPropertyChanged(nameof(IsUpdateReadyToInstall));
                OnUpdateStateChanged();
            }
        }
    }

    public bool IsUpdateReadyToInstall => !string.IsNullOrEmpty(StagedUpdatePath);

    /// <summary>Checks soon after start-up and twice a day after that, while automatic checks are on in Settings.</summary>
    public void StartAutomaticUpdateChecks()
    {
        if (_updateCheckTimer is not null || _disposed)
        {
            return;
        }

        _updateCheckTimer = new DispatcherTimer { Interval = FirstUpdateCheck };
        _updateCheckTimer.Tick += OnUpdateCheckTick;
        _updateCheckTimer.Start();
    }

    [RelayCommand]
    private Task CheckForUpdates() => CheckForUpdatesAsync(silent: false);

    /// <summary>Asks GitHub Releases for a newer Sparkie and, when there is one, downloads it in the background.</summary>
    /// <param name="silent">An automatic check: nothing is shown while it checks, and a failure is only logged.</param>
    public async Task CheckForUpdatesAsync(bool silent = false)
    {
        if (IsCheckingForUpdates || _disposed)
        {
            return;
        }

        var checkTask = CheckForUpdatesCoreAsync(silent);
        _activeUpdateCheckTask = checkTask;
        try
        {
            await checkTask;
        }
        finally
        {
            if (ReferenceEquals(_activeUpdateCheckTask, checkTask))
            {
                _activeUpdateCheckTask = null;
            }
        }
    }

    private async Task CheckForUpdatesCoreAsync(bool silent)
    {
        IsCheckingForUpdates = true;
        if (!silent)
        {
            UpdateError = null;
            UpdateStatusText = "Checking for updates…";
        }

        try
        {
            var result = await Host.Updates.CheckForUpdateAsync(CurrentVersion);
            if (_disposed)
            {
                return;
            }

            if (result.IsUpdateAvailable && result.Release is { } release)
            {
                OfferUpdate(release, silent);
            }
            else if (!silent)
            {
                UpdateStatusText = $"You're up to date ({VersionText(CurrentVersion)}).";
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException or System.Text.Json.JsonException)
        {
            if (silent)
            {
                Host.Log.Debug(Source, $"Automatic update check skipped: {ex.Message}");
            }
            else
            {
                UpdateStatusText = null;
                UpdateError = $"Couldn't check for updates: {ex.Message}";
            }
        }
        finally
        {
            IsCheckingForUpdates = false;
        }
    }

    /// <summary>Restart &amp; update: Sparkie closes, the new version is put in its place and opens where this one was.</summary>
    [RelayCommand]
    private async Task InstallUpdateAsync()
    {
        if (AvailableUpdate is not { } release || !CanInstallUpdates || _disposed)
        {
            return;
        }

        if (StagedUpdatePath is { } staged && File.Exists(staged))
        {
            RestartForUpdateRequested?.Invoke();
            return;
        }

        // Not downloaded yet (or the download went missing): show it coming, then restart.
        StagedUpdatePath = null;
        UpdateBannerDismissed = false;
        IsWaitingToInstall = true;
        if (!IsDownloadingUpdate)
        {
            await DownloadUpdateAsync(release);
        }
    }

    /// <summary>What's new: the release page, only when asked. Installing never needs it.</summary>
    [RelayCommand]
    private void OpenReleaseNotes()
    {
        if (AvailableUpdate is { ReleasePageUrl.Length: > 0 } release)
        {
            ShellLauncher.Open(release.ReleasePageUrl);
        }
    }

    /// <summary>Later: the download carries on, and the update installs when Sparkie quits.</summary>
    [RelayCommand]
    private void DismissUpdateBanner()
    {
        IsWaitingToInstall = false;
        UpdateBannerDismissed = true;
    }

    /// <summary>
    /// The ticket that installs the downloaded update as Sparkie closes, taken before sync stops so Sparkie opens again as
    /// it was. Null when nothing is ready, or when installing on quit would need Windows to ask for permission: that
    /// waits for Restart &amp; update, when the person is there to say yes.
    /// </summary>
    public UpdateTicket? TakeUpdateTicket(bool restart)
    {
        if (!CanInstallUpdates || AvailableUpdate is not { } release || StagedUpdatePath is not { } staged || !File.Exists(staged))
        {
            return null;
        }

        if (!restart && Host.Updater.NeedsPermission)
        {
            return null;
        }

        return Host.Updater.TicketFor(staged, CurrentVersion, release.Version, restart, startHidden: !IsWindowVisible, resumeSync: IsSyncing);
    }

    /// <summary>The installer couldn't be started, so Sparkie stays open as it was.</summary>
    public void UpdateCouldNotStart(string reason)
    {
        UpdateError = $"Couldn't start the update: {reason}";
        UpdateBannerDismissed = false;
    }

    /// <summary>Says how the update that started this Sparkie went (the installer leaves word of it, read once).</summary>
    public void ShowUpdateOutcome(UpdateOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        if (outcome.Status == UpdateInstallStatus.Installed)
        {
            Host.Log.Info(Source, $"Updated from {outcome.FromVersion} to {outcome.ToVersion}");
        }
        else
        {
            Host.Log.Warn(Source, $"Update to {outcome.ToVersion} wasn't installed ({outcome.Status}): {outcome.Message}");
        }

        _updateOutcome = outcome;
        _updateOutcomeDismissed = false;
        RefreshNotice();
    }

    private static string FormatUpdateOutcomeMessage(UpdateOutcome outcome)
    {
        if (outcome.Status == UpdateInstallStatus.Installed)
        {
            return $"Sparkie is updated to {outcome.ToVersion}.";
        }

        var message = outcome.Message?.Trim();
        return string.IsNullOrEmpty(message)
            ? $"Sparkie {outcome.ToVersion} wasn't installed."
            : $"Sparkie {outcome.ToVersion} wasn't installed. {message}";
    }

    private async Task RetryUpdateOutcomeAsync()
    {
        if (!CanInstallUpdates || _disposed)
        {
            return;
        }

        if (AvailableUpdate is null)
        {
            if (_activeUpdateCheckTask is { } inFlight)
            {
                await inFlight;
            }
            else
            {
                await CheckForUpdatesAsync(silent: false);
            }

            if (_disposed)
            {
                return;
            }
        }

        if (AvailableUpdate is null)
        {
            if (!HasUpdateError)
            {
                _updateOutcomeDismissed = true;
                RefreshNotice();
            }

            return;
        }

        _updateOutcomeDismissed = true;
        RefreshNotice();
        await InstallUpdateAsync();
    }

    private void OfferUpdate(UpdateRelease release, bool silent)
    {
        if (AvailableUpdate?.Version != release.Version)
        {
            // The first update found, or a newer one than the one already offered: start over with it.
            _updateCts?.Cancel();
            StagedUpdatePath = null;
            DownloadFailed = false;
            IsWaitingToInstall = false;
            UpdateBannerDismissed = false;
            AvailableUpdate = release;
            Host.Log.Info(Source, $"Sparkie {VersionText(release.Version)} is available");
        }

        var version = VersionText(release.Version);
        if (!CanInstallUpdates)
        {
            UpdateStatusText = $"Sparkie {version} is available. This copy can't replace itself: the release page has the new Sparkie.exe.";
        }
        else if (IsUpdateReadyToInstall)
        {
            if (!silent)
            {
                UpdateStatusText = ReadyStatus(version);
            }
        }
        else if (IsDownloadingUpdate)
        {
            // Already on its way.
            if (!silent)
            {
                UpdateStatusText = $"Downloading Sparkie {version}…";
            }
        }
        else if (Host.Updater.FindStaged(release) is { } staged)
        {
            MarkReady(staged, release);
        }
        else
        {
            _ = DownloadUpdateAsync(release);
        }
    }

    private async Task DownloadUpdateAsync(UpdateRelease release)
    {
        var previousCts = _updateCts;
        var cts = _updateCts = new CancellationTokenSource();
        if (previousCts is not null)
        {
            await previousCts.CancelAsync();
            previousCts.Dispose();
        }

        if (_disposed || !ReferenceEquals(_updateCts, cts))
        {
            return;
        }
        var version = VersionText(release.Version);
        DownloadFailed = false;
        UpdateError = null;
        DownloadProgressPercent = 0;
        IsDownloadingUpdate = true;
        UpdateStatusText = $"Downloading Sparkie {version}…";
        try
        {
            var staged = Host.Updater.StagedPathFor(release.Version);
            var progress = new Progress<double>(fraction =>
            {
                if (ReferenceEquals(_updateCts, cts))
                {
                    DownloadProgressPercent = Math.Round(fraction * 100, 1);
                }
            });
            await Host.Updates.DownloadAndVerifyAsync(release, staged, progress, cts.Token);
            if (!_disposed && ReferenceEquals(_updateCts, cts))
            {
                IsDownloadingUpdate = false;
                MarkReady(staged, release);
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // A newer release took its place, or Sparkie is closing.
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            if (!_disposed && ReferenceEquals(_updateCts, cts))
            {
                IsWaitingToInstall = false;
                DownloadFailed = true;
                UpdateStatusText = null;
                UpdateError = $"Couldn't download Sparkie {version}: {ex.Message}";
                Host.Log.Warn(Source, $"Couldn't download Sparkie {version}", ex);
            }
        }
        finally
        {
            if (!_disposed && ReferenceEquals(_updateCts, cts))
            {
                IsDownloadingUpdate = false;
            }
        }
    }

    private void MarkReady(string staged, UpdateRelease release)
    {
        var version = VersionText(release.Version);
        _updateNeedsPermission = Host.Updater.NeedsPermission;
        DownloadFailed = false;
        UpdateError = null;
        StagedUpdatePath = staged;
        UpdateStatusText = ReadyStatus(version);
        Host.Log.Info(Source, $"Sparkie {version} is downloaded and ready to install");
        if (IsWaitingToInstall)
        {
            IsWaitingToInstall = false;
            RestartForUpdateRequested?.Invoke();
        }
    }

    private string ReadyStatus(string version) => _updateNeedsPermission
        ? $"Sparkie {version} is ready. Choose Restart & update: Windows asks for permission, because Sparkie's folder is protected."
        : $"Sparkie {version} is ready. It installs when you restart or quit Sparkie.";

    private void OnUpdateStateChanged()
    {
        OnPropertyChanged(nameof(ShowUpdateBanner));
        OnPropertyChanged(nameof(UpdateBannerTitle));
        OnPropertyChanged(nameof(UpdateBannerCaption));
        OnPropertyChanged(nameof(TrayUpdateText));
        RefreshNotice();
    }

    private void OnUpdateCheckTick(object? sender, EventArgs e)
    {
        if (_updateCheckTimer is { } timer)
        {
            timer.Interval = UpdateCheckInterval;
        }

        if (Host.Config.CheckForUpdatesOnLaunch)
        {
            _ = CheckForUpdatesAsync(silent: true);
        }
    }

    private void DisposeUpdates()
    {
        if (_updateCheckTimer is { } timer)
        {
            timer.Stop();
            timer.Tick -= OnUpdateCheckTick;
            _updateCheckTimer = null;
        }

        var cts = _updateCts;
        _updateCts = null;
        cts?.Cancel();
        cts?.Dispose();
    }

    private static string VersionText(Version version) => $"{version.Major}.{version.Minor}.{Math.Max(0, version.Build)}";
}
