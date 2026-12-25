using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Sparkie.App.Services;
using Sparkie.App.ViewModels;
using Sparkie.App.Views;
using Sparkie.Core.Updates;
using Xunit;

namespace Sparkie.App.Tests;

/// <summary>
/// Updates download in the background and install in place: the banner asks only once one is ready, Restart &amp; update
/// hands the closing Sparkie's installer a ticket, and nothing sends anyone to a web page to install.
/// </summary>
public sealed class UpdateUiTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    private static readonly Version Latest = new(9, 9, 9);

    [AvaloniaFact]
    public async Task An_update_downloads_quietly_then_the_banner_offers_restart_and_update()
    {
        var handler = new FakeReleaseHandler { Gate = new TaskCompletionSource() };
        await using var ui = UiHarness.Create(UiTests.DemoConfig(), handler);
        var restarts = 0;
        ui.Main.RestartForUpdateRequested += () => restarts++;

        await ui.Main.CheckForUpdatesAsync(silent: true);
        UiHarness.Pump();
        Assert.True(ui.Main.HasAvailableUpdate);
        Assert.True(ui.Main.IsDownloadingUpdate);
        Assert.False(ui.Main.ShowUpdateBanner);
        Assert.DoesNotContain(ui.VisibleTexts(), text => text.Contains("9.9.9", StringComparison.Ordinal));

        // Checking by hand meanwhile finds the same version on its way, not a second download.
        await ui.Main.CheckForUpdatesAsync(silent: false);
        Assert.Equal("Downloading Sparkie 9.9.9…", ui.Main.UpdateStatusText);

        handler.Gate.SetResult();
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsUpdateReadyToInstall, Timeout));
        UiHarness.Pump();
        var staged = ui.Host.Updater.StagedPathFor(Latest);
        Assert.Equal(staged, ui.Main.StagedUpdatePath);
        Assert.Equal(handler.Exe, File.ReadAllBytes(staged));
        Assert.True(ui.Main.ShowUpdateBanner);
        var texts = ui.VisibleTexts().ToList();
        foreach (var expected in new[]
                 {
                     "Sparkie 9.9.9 is ready to install",
                     "Sparkie closes, updates and opens again where you left off, in a few seconds. Later installs it when you quit Sparkie.",
                     "Restart & update", "What's new", "Later",
                 })
        {
            Assert.Contains(expected, texts);
        }

        Assert.DoesNotContain(texts, text => text.Contains("Download", StringComparison.Ordinal));
        ui.Screenshot("update-ready-banner");

        ui.Main.InstallUpdateCommand.Execute(null);
        UiHarness.Pump();
        Assert.Equal(1, restarts);

        // What the closing Sparkie hands the downloaded exe, which installs itself over this one and opens it again.
        var ticket = ui.Main.TakeUpdateTicket(restart: true);
        Assert.NotNull(ticket);
        Assert.Equal(staged, ticket.StagedPath);
        Assert.Equal(ui.UpdateTarget, ticket.TargetPath);
        Assert.Equal(Environment.ProcessId, ticket.ProcessId);
        Assert.Equal(ui.Host.Updater.OutcomePath, ticket.OutcomePath);
        Assert.Equal("9.9.9", ticket.ToVersion);
        Assert.Equal(MainViewModel.CurrentVersion.ToString(3), ticket.FromVersion);
        Assert.True(ticket.Relaunch);
        Assert.True(ticket.AllowElevation);
        Assert.False(ticket.StartHidden);

        // Quitting with an update ready installs it quietly, without restarting or asking Windows for anything.
        var onQuit = ui.Main.TakeUpdateTicket(restart: false);
        Assert.NotNull(onQuit);
        Assert.False(onQuit.Relaunch);
        Assert.False(onQuit.AllowElevation);
        Assert.False(onQuit.ResumeSync);

        // Later hides the banner; Settings still has it, and says when it installs.
        ui.Main.DismissUpdateBannerCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(ui.Main.ShowUpdateBanner);
        ui.ShowPage(AppPage.Settings);
        texts = ui.VisibleTexts().ToList();
        Assert.Contains("Check for updates automatically", texts);
        Assert.Contains("Check for updates", texts);
        Assert.Contains("Restart & update", texts);
        Assert.Contains("Sparkie 9.9.9 is ready. It installs when you restart or quit Sparkie.", texts);
        ui.Main.SettingsPage.CheckForUpdatesOnLaunch = false;
        Assert.False(ui.Host.Config.CheckForUpdatesOnLaunch);

        Assert.Equal(1, handler.ExeRequests);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Restart_and_update_before_the_download_finishes_shows_it_coming_then_restarts()
    {
        var handler = new FakeReleaseHandler { Gate = new TaskCompletionSource() };
        await using var ui = UiHarness.Create(UiTests.DemoConfig(), handler);
        var restarts = 0;
        ui.Main.RestartForUpdateRequested += () => restarts++;
        await ui.Main.CheckForUpdatesAsync(silent: true);
        UiHarness.Pump();

        ui.Main.InstallUpdateCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(ui.Main.IsWaitingToInstall);
        Assert.True(ui.Main.ShowUpdateBanner);
        var texts = ui.VisibleTexts().ToList();
        Assert.Contains("Downloading Sparkie 9.9.9…", texts);
        Assert.Contains("Sparkie restarts by itself once it's downloaded.", texts);
        Assert.Contains(ui.Window.GetVisualDescendants().OfType<ProgressBar>(), bar => bar.IsEffectivelyVisible);
        Assert.Equal(0, restarts);

        handler.Gate.SetResult();
        Assert.True(await UiHarness.WaitUntilAsync(() => restarts == 1, Timeout));
        Assert.True(ui.Main.IsUpdateReadyToInstall);
        Assert.False(ui.Main.IsWaitingToInstall);
        Assert.Equal(1, handler.ExeRequests);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task A_download_that_fails_says_why_and_restart_and_update_tries_again()
    {
        var handler = new FakeReleaseHandler { Exe = Encoding.ASCII.GetBytes("not a program") };
        await using var ui = UiHarness.Create(UiTests.DemoConfig(), handler);
        var restarts = 0;
        ui.Main.RestartForUpdateRequested += () => restarts++;

        await ui.Main.CheckForUpdatesAsync(silent: true);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.DownloadFailed, Timeout));
        UiHarness.Pump();
        Assert.True(ui.Main.ShowUpdateBanner);
        Assert.False(ui.Main.IsUpdateReadyToInstall);
        Assert.False(File.Exists(ui.Host.Updater.StagedPathFor(Latest)));
        var texts = ui.VisibleTexts().ToList();
        Assert.Contains("Sparkie 9.9.9 is available", texts);
        Assert.Contains("Restart & update downloads it, then installs it in a few seconds.", texts);
        Assert.Contains(texts, text => text.StartsWith("Couldn't download Sparkie 9.9.9:", StringComparison.Ordinal)
            && text.Contains("not a valid Windows executable", StringComparison.Ordinal));

        handler.Exe = FakeReleaseHandler.Program;
        ui.Main.InstallUpdateCommand.Execute(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => restarts == 1, Timeout));
        Assert.True(ui.Main.IsUpdateReadyToInstall);
        Assert.False(ui.Main.HasUpdateError);
        Assert.Equal(2, handler.ExeRequests);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task A_download_kept_from_before_is_ready_at_once_and_clean_up_keeps_only_what_is_still_to_install()
    {
        var handler = new FakeReleaseHandler();
        await using var ui = UiHarness.Create(UiTests.DemoConfig(), handler);
        var updater = ui.Host.Updater;
        Directory.CreateDirectory(updater.UpdatesDirectory);
        File.WriteAllBytes(updater.StagedPathFor(Latest), handler.Exe);

        await ui.Main.CheckForUpdatesAsync(silent: true);
        UiHarness.Pump();
        Assert.True(ui.Main.IsUpdateReadyToInstall);
        Assert.True(ui.Main.ShowUpdateBanner);
        Assert.Equal(0, handler.ExeRequests);

        File.WriteAllText(updater.StagedPathFor(new Version(0, 0, 1)), "an older download");
        File.WriteAllText(updater.StagedPathFor(Latest) + ".tmp", "a download still to finish");
        File.WriteAllText(Path.Combine(updater.UpdatesDirectory, "install.json"), "{}");
        File.WriteAllText(ui.UpdateTarget, "MZ running");
        File.WriteAllText(UpdateInstaller.BackupPath(ui.UpdateTarget), "MZ previous");
        File.WriteAllText(ui.UpdateTarget + ".bak", "MZ left by Sparkie 0.1");

        updater.CleanUp(MainViewModel.CurrentVersion);
        Assert.Equal(["Sparkie-9.9.9.exe", "Sparkie-9.9.9.exe.tmp"], FileNames(updater.UpdatesDirectory));
        Assert.Equal(["Sparkie.exe"], FileNames(Path.GetDirectoryName(ui.UpdateTarget)!));

        // Once 9.9.9 is the one running, its download goes too.
        updater.CleanUp(Latest);
        Assert.Empty(FileNames(updater.UpdatesDirectory));
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task A_protected_folder_says_Windows_will_ask_and_waits_for_restart_and_update()
    {
        var handler = new FakeReleaseHandler();
        await using var ui = UiHarness.Create(UiTests.DemoConfig(), handler, updateFolderNeedsPermission: true);
        Assert.True(ui.Host.Updater.NeedsPermission);

        await ui.Main.CheckForUpdatesAsync(silent: false);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsUpdateReadyToInstall, Timeout));
        UiHarness.Pump();
        Assert.Contains(
            "Sparkie closes, updates and opens again where you left off. Windows asks for permission first, because Sparkie's folder is protected.",
            ui.VisibleTexts());

        // Never a permission prompt as Sparkie quits: that waits for Restart & update.
        Assert.Null(ui.Main.TakeUpdateTicket(restart: false));
        var ticket = ui.Main.TakeUpdateTicket(restart: true);
        Assert.NotNull(ticket);
        Assert.True(ticket.AllowElevation);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task A_copy_that_cant_replace_itself_shows_the_update_without_downloading_it()
    {
        var handler = new FakeReleaseHandler();
        await using var ui = UiHarness.Create(UiTests.DemoConfig(), handler, canInstallUpdates: false);

        await ui.Main.CheckForUpdatesAsync(silent: false);
        UiHarness.Pump();
        Assert.True(ui.Main.ShowUpdateBanner);
        var texts = ui.VisibleTexts().ToList();
        Assert.Contains("Sparkie 9.9.9 is available", texts);
        Assert.Contains("This copy of Sparkie can't replace itself. The release page has the new Sparkie.exe.", texts);
        Assert.Contains("What's new", texts);
        Assert.DoesNotContain("Restart & update", texts);
        Assert.Equal(0, handler.ExeRequests);
        Assert.Null(ui.Main.TakeUpdateTicket(restart: true));
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task After_an_update_Sparkie_says_how_it_went_once()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var updater = ui.Host.Updater;
        Assert.Null(updater.TakeOutcome());

        UpdateInstaller.WriteOutcome(UpdateFiles.Instance, updater.OutcomePath, new UpdateOutcome
        {
            Status = UpdateInstallStatus.Installed,
            FromVersion = "0.1.2",
            ToVersion = "9.9.9",
            ResumeSync = true,
            WrittenAt = DateTimeOffset.UtcNow,
        });
        var outcome = updater.TakeOutcome();
        Assert.NotNull(outcome);
        Assert.Null(updater.TakeOutcome());
        Assert.True(outcome.IsFresh(DateTimeOffset.UtcNow));
        Assert.True(outcome.ResumeSync);

        ui.Main.ShowUpdateOutcome(outcome);
        UiHarness.Pump();
        Assert.Equal(BannerSeverity.Success, ui.Main.BannerSeverity);
        Assert.Contains("Sparkie is updated to 9.9.9.", ui.VisibleTexts());
        Assert.False(ui.Main.CanRetryNotice);
        Assert.False(ui.Main.ShowNoticeLogAction);

        ui.Main.DismissNoticeCommand.Execute(null);
        ui.Main.ShowUpdateOutcome(new UpdateOutcome
        {
            Status = UpdateInstallStatus.Cancelled,
            ToVersion = "9.9.9",
            Message = "Windows didn't give permission to change Sparkie's folder.",
        });
        UiHarness.Pump();
        Assert.Equal(BannerSeverity.Warning, ui.Main.BannerSeverity);
        Assert.True(ui.Main.CanRetryNotice);
        Assert.Equal("Retry update", ui.Main.NoticeRetryText);
        Assert.True(ui.Main.ShowNoticeLogAction);
        var texts = ui.VisibleTexts().ToList();
        Assert.Contains("Sparkie 9.9.9 wasn't installed. Windows didn't give permission to change Sparkie's folder.", texts);
        Assert.DoesNotContain(texts, t => t.Contains("Choose Restart & update", StringComparison.Ordinal));
        Assert.Contains("Retry update", texts);
        Assert.Contains("View log", texts);

        if (Environment.GetEnvironmentVariable("SPARKIE_SCREENSHOTS") is { Length: > 0 })
        {
            ui.Screenshot("banner-warning-update-retry");
        }

        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Cancelled_or_needs_permission_outcome_at_startup_retries_and_installs_immediately()
    {
        foreach (var status in new[] { UpdateInstallStatus.Cancelled, UpdateInstallStatus.NeedsPermission })
        {
            var handler = new FakeReleaseHandler();
            await using var ui = UiHarness.Create(UiTests.DemoConfig(), handler);
            var restarts = 0;
            ui.Main.RestartForUpdateRequested += () => restarts++;

            // Simulate startup before automatic update checks run: AvailableUpdate is null, staged exe already exists.
            Directory.CreateDirectory(ui.Host.Updater.UpdatesDirectory);
            File.WriteAllBytes(ui.Host.Updater.StagedPathFor(Latest), handler.Exe);
            Assert.Null(ui.Main.AvailableUpdate);

            ui.Main.ShowUpdateOutcome(new UpdateOutcome
            {
                Status = status,
                ToVersion = "9.9.9",
                Message = "Windows didn't give permission to change Sparkie's folder.",
            });
            UiHarness.Pump();

            Assert.Equal(BannerSeverity.Warning, ui.Main.BannerSeverity);
            Assert.True(ui.Main.CanRetryNotice);
            Assert.Equal("Retry update", ui.Main.NoticeRetryText);
            Assert.True(ui.Main.ShowNoticeLogAction);

            await ui.Main.RetryNoticeCommand.ExecuteAsync(null);
            UiHarness.Pump();

            Assert.NotNull(ui.Main.AvailableUpdate);
            Assert.True(ui.Main.IsUpdateReadyToInstall);
            Assert.Equal(1, restarts);
            Assert.Equal(0, handler.ExeRequests);
            AssertNoBindingErrors(ui);
        }
    }

    [AvaloniaFact]
    public async Task Failed_update_outcome_renders_in_error_severity_with_retry_and_view_log_actions()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());

        ui.Main.ShowUpdateOutcome(new UpdateOutcome
        {
            Status = UpdateInstallStatus.Failed,
            ToVersion = "9.9.9",
            Message = "The file is in use by another process.",
        });
        UiHarness.Pump();

        Assert.Equal(BannerSeverity.Error, ui.Main.BannerSeverity);
        Assert.True(ui.Main.CanRetryNotice);
        Assert.Equal("Retry update", ui.Main.NoticeRetryText);
        Assert.True(ui.Main.ShowNoticeLogAction);
        var texts = ui.VisibleTexts().ToList();
        Assert.Contains("Sparkie 9.9.9 wasn't installed. The file is in use by another process.", texts);
        Assert.Contains("Retry update", texts);
        Assert.Contains("View log", texts);
        AssertNoBindingErrors(ui);

        // Copies that cannot replace themselves do not offer a retry button.
        await using var nonInstallable = UiHarness.Create(UiTests.DemoConfig(), canInstallUpdates: false);
        nonInstallable.Main.ShowUpdateOutcome(new UpdateOutcome
        {
            Status = UpdateInstallStatus.Failed,
            ToVersion = "9.9.9",
            Message = "The file is in use by another process.",
        });
        UiHarness.Pump();

        Assert.Equal(BannerSeverity.Error, nonInstallable.Main.BannerSeverity);
        Assert.False(nonInstallable.Main.CanRetryNotice);
        Assert.True(nonInstallable.Main.ShowNoticeLogAction);
        AssertNoBindingErrors(nonInstallable);
    }

    [AvaloniaFact]
    public async Task Failed_update_outcome_retry_shows_check_error_inline_in_notice_banner_and_recovers_on_retry()
    {
        var handler = new FakeReleaseHandler
        {
            ReleaseException = new HttpRequestException("The remote server returned an error."),
        };
        await using var ui = UiHarness.Create(UiTests.DemoConfig(), handler);
        var restarts = 0;
        ui.Main.RestartForUpdateRequested += () => restarts++;

        Directory.CreateDirectory(ui.Host.Updater.UpdatesDirectory);
        File.WriteAllBytes(ui.Host.Updater.StagedPathFor(Latest), handler.Exe);

        ui.Main.ShowUpdateOutcome(new UpdateOutcome
        {
            Status = UpdateInstallStatus.Failed,
            ToVersion = "9.9.9",
            Message = "The file is in use by another process.",
        });
        UiHarness.Pump();

        Assert.True(ui.Main.IsNoticeBannerActive);
        Assert.False(ui.Main.ShowNoticeUpdateError);

        // First retry fails the update check: notice banner stays active and displays UpdateError inline.
        await ui.Main.RetryNoticeCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.True(ui.Main.IsNoticeBannerActive);
        Assert.True(ui.Main.HasUpdateError);
        Assert.True(ui.Main.ShowNoticeUpdateError);
        Assert.Contains("Couldn't check for updates:", ui.Main.UpdateError);
        Assert.Contains(ui.Main.UpdateError!, ui.VisibleTexts());
        Assert.Equal(0, restarts);

        if (Environment.GetEnvironmentVariable("SPARKIE_SCREENSHOTS") is { Length: > 0 })
        {
            ui.Screenshot("banner-error-update-retry-failed");
        }

        // Subsequent retry succeeds: clears stale UpdateError and starts the staged update.
        handler.ReleaseException = null;
        await ui.Main.RetryNoticeCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.False(ui.Main.HasUpdateError);
        Assert.False(ui.Main.ShowNoticeUpdateError);
        Assert.Equal(1, restarts);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Update_available_and_runtime_warning_render_single_banner_with_queued_count_and_elevate_active_install()
    {
        using var occupier = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        occupier.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        occupier.Bind(new IPEndPoint(IPAddress.Any, 0));
        var port = ((IPEndPoint)occupier.LocalEndPoint!).Port;

        var handler = new FakeReleaseHandler { Gate = new TaskCompletionSource() };
        await using var ui = UiHarness.Create(
            UiTests.DemoConfig(),
            handler,
            listenPort: port,
            listenRetryInterval: TimeSpan.FromSeconds(30));

        // LAN warning is active; start a background update download (stays quiet while downloading).
        await ui.Main.CheckForUpdatesAsync(silent: true);
        UiHarness.Pump();
        Assert.Equal(BannerSeverity.Warning, ui.Main.BannerSeverity);
        Assert.Equal(0, ui.Main.QueuedBannerCount);

        // User initiates install before download finishes: progress banner elevates above LAN warning with +1 more.
        ui.Main.InstallUpdateCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(ui.Main.IsWaitingToInstall);
        Assert.True(ui.Main.IsUpdateBannerActive);
        Assert.Equal(BannerSeverity.Info, ui.Main.BannerSeverity);
        Assert.Equal(1, ui.Main.QueuedBannerCount);
        Assert.Equal("+1 more", ui.Main.QueuedBannersText);
        Assert.Contains(ui.Window.GetVisualDescendants().OfType<ProgressBar>(), bar => bar.IsEffectivelyVisible);

        // Finish download (cancelling wait-to-install first so we inspect the queued state once ready).
        ui.Main.DismissUpdateBannerCommand.Execute(null);
        handler.Gate.SetResult();
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsUpdateReadyToInstall, Timeout));

        // Re-offer via a new harness where update is already staged alongside a LAN warning.
        await using var ui2 = UiHarness.Create(
            UiTests.DemoConfig(),
            new FakeReleaseHandler(),
            listenPort: port,
            listenRetryInterval: TimeSpan.FromSeconds(30));
        await ui2.Main.CheckForUpdatesAsync(silent: true);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui2.Main.IsUpdateReadyToInstall, Timeout));
        UiHarness.Pump();

        var visibleBanners = ui2.Window.GetVisualDescendants()
            .OfType<Border>()
            .Where(b => b.Classes.Contains("banner") && b.IsEffectivelyVisible)
            .ToList();
        Assert.Single(visibleBanners);
        Assert.True(ui2.Main.IsNoticeBannerActive);
        Assert.Equal(BannerSeverity.Warning, ui2.Main.BannerSeverity);
        Assert.Equal(1, ui2.Main.QueuedBannerCount);
        Assert.Equal("+1 more", ui2.Main.QueuedBannersText);

        // Dismissing the LAN warning advances to the ready update banner.
        ui2.Main.DismissNoticeCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(ui2.Main.IsUpdateBannerActive);
        Assert.Equal(BannerSeverity.Info, ui2.Main.BannerSeverity);
        Assert.Equal(0, ui2.Main.QueuedBannerCount);
        Assert.Contains("Sparkie 9.9.9 is ready to install", ui2.VisibleTexts());
        AssertNoBindingErrors(ui);
        AssertNoBindingErrors(ui2);
    }

    [AvaloniaFact]
    public async Task Queued_notice_flyout_lists_lan_warning_and_ready_update_and_runs_update_actions()
    {
        using var occupier = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        occupier.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        occupier.Bind(new IPEndPoint(IPAddress.Any, 0));
        var port = ((IPEndPoint)occupier.LocalEndPoint!).Port;

        await using var ui = UiHarness.Create(
            UiTests.DemoConfig(),
            new FakeReleaseHandler(),
            listenPort: port,
            listenRetryInterval: TimeSpan.FromSeconds(30));

        await ui.Main.CheckForUpdatesAsync(silent: true);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsUpdateReadyToInstall, Timeout));

        Assert.True(ui.Main.ReportUiException(new InvalidOperationException("internal error")));
        UiHarness.Pump();

        // Top banner shows UI exception; flyout lists LAN warning and ready update.
        Assert.Equal(BannerSeverity.Error, ui.Main.BannerSeverity);
        Assert.Equal(2, ui.Main.QueuedBannerCount);
        Assert.Equal([NoticeKind.LanListen, NoticeKind.UpdateAvailable], ui.Main.QueuedBanners.Select(q => q.Kind).ToArray());

        var badge = ui.Window.FindControl<Button>("NoticeQueuedBadge");
        Assert.NotNull(badge);
        var flyout = Assert.IsType<Flyout>(badge.Flyout);
        flyout.ShowAt(badge);
        UiHarness.Pump();

        Assert.True(flyout.IsOpen);
        var flyoutRoot = Assert.IsAssignableFrom<Control>(flyout.Content);
        var flyoutTexts = UiHarness.VisibleTexts(flyoutRoot).ToList();
        Assert.Contains(ui.Host.Lan.ListenWarning!, flyoutTexts);
        Assert.Contains("Sparkie 9.9.9 is ready to install", flyoutTexts);

        // Activating What's new opens the release notes URL.
        string? openedUrl = null;
        ui.Main.OpenShell = url =>
        {
            openedUrl = url;
            return new ShellLaunchResult(true, null);
        };
        var whatsNewButton = flyoutRoot.GetVisualDescendants()
            .OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && Equals(b.Content, "What's new"));
        whatsNewButton.Command!.Execute(whatsNewButton.CommandParameter);
        UiHarness.Pump();
        Assert.Equal("https://example.test/releases/v9.9.9", openedUrl);

        // Activating Restart & update triggers RestartForUpdateRequested cleanly.
        var restarts = 0;
        ui.Main.RestartForUpdateRequested += () => restarts++;
        var restartButton = flyoutRoot.GetVisualDescendants()
            .OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && Equals(b.Content, "Restart & update"));
        await Assert.IsAssignableFrom<CommunityToolkit.Mvvm.Input.IAsyncRelayCommand>(restartButton.Command)
            .ExecuteAsync(restartButton.CommandParameter);
        UiHarness.Pump();
        Assert.Equal(1, restarts);

        // Activating Later removes only the queued update row without altering the top UI exception banner.
        var laterButton = flyoutRoot.GetVisualDescendants()
            .OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && Equals(b.Content, "Later") && Equals(b.CommandParameter, NoticeKind.UpdateAvailable));
        laterButton.Command!.Execute(laterButton.CommandParameter);
        UiHarness.Pump();

        Assert.Equal(1, ui.Main.QueuedBannerCount);
        Assert.Equal([NoticeKind.LanListen], ui.Main.QueuedBanners.Select(q => q.Kind).ToArray());
        Assert.Equal(BannerSeverity.Error, ui.Main.BannerSeverity);
        Assert.Contains("Open the log for details.", ui.Main.Notice);
        Assert.True(flyout.IsOpen);

        flyout.Hide();
        UiHarness.Pump();
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Update_queued_badge_opens_flyout_and_auto_closes_when_last_queued_notice_dismissed()
    {
        using var occupier = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        occupier.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        occupier.Bind(new IPEndPoint(IPAddress.Any, 0));
        var port = ((IPEndPoint)occupier.LocalEndPoint!).Port;

        var handler = new FakeReleaseHandler { Gate = new TaskCompletionSource() };
        await using var ui = UiHarness.Create(
            UiTests.DemoConfig(),
            handler,
            listenPort: port,
            listenRetryInterval: TimeSpan.FromSeconds(30));

        await ui.Main.CheckForUpdatesAsync(silent: true);
        ui.Main.InstallUpdateCommand.Execute(null);
        UiHarness.Pump();

        // UpdateInProgress is the active top banner; LAN warning is queued behind UpdateQueuedBadge.
        Assert.True(ui.Main.IsUpdateBannerActive);
        Assert.Equal(1, ui.Main.QueuedBannerCount);
        Assert.Equal([NoticeKind.LanListen], ui.Main.QueuedBanners.Select(q => q.Kind).ToArray());

        var updateBadge = ui.Window.FindControl<Button>("UpdateQueuedBadge");
        Assert.NotNull(updateBadge);
        Assert.True(updateBadge.IsEffectivelyVisible);
        var updateFlyout = Assert.IsType<Flyout>(updateBadge.Flyout);
        updateFlyout.ShowAt(updateBadge);
        UiHarness.Pump();

        Assert.True(updateFlyout.IsOpen);
        var flyoutRoot = Assert.IsAssignableFrom<Control>(updateFlyout.Content);
        Assert.Contains(ui.Host.Lan.ListenWarning!, UiHarness.VisibleTexts(flyoutRoot));

        // Dismissing the queued LAN warning closes the flyout automatically and hides UpdateQueuedBadge.
        var dismissLanButton = flyoutRoot.GetVisualDescendants()
            .OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && Equals(b.Content, "Dismiss") && Equals(b.CommandParameter, NoticeKind.LanListen));
        dismissLanButton.Command!.Execute(dismissLanButton.CommandParameter);
        UiHarness.Pump();

        Assert.Equal(0, ui.Main.QueuedBannerCount);
        Assert.False(updateFlyout.IsOpen);
        Assert.False(updateBadge.IsEffectivelyVisible);
        Assert.True(ui.Main.IsUpdateBannerActive);

        ui.Main.DismissUpdateBannerCommand.Execute(null);
        handler.Gate.SetResult();
        UiHarness.Pump();

        // Second harness: Lights page with LAN warning active + Ready update + Installed update queued (matches design mockup).
        await using var ui2 = UiHarness.Create(
            new Sparkie.Core.Config.AppConfig(),
            new FakeReleaseHandler(),
            listenPort: port,
            listenRetryInterval: TimeSpan.FromSeconds(30));
        ui2.ShowPage(AppPage.Lights);
        await ui2.Main.CheckForUpdatesAsync(silent: true);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui2.Main.IsUpdateReadyToInstall, Timeout));
        ui2.Main.ShowUpdateOutcome(new UpdateOutcome
        {
            Status = UpdateInstallStatus.Installed,
            FromVersion = "0.1.2",
            ToVersion = "9.9.9",
            WrittenAt = DateTimeOffset.UtcNow,
        });
        UiHarness.Pump();

        Assert.Equal(BannerSeverity.Warning, ui2.Main.BannerSeverity);
        Assert.Equal(2, ui2.Main.QueuedBannerCount);
        Assert.Equal([NoticeKind.UpdateAvailable, NoticeKind.UpdateOutcomeInstalled], ui2.Main.QueuedBanners.Select(q => q.Kind).ToArray());

        var noticeBadge = ui2.Window.FindControl<Button>("NoticeQueuedBadge");
        Assert.NotNull(noticeBadge);
        var noticeFlyout = Assert.IsType<Flyout>(noticeBadge.Flyout);
        noticeFlyout.ShowAt(noticeBadge);
        UiHarness.Pump();

        Assert.True(noticeFlyout.IsOpen);
        if (Environment.GetEnvironmentVariable("SPARKIE_SCREENSHOTS") is { Length: > 0 })
        {
            ui2.Screenshot("banner-queued-flyout-open");
        }

        noticeFlyout.Hide();
        UiHarness.Pump();
        AssertNoBindingErrors(ui);
        AssertNoBindingErrors(ui2);
    }

    [AvaloniaFact]
    public async Task Settings_about_shows_plain_language_check_status_and_whats_new_button()
    {
        var checkGate = new TaskCompletionSource();
        var handler = new FakeReleaseHandler { ReleaseGate = checkGate };
        await using var ui = UiHarness.Create(UiTests.DemoConfig(), handler, canInstallUpdates: false);

        ui.ShowPage(AppPage.Settings);
        ui.ScrollToEnd();
        Assert.DoesNotContain("What's new", ui.VisibleTexts());

        var checkTask = ui.Main.CheckForUpdatesAsync(silent: false);
        UiHarness.Pump();
        Assert.Equal("Checking for updates…", ui.Main.UpdateStatusText);
        Assert.DoesNotContain("GitHub", ui.Main.UpdateStatusText, StringComparison.OrdinalIgnoreCase);

        checkGate.SetResult();
        await checkTask;
        UiHarness.Pump();

        // Dismiss the top banner; Settings About still exposes What's new.
        ui.Main.DismissUpdateBannerCommand.Execute(null);
        UiHarness.Pump();
        ui.ScrollToEnd();

        Assert.True(ui.Main.HasReleaseNotes);
        Assert.Contains("What's new", ui.VisibleTexts());
        if (Environment.GetEnvironmentVariable("SPARKIE_SCREENSHOTS") is { Length: > 0 })
        {
            ui.Screenshot("settings-about-whats-new");
        }

        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task The_tray_flyout_offers_a_downloaded_update()
    {
        var handler = new FakeReleaseHandler();
        await using var ui = UiHarness.Create(UiTests.DemoConfig(), handler);
        var restarts = 0;
        ui.Main.RestartForUpdateRequested += () => restarts++;
        var flyout = new TrayFlyoutViewModel(ui.Main, () => { }, () => { });
        var closed = 0;
        flyout.CloseRequested += () => closed++;
        var view = new TrayFlyoutView { DataContext = flyout };
        var window = new Window { Content = view, Width = 380, Height = 760 };
        window.Show();
        try
        {
            UiHarness.Pump();
            Assert.DoesNotContain("Restart & update", UiHarness.VisibleTexts(view));

            await ui.Main.CheckForUpdatesAsync(silent: true);
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsUpdateReadyToInstall, Timeout));
            UiHarness.Pump();
            var texts = UiHarness.VisibleTexts(view).ToList();
            Assert.Contains("Sparkie 9.9.9 is ready to install", texts);
            Assert.Contains("Restart & update", texts);
            Assert.Equal("Restart and update to 9.9.9", ui.Main.TrayUpdateText);
            UiHarness.Screenshot(window, "tray-flyout-update-ready");

            flyout.RestartAndUpdateCommand.Execute(null);
            UiHarness.Pump();
            Assert.Equal(0, closed);
            Assert.Equal(1, restarts);
            AssertNoBindingErrors(ui);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Tray_flyout_stays_open_and_shows_error_when_installer_launch_fails()
    {
        var handler = new FakeReleaseHandler();
        await using var ui = UiHarness.Create(UiTests.DemoConfig(), handler);
        var shouldStartSucceed = false;
        var flyoutHidden = 0;
        var windowOpened = 0;

        ui.Main.RestartForUpdateRequested += () =>
        {
            if (shouldStartSucceed)
            {
                flyoutHidden++;
            }
            else
            {
                ui.Main.UpdateCouldNotStart("Access is denied.");
            }
        };

        var flyout = new TrayFlyoutViewModel(ui.Main, () => windowOpened++, () => { });
        var closeRequested = 0;
        flyout.CloseRequested += () => closeRequested++;
        var view = new TrayFlyoutView { DataContext = flyout };
        var window = new Window { Content = view, Width = 380, Height = 760 };
        window.Show();
        try
        {
            await ui.Main.CheckForUpdatesAsync(silent: true);
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsUpdateReadyToInstall, Timeout));
            UiHarness.Pump();

            // Installer fails to launch: flyout stays open, MainWindow is not opened, and error appears in update card.
            flyout.RestartAndUpdateCommand.Execute(null);
            UiHarness.Pump();

            Assert.Equal(0, closeRequested);
            Assert.Equal(0, flyoutHidden);
            Assert.Equal(0, windowOpened);
            Assert.True(window.IsVisible);
            Assert.True(ui.Main.HasUpdateError);
            Assert.Equal("Couldn't start the update: Access is denied.", ui.Main.UpdateError);
            Assert.Contains("Couldn't start the update: Access is denied.", UiHarness.VisibleTexts(view));

            if (Environment.GetEnvironmentVariable("SPARKIE_SCREENSHOTS") is { Length: > 0 })
            {
                UiHarness.Screenshot(window, "tray-flyout-update-error");
            }

            // Subsequent retry succeeds: stale UpdateError clears and QuitCoreAsync hides the flyout.
            shouldStartSucceed = true;
            flyout.RestartAndUpdateCommand.Execute(null);
            UiHarness.Pump();

            Assert.False(ui.Main.HasUpdateError);
            Assert.Equal(1, flyoutHidden);
            Assert.Equal(0, windowOpened);
            AssertNoBindingErrors(ui);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task OpenReleaseNotes_failure_logs_warning_surfaces_UpdateError_and_clears_on_success()
    {
        var handler = new FakeReleaseHandler();
        await using var ui = UiHarness.Create(UiTests.DemoConfig(), handler, canInstallUpdates: false);

        await ui.Main.CheckForUpdatesAsync(silent: false);
        UiHarness.Pump();
        Assert.True(ui.Main.HasReleaseNotes);

        string? launchedUrl = null;
        var launchResult = ShellLaunchResult.Fail("No browser registered.");
        ui.Main.OpenShell = target =>
        {
            launchedUrl = target;
            return launchResult;
        };

        ui.Main.OpenReleaseNotesCommand.Execute(null);
        UiHarness.Pump();

        Assert.Equal("https://example.test/releases/v9.9.9", launchedUrl);
        Assert.True(ui.Main.HasUpdateError);
        Assert.Contains("Couldn't open release notes: No browser registered.", ui.Main.UpdateError);
        Assert.Contains("Couldn't open release notes: No browser registered.", ui.VisibleTexts());
        Assert.Contains(ui.Host.Log.Snapshot(), e =>
            e.Level == Sparkie.Core.Logging.LogLevel.Warning
            && e.Source == "App"
            && e.Message.Contains("No browser registered.", StringComparison.Ordinal));

        // Subsequent successful launch clears stale UpdateError.
        launchResult = ShellLaunchResult.Ok;
        ui.Main.OpenReleaseNotesCommand.Execute(null);
        UiHarness.Pump();

        Assert.False(ui.Main.HasUpdateError);
        Assert.Null(ui.Main.UpdateError);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task OpenSettingsFolder_failure_logs_warning_shows_dismissible_banner_and_clears_on_success()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Settings);
        ui.ScrollToEnd();

        string? launchedFolder = null;
        var launchResult = ShellLaunchResult.Fail("Directory not found.");
        ui.Main.OpenShell = target =>
        {
            launchedFolder = target;
            return launchResult;
        };

        Assert.False(ui.Main.SettingsPage.HasFolderError);
        ui.Main.SettingsPage.OpenSettingsFolderCommand.Execute(null);
        UiHarness.Pump();
        ui.ScrollToEnd();

        var expectedFolder = Path.GetDirectoryName(ui.ConfigPath)!;
        Assert.Equal(expectedFolder, launchedFolder);
        Assert.True(ui.Main.SettingsPage.HasFolderError);
        Assert.Contains(expectedFolder, ui.Main.SettingsPage.FolderError);
        Assert.Contains("Directory not found.", ui.Main.SettingsPage.FolderError);
        Assert.Contains(ui.Main.SettingsPage.FolderError!, ui.VisibleTexts());
        Assert.Contains(ui.Host.Log.Snapshot(), e =>
            e.Level == Sparkie.Core.Logging.LogLevel.Warning
            && e.Source == "Settings"
            && e.Message.Contains("Directory not found.", StringComparison.Ordinal));

        if (Environment.GetEnvironmentVariable("SPARKIE_SCREENSHOTS") is { Length: > 0 })
        {
            ui.Screenshot("settings-folder-error");
        }

        // Dismiss clears the inline banner.
        ui.Main.SettingsPage.DismissFolderErrorCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(ui.Main.SettingsPage.HasFolderError);

        // Failing again re-shows it, and a subsequent successful launch clears it.
        ui.Main.SettingsPage.OpenSettingsFolderCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(ui.Main.SettingsPage.HasFolderError);

        launchResult = ShellLaunchResult.Ok;
        ui.Main.SettingsPage.OpenSettingsFolderCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(ui.Main.SettingsPage.HasFolderError);
        Assert.Null(ui.Main.SettingsPage.FolderError);
        AssertNoBindingErrors(ui);
    }

    [Fact]
    public void The_installer_is_the_downloaded_exe_started_with_its_ticket()
    {
        const string staged = @"C:\Users\Sam Lee\AppData\Local\Sparkie\Updates\Sparkie-9.9.9.exe";
        const string ticket = @"C:\Users\Sam Lee\AppData\Local\Sparkie\Updates\install.json";

        var info = AppUpdater.InstallerStartInfo(staged, ticket);

        Assert.Equal(staged, info.FileName);
        Assert.Equal([UpdateInstaller.InstallArgument, ticket], info.ArgumentList);
        Assert.False(info.UseShellExecute);
        Assert.True(info.CreateNoWindow);
        Assert.True(UpdateInstaller.IsInstallCommand([.. info.ArgumentList]));
    }

    [Fact]
    public void The_elevated_run_gets_its_arguments_quoted_the_way_Windows_splits_them()
    {
        Assert.Equal(
            "--install-update \"C:\\Users\\Sam Lee\\install.json\" --elevated",
            SystemUpdateProcesses.JoinArguments(["--install-update", @"C:\Users\Sam Lee\install.json", "--elevated"]));
        Assert.Equal(@"C:\plain\install.json", SystemUpdateProcesses.JoinArguments([@"C:\plain\install.json"]));
        Assert.Equal("\"\"", SystemUpdateProcesses.JoinArguments([string.Empty]));
        Assert.Equal("\"say \\\"hi\\\"\"", SystemUpdateProcesses.JoinArguments(["say \"hi\""]));
        Assert.Equal("\"C:\\A B\\\\\"", SystemUpdateProcesses.JoinArguments([@"C:\A B\"]));
    }

    [Fact]
    public void Only_the_published_single_file_exe_replaces_itself()
    {
        var folder = Directory.CreateTempSubdirectory("sparkie-exe-");
        try
        {
            var exe = Path.Combine(folder.FullName, "Sparkie.exe");
            Assert.False(AppUpdater.IsPublishedExe(exe));
            File.WriteAllText(exe, "MZ");
            Assert.True(AppUpdater.IsPublishedExe(exe));
            Assert.False(AppUpdater.IsPublishedExe(null));

            // A build folder: replacing only the exe would mix two versions.
            File.WriteAllText(Path.Combine(folder.FullName, "Sparkie.dll"), "MZ");
            Assert.False(AppUpdater.IsPublishedExe(exe));

            var dotnet = Path.Combine(folder.FullName, "dotnet.exe");
            File.WriteAllText(dotnet, "MZ");
            Assert.False(AppUpdater.IsPublishedExe(dotnet));
            Assert.False(AppUpdater.IsPublishedExe(Path.Combine(folder.FullName, "Sparkie.dll")));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task Download_progress_updates_visible_progress_bars_and_avoids_redundant_dispatches()
    {
        var payload = new byte[512 * 1024];
        payload[0] = (byte)'M';
        payload[1] = (byte)'Z';
        for (var i = 2; i < payload.Length; i++)
        {
            payload[i] = (byte)(i & 0xFF);
        }

        var midGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new FakeReleaseHandler
        {
            Exe = payload,
            ExeChunkSize = 4096,
            PauseAtByte = payload.Length / 2,
            PauseGate = midGate,
        };
        await using var ui = UiHarness.Create(UiTests.DemoConfig(), handler);

        var uiPosts = 0;
        var defaultPost = ui.Main.PostDownloadProgress;
        ui.Main.PostDownloadProgress = action =>
        {
            Interlocked.Increment(ref uiPosts);
            defaultPost(action);
        };

        var reportedPercents = new List<double>();
        ui.Main.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.DownloadProgressPercent))
            {
                reportedPercents.Add(ui.Main.DownloadProgressPercent);
            }
        };

        await ui.Main.CheckForUpdatesAsync(silent: true);
        ui.Main.InstallUpdateCommand.Execute(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.DownloadProgressPercent >= 40.0, Timeout));
        UiHarness.Pump();

        // MainWindow update banner ProgressBar reflects live download progress.
        var bannerBar = ui.Window.GetVisualDescendants()
            .OfType<ProgressBar>()
            .Single(bar => bar.IsEffectivelyVisible);
        Assert.Equal(ui.Main.DownloadProgressPercent, bannerBar.Value);
        Assert.InRange(bannerBar.Value, 40.0, 60.0);

        // SettingsPage ProgressBar also reflects live download progress while downloading.
        ui.ShowPage(AppPage.Settings);
        ui.ScrollToEnd();
        UiHarness.Pump();
        var visibleBars = ui.Window.GetVisualDescendants()
            .OfType<ProgressBar>()
            .Where(bar => bar.IsEffectivelyVisible)
            .ToList();
        Assert.True(visibleBars.Count >= 2, $"Expected visible progress bars in both MainWindow banner and SettingsPage, found {visibleBars.Count}.");
        Assert.All(visibleBars, bar => Assert.Equal(ui.Main.DownloadProgressPercent, bar.Value));

        // Release remaining chunks and verify clean completion.
        ui.Main.DismissUpdateBannerCommand.Execute(null);
        midGate.SetResult();
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsUpdateReadyToInstall, Timeout));
        UiHarness.Pump();

        Assert.Equal(100.0, ui.Main.DownloadProgressPercent);
        Assert.True(uiPosts <= 102, $"Expected throttled UI posts <= 102, observed {uiPosts}.");
        Assert.NotEmpty(reportedPercents);
        for (var i = 1; i < reportedPercents.Count; i++)
        {
            Assert.True(reportedPercents[i] > reportedPercents[i - 1],
                $"Expected strictly increasing DownloadProgressPercent notifications, got {reportedPercents[i - 1]} -> {reportedPercents[i]}.");
        }

        AssertNoBindingErrors(ui);
    }

    [Fact]
    public void Download_progress_reporter_skips_duplicate_rounded_values_coalesces_and_respects_cancellation()
    {
        var applied = new List<double>();
        var pending = new Queue<Action>();
        var active = true;
        using var cts = new CancellationTokenSource();

        var reporter = new MainViewModel.DownloadProgressReporter(
            percent => applied.Add(percent),
            () => active,
            action => pending.Enqueue(action),
            initialPercent: 0.0,
            cancellationToken: cts.Token);

        // Initial 0.0 matches initialPercent and does not post.
        reporter.Report(0.0);
        Assert.Empty(pending);

        // Values rounding to the same 0.1% post only once.
        reporter.Report(0.1231);
        reporter.Report(0.1234);
        reporter.Report(0.12349);
        Assert.Single(pending);

        pending.Dequeue()();
        Assert.Equal([12.3], applied);

        // Rapid distinct updates coalesce while a UI post is already pending.
        reporter.Report(0.25);
        reporter.Report(0.40);
        reporter.Report(0.60);
        Assert.Single(pending);

        pending.Dequeue()();
        Assert.Equal([12.3, 60.0], applied);

        // Superseded download (isActive == false) ignores an already-queued UI post.
        reporter.Report(0.70);
        Assert.Single(pending);
        active = false;
        pending.Dequeue()();
        Assert.Equal([12.3, 60.0], applied);

        // Cancelled token suppresses both queued UI posts and subsequent reports.
        active = true;
        reporter.Report(0.80);
        Assert.Single(pending);
        cts.Cancel();
        pending.Dequeue()();
        Assert.Equal([12.3, 60.0], applied);

        reporter.Report(0.95);
        Assert.Empty(pending);
    }

    private static string[] FileNames(string folder) =>
        [.. Directory.EnumerateFiles(folder).Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal)];

    private static void AssertNoBindingErrors(UiHarness ui) =>
        Assert.True(ui.BindingErrors.Count == 0, "Binding errors:\n" + string.Join("\n", ui.BindingErrors.Distinct()));

    /// <summary>GitHub Releases: the latest release (9.9.9), its Sparkie.exe and the exe's SHA-256.</summary>
    internal sealed class FakeReleaseHandler : HttpMessageHandler
    {
        public static readonly byte[] Program = [(byte)'M', (byte)'Z', .. Encoding.ASCII.GetBytes(" Sparkie 9.9.9")];

        private int _exeRequests;

        public byte[] Exe { get; set; } = Program;

        /// <summary>Optional exception thrown when fetching the latest release.</summary>
        public Exception? ReleaseException { get; set; }

        /// <summary>Holds the release check until released, to inspect in-progress status text.</summary>
        public TaskCompletionSource? ReleaseGate { get; init; }

        /// <summary>Holds the exe download until released, to see what happens meanwhile.</summary>
        public TaskCompletionSource? Gate { get; init; }

        /// <summary>Optional max bytes returned per read to simulate chunked streaming.</summary>
        public int? ExeChunkSize { get; init; }

        /// <summary>Optional byte offset at which the chunked stream pauses until <see cref="PauseGate"/> completes.</summary>
        public int? PauseAtByte { get; init; }

        /// <summary>Gate awaited once <see cref="PauseAtByte"/> bytes have been streamed.</summary>
        public TaskCompletionSource? PauseGate { get; init; }

        public int ExeRequests => Volatile.Read(ref _exeRequests);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.EndsWith("/releases/latest", StringComparison.Ordinal))
            {
                if (ReleaseGate is { } releaseGate)
                {
                    await releaseGate.Task.WaitAsync(cancellationToken);
                }

                if (ReleaseException is { } releaseException)
                {
                    throw releaseException;
                }

                return Text(ReleaseJson(), "application/json");
            }

            if (path.EndsWith("/Sparkie.exe.sha256", StringComparison.Ordinal))
            {
                return Text($"{Convert.ToHexString(SHA256.HashData(Exe))}  Sparkie.exe", "text/plain");
            }

            if (path.EndsWith("/Sparkie.exe", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _exeRequests);
                if (Gate is { } gate)
                {
                    await gate.Task.WaitAsync(cancellationToken);
                }

                HttpContent content;
                if (ExeChunkSize is { } chunkSize)
                {
                    content = new StreamContent(new GatedChunkedStream(Exe, chunkSize, PauseAtByte, PauseGate));
                    content.Headers.ContentLength = Exe.Length;
                }
                else
                {
                    content = new ByteArrayContent(Exe);
                }

                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private sealed class GatedChunkedStream(byte[] data, int maxChunkSize, int? pauseAtByte, TaskCompletionSource? pauseGate) : Stream
        {
            private int _position;
            private bool _paused;

            public override bool CanRead => true;

            public override bool CanSeek => false;

            public override bool CanWrite => false;

            public override long Length => data.Length;

            public override long Position
            {
                get => _position;
                set => throw new NotSupportedException();
            }

            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count) =>
                ReadCore(buffer.AsSpan(offset, count));

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!_paused && pauseAtByte is { } threshold && pauseGate is not null && _position >= threshold)
                {
                    _paused = true;
                    await pauseGate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }

                return ReadCore(buffer.Span);
            }

            private int ReadCore(Span<byte> destination)
            {
                var remaining = data.Length - _position;
                if (remaining <= 0)
                {
                    return 0;
                }

                var toCopy = Math.Min(Math.Min(destination.Length, maxChunkSize), remaining);
                data.AsSpan(_position, toCopy).CopyTo(destination);
                _position += toCopy;
                return toCopy;
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        private string ReleaseJson() => $$"""
            {
              "tag_name": "v9.9.9",
              "name": "Sparkie v9.9.9",
              "body": "Test release",
              "html_url": "https://example.test/releases/v9.9.9",
              "draft": false,
              "prerelease": false,
              "assets": [
                { "name": "Sparkie.exe", "size": {{Exe.Length}}, "browser_download_url": "https://example.test/Sparkie.exe" },
                { "name": "Sparkie.exe.sha256", "size": 80, "browser_download_url": "https://example.test/Sparkie.exe.sha256" }
              ]
            }
            """;

        private static HttpResponseMessage Text(string text, string mediaType) =>
            new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, mediaType) };
    }
}
