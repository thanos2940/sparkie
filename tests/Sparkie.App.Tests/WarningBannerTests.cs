using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Sparkie.App.ViewModels;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Updates;
using Xunit;

namespace Sparkie.App.Tests;

public class WarningBannerTests
{
    [AvaloniaFact]
    public async Task Contested_lan_port_surfaces_warning_banner_and_clears_on_recovery()
    {
        using var occupier = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        occupier.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        occupier.Bind(new IPEndPoint(IPAddress.Any, 0));
        var port = ((IPEndPoint)occupier.LocalEndPoint!).Port;

        var config = new AppConfig
        {
            Devices = [new DeviceConfig { Name = "Desk Strip", Sku = "H6199", Address = "LAN", SegmentCount = 10 }],
        };

        await using var ui = UiHarness.Create(
            config,
            listenPort: port,
            listenRetryInterval: TimeSpan.FromMilliseconds(50));

        Assert.True(ui.Host.Lan.IsListenPortContested);
        Assert.NotNull(ui.Host.Lan.ListenWarning);
        Assert.True(ui.Main.HasNotice);
        Assert.True(ui.Main.HasBanner);
        Assert.Equal(BannerSeverity.Warning, ui.Main.BannerSeverity);
        Assert.Equal(ui.Host.Lan.ListenWarning, ui.Main.Notice);
        Assert.True(ui.Main.CanRetryNotice);
        Assert.Equal("Retry now", ui.Main.NoticeRetryText);
        Assert.True(ui.Main.ShowNoticeLogAction);
        Assert.False(ui.Main.HasQueuedBanners);

        var visibleButtons = ui.Window.GetVisualDescendants()
            .OfType<Button>()
            .Where(b => b.IsEffectivelyVisible && b.Content is string)
            .Select(b => (string)b.Content!)
            .ToArray();
        Assert.Contains("Retry now", visibleButtons);
        Assert.Contains("View log", visibleButtons);
        Assert.Contains("Dismiss", visibleButtons);

        if (Environment.GetEnvironmentVariable("SPARKIE_SCREENSHOTS") is { Length: > 0 })
        {
            ui.Screenshot("warning-banner-udp4002");
        }

        // View log navigates straight to the Log page.
        ui.Main.ViewLogFromNoticeCommand.Execute(null);
        UiHarness.Pump();
        Assert.Equal(AppPage.Log, ui.Main.CurrentPage);

        // Once the competing app exits, Sparkie reclaims the port and clears the banner automatically.
        occupier.Dispose();
        Assert.True(
            await UiHarness.WaitUntilAsync(() => !ui.Main.HasNotice && ui.Host.Lan.ListeningForBroadcasts, TimeSpan.FromSeconds(5)),
            "Expected the UDP 4002 warning banner to clear automatically after the competing app exited.");
        Assert.Null(ui.Main.Notice);
        Assert.False(ui.Main.HasBanner);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Config_save_error_shows_retry_banner_and_clears_on_recovery()
    {
        var config = new AppConfig
        {
            Devices = [new DeviceConfig { Name = "Desk Strip", Sku = "H6199", Address = "LAN", SegmentCount = 10 }],
        };

        await using var ui = UiHarness.Create(config);
        Assert.False(ui.Main.HasNotice);

        // Block config.json.tmp with a directory so ConfigStore.Save throws UnauthorizedAccessException / IOException cross-platform.
        var tempBlocker = ui.ConfigPath + ".tmp";
        Directory.CreateDirectory(tempBlocker);
        try
        {
            ui.Main.FlushSave();
            UiHarness.Pump();

            Assert.True(ui.Main.HasNotice);
            Assert.Equal(BannerSeverity.Error, ui.Main.BannerSeverity);
            Assert.Contains("Couldn't save settings", ui.Main.Notice);
            Assert.True(ui.Main.CanRetryNotice);
            Assert.Equal("Retry", ui.Main.NoticeRetryText);
            Assert.True(ui.Main.ShowNoticeLogAction);
        }
        finally
        {
            Directory.Delete(tempBlocker, recursive: true);
        }

        // Retrying after the blocker clears saves cleanly and dismisses the banner.
        await ui.Main.RetryNoticeCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.False(ui.Main.HasNotice);
        Assert.Null(ui.Main.Notice);
        Assert.Null(ui.Host.LastConfigSaveError);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Ui_exception_surfaces_rate_limited_plain_language_banner_with_queued_count_and_dismissal()
    {
        using var occupier = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        occupier.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        occupier.Bind(new IPEndPoint(IPAddress.Any, 0));
        var port = ((IPEndPoint)occupier.LocalEndPoint!).Port;

        await using var ui = UiHarness.Create(
            new AppConfig(),
            listenPort: port,
            listenRetryInterval: TimeSpan.FromSeconds(30));

        // LAN warning is active initially.
        Assert.True(ui.Main.HasNotice);
        Assert.Equal(BannerSeverity.Warning, ui.Main.BannerSeverity);
        Assert.Equal(ui.Host.Lan.ListenWarning, ui.Main.Notice);
        Assert.Equal(0, ui.Main.QueuedBannerCount);

        var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        ui.Main.UtcNow = () => now;

        // UI thread exception takes higher priority over LAN warning, renders in error style with plain-language copy and +1 more badge.
        Assert.True(ui.Main.ReportUiException(new InvalidOperationException("SECRET_RAW_EXCEPTION_DETAIL_123")));
        UiHarness.Pump();
        Assert.True(ui.Main.HasNotice);
        Assert.Equal(BannerSeverity.Error, ui.Main.BannerSeverity);
        Assert.DoesNotContain("SECRET_RAW_EXCEPTION_DETAIL_123", ui.Main.Notice);
        Assert.Contains("Open the log for details.", ui.Main.Notice);
        Assert.True(ui.Main.ShowNoticeLogAction);
        Assert.False(ui.Main.CanRetryNotice);
        Assert.Equal(1, ui.Main.QueuedBannerCount);
        Assert.Equal("+1 more", ui.Main.QueuedBannersText);
        Assert.Contains("+1 more", ui.VisibleTexts());

        var banner = ui.Window.FindControl<Border>("GlobalBanner");
        Assert.NotNull(banner);
        Assert.Contains("error", banner.Classes);

        if (Environment.GetEnvironmentVariable("SPARKIE_SCREENSHOTS") is { Length: > 0 })
        {
            ui.Screenshot("banner-error-ui-exception");
        }

        // Repeated UI exceptions inside cooldown are rate-limited and do not overwrite the banner.
        now = now.AddSeconds(1);
        Assert.False(ui.Main.ReportUiException(new IOException("Repeated storm error")));
        UiHarness.Pump();
        Assert.Equal(MainViewModel.FormatUiExceptionMessage(new InvalidOperationException("ignored")), ui.Main.Notice);

        // Dismissing the UI exception reveals the still-active lower-priority LAN warning.
        ui.Main.DismissNoticeCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(ui.Main.HasNotice);
        Assert.Equal(BannerSeverity.Warning, ui.Main.BannerSeverity);
        Assert.Equal(ui.Host.Lan.ListenWarning, ui.Main.Notice);
        Assert.Equal(0, ui.Main.QueuedBannerCount);

        // Dismissing the LAN warning hides the banner cleanly.
        ui.Main.DismissNoticeCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(ui.Main.HasNotice);
        Assert.False(ui.Main.HasBanner);

        // After the cooldown elapses, a new UI exception surfaces again with plain-language copy.
        now = now.Add(MainViewModel.UiExceptionCooldown).AddSeconds(1);
        Assert.True(ui.Main.ReportUiException(new IOException("DISK_PATH_RAW_DETAIL")));
        UiHarness.Pump();
        Assert.True(ui.Main.HasNotice);
        Assert.Equal(BannerSeverity.Error, ui.Main.BannerSeverity);
        Assert.DoesNotContain("DISK_PATH_RAW_DETAIL", ui.Main.Notice);
        Assert.Contains("file", ui.Main.Notice, StringComparison.OrdinalIgnoreCase);

        ui.Main.DismissNoticeCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(ui.Main.HasNotice);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Runtime_warning_and_installed_update_outcome_show_single_banner_then_advance_to_success()
    {
        using var occupier = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        occupier.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        occupier.Bind(new IPEndPoint(IPAddress.Any, 0));
        var port = ((IPEndPoint)occupier.LocalEndPoint!).Port;

        await using var ui = UiHarness.Create(
            new AppConfig(),
            listenPort: port,
            listenRetryInterval: TimeSpan.FromSeconds(30));

        ui.Main.ShowUpdateOutcome(new UpdateOutcome
        {
            Status = UpdateInstallStatus.Installed,
            FromVersion = "0.1.2",
            ToVersion = "9.9.9",
            WrittenAt = DateTimeOffset.UtcNow,
        });
        UiHarness.Pump();

        // Single banner host shows the higher-priority LAN warning with +1 more indicator.
        var visibleBanners = ui.Window.GetVisualDescendants()
            .OfType<Border>()
            .Where(b => b.Classes.Contains("banner") && b.IsEffectivelyVisible)
            .ToList();
        Assert.Single(visibleBanners);
        Assert.Contains("warning", visibleBanners[0].Classes);
        Assert.Equal(BannerSeverity.Warning, ui.Main.BannerSeverity);
        Assert.Equal(1, ui.Main.QueuedBannerCount);
        Assert.Equal("+1 more", ui.Main.QueuedBannersText);
        Assert.Contains("+1 more", ui.VisibleTexts());

        if (Environment.GetEnvironmentVariable("SPARKIE_SCREENSHOTS") is { Length: > 0 })
        {
            ui.Screenshot("banner-warning-queued");
        }

        // Dismissing the LAN warning reveals the green success confirmation.
        ui.Main.DismissNoticeCommand.Execute(null);
        UiHarness.Pump();

        Assert.Equal(BannerSeverity.Success, ui.Main.BannerSeverity);
        Assert.Contains("success", visibleBanners[0].Classes);
        Assert.Equal(0, ui.Main.QueuedBannerCount);
        Assert.Contains("Sparkie is updated to 9.9.9.", ui.VisibleTexts());
        Assert.False(ui.Main.CanRetryNotice);
        Assert.False(ui.Main.ShowNoticeLogAction);

        if (Environment.GetEnvironmentVariable("SPARKIE_SCREENSHOTS") is { Length: > 0 })
        {
            ui.Screenshot("banner-success-updated");
        }

        Assert.Empty(ui.BindingErrors);
    }

    [Fact]
    public void FormatUiExceptionMessage_maps_exception_categories_without_embedding_raw_message()
    {
        const string sentinel = "SENSITIVE_INTERNAL_TRACE_987654";
        var cases = new (Exception Exception, string ExpectedFragment)[]
        {
            (new UnauthorizedAccessException(sentinel), "permission"),
            (new IOException(sentinel), "file"),
            (new TimeoutException(sentinel), "timed out"),
            (new HttpRequestException(sentinel), "network"),
            (new SocketException(), "network"),
            (new OperationCanceledException(sentinel), "cancelled"),
            (new JsonException(sentinel), "unexpected data"),
            (new FormatException(sentinel), "unexpected data"),
            (new InvalidOperationException(sentinel), "complete that action"),
            (new NotSupportedException(sentinel), "complete that action"),
            (new AggregateException(new IOException(sentinel)), "file"),
            (new TargetInvocationException(new UnauthorizedAccessException(sentinel)), "permission"),
            (new KeyNotFoundException(sentinel), "Sparkie is still running"),
        };

        foreach (var (exception, expectedFragment) in cases)
        {
            var formatted = MainViewModel.FormatUiExceptionMessage(exception);
            Assert.DoesNotContain(sentinel, formatted, StringComparison.Ordinal);
            Assert.Contains(expectedFragment, formatted, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Open the log for details.", formatted, StringComparison.Ordinal);
        }
    }

    [AvaloniaFact]
    public async Task Queued_notice_flyout_shows_lower_priority_items_supports_per_row_dismissal_and_retry_and_auto_closes()
    {
        using var occupier = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        occupier.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        occupier.Bind(new IPEndPoint(IPAddress.Any, 0));
        var port = ((IPEndPoint)occupier.LocalEndPoint!).Port;

        await using var ui = UiHarness.Create(
            new AppConfig(),
            listenPort: port,
            listenRetryInterval: TimeSpan.FromSeconds(30));

        // Activate 3 notices: UI exception (top, error) + LAN warning (queued #1) + Installed update (queued #2).
        ui.Main.ShowUpdateOutcome(new UpdateOutcome
        {
            Status = UpdateInstallStatus.Installed,
            FromVersion = "0.1.2",
            ToVersion = "9.9.9",
            WrittenAt = DateTimeOffset.UtcNow,
        });
        Assert.True(ui.Main.ReportUiException(new InvalidOperationException("internal detail")));
        UiHarness.Pump();

        Assert.Equal(BannerSeverity.Error, ui.Main.BannerSeverity);
        Assert.Equal(2, ui.Main.QueuedBannerCount);
        Assert.Equal("+2 more", ui.Main.QueuedBannersText);
        Assert.Equal([NoticeKind.LanListen, NoticeKind.UpdateOutcomeInstalled], ui.Main.QueuedBanners.Select(q => q.Kind).ToArray());

        // NoticeQueuedBadge is an accessible, focusable button with tooltip and flyout.
        var badge = ui.Window.FindControl<Button>("NoticeQueuedBadge");
        Assert.NotNull(badge);
        Assert.True(badge.IsEffectivelyVisible);
        Assert.True(badge.Focusable);
        Assert.Equal("Show 2 queued notices", AutomationProperties.GetName(badge));
        Assert.Equal("Show queued notices", ToolTip.GetTip(badge));

        var flyout = Assert.IsType<Flyout>(badge.Flyout);
        flyout.ShowAt(badge);
        UiHarness.Pump();

        Assert.True(flyout.IsOpen);
        // Active top banner stays visible and undismissed while flyout is open.
        Assert.True(ui.Main.HasNotice);
        Assert.Equal(BannerSeverity.Error, ui.Main.BannerSeverity);
        Assert.Contains("Open the log for details.", ui.Main.Notice);

        var flyoutRoot = Assert.IsAssignableFrom<Control>(flyout.Content);
        var flyoutTexts = UiHarness.VisibleTexts(flyoutRoot).ToList();
        Assert.Contains("Queued notices", flyoutTexts);
        Assert.Contains("2 waiting", flyoutTexts);
        Assert.Contains(ui.Host.Lan.ListenWarning!, flyoutTexts);
        Assert.Contains("Sparkie is updated to 9.9.9.", flyoutTexts);

        // Dismissing the queued installed-update row removes only that row without altering the top banner.
        var dismissInstalledButton = flyoutRoot.GetVisualDescendants()
            .OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && Equals(b.Content, "Dismiss") && Equals(b.CommandParameter, NoticeKind.UpdateOutcomeInstalled));
        dismissInstalledButton.Command!.Execute(dismissInstalledButton.CommandParameter);
        UiHarness.Pump();

        Assert.Equal(1, ui.Main.QueuedBannerCount);
        Assert.Equal("+1 more", ui.Main.QueuedBannersText);
        Assert.Equal([NoticeKind.LanListen], ui.Main.QueuedBanners.Select(q => q.Kind).ToArray());
        Assert.True(flyout.IsOpen);
        Assert.Equal(BannerSeverity.Error, ui.Main.BannerSeverity);
        Assert.Contains("Open the log for details.", ui.Main.Notice);

        // Activating View log on the queued LAN warning navigates to Log and closes the flyout.
        var viewLogButton = flyoutRoot.GetVisualDescendants()
            .OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && Equals(b.Content, "View log") && Equals(b.CommandParameter, NoticeKind.LanListen));
        viewLogButton.Command!.Execute(viewLogButton.CommandParameter);
        UiHarness.Pump();

        Assert.Equal(AppPage.Log, ui.Main.CurrentPage);
        Assert.False(flyout.IsOpen);

        // Re-open flyout, free the UDP port, and click Retry now on the queued LAN warning row.
        flyout.ShowAt(badge);
        UiHarness.Pump();
        Assert.True(flyout.IsOpen);

        occupier.Dispose();
        var retryLanButton = flyoutRoot.GetVisualDescendants()
            .OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && Equals(b.Content, "Retry now") && Equals(b.CommandParameter, NoticeKind.LanListen));
        var retryTask = Assert.IsAssignableFrom<CommunityToolkit.Mvvm.Input.IAsyncRelayCommand>(retryLanButton.Command)
            .ExecuteAsync(retryLanButton.CommandParameter);
        await retryTask;
        UiHarness.Pump();

        // Last queued notice resolved: flyout closes automatically, badge hides, top UI exception remains active.
        Assert.Equal(0, ui.Main.QueuedBannerCount);
        Assert.False(ui.Main.HasQueuedBanners);
        Assert.False(flyout.IsOpen);
        Assert.False(badge.IsEffectivelyVisible);
        Assert.True(ui.Main.HasNotice);
        Assert.Equal(BannerSeverity.Error, ui.Main.BannerSeverity);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Queued_notice_flyout_constrains_width_and_enables_vertical_scrolling_at_minimum_window_size()
    {
        using var occupier = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        occupier.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        occupier.Bind(new IPEndPoint(IPAddress.Any, 0));
        var port = ((IPEndPoint)occupier.LocalEndPoint!).Port;

        await using var ui = UiHarness.Create(
            new AppConfig(),
            listenPort: port,
            listenRetryInterval: TimeSpan.FromSeconds(30));

        ui.Window.Width = 1000;
        ui.Window.Height = 640;
        UiHarness.Pump();

        // Trigger ConfigSave error (top) + UI exception + LAN warning + Installed update = 3 queued notices.
        var tempBlocker = ui.ConfigPath + ".tmp";
        Directory.CreateDirectory(tempBlocker);
        try
        {
            ui.Main.FlushSave();
            ui.Main.ShowUpdateOutcome(new UpdateOutcome
            {
                Status = UpdateInstallStatus.Installed,
                FromVersion = "0.1.2",
                ToVersion = "9.9.9",
                WrittenAt = DateTimeOffset.UtcNow,
            });
            Assert.True(ui.Main.ReportUiException(new IOException("disk issue")));
            UiHarness.Pump();

            Assert.Equal(3, ui.Main.QueuedBannerCount);
            Assert.Equal(
                [NoticeKind.UiException, NoticeKind.LanListen, NoticeKind.UpdateOutcomeInstalled],
                ui.Main.QueuedBanners.Select(q => q.Kind).ToArray());

            var badge = ui.Window.FindControl<Button>("NoticeQueuedBadge");
            Assert.NotNull(badge);
            var flyout = Assert.IsType<Flyout>(badge.Flyout);
            flyout.ShowAt(badge);
            UiHarness.Pump();

            Assert.True(flyout.IsOpen);
            var flyoutRoot = Assert.IsAssignableFrom<Control>(flyout.Content);
            var scroller = flyoutRoot.GetVisualDescendants().OfType<ScrollViewer>().Single();
            Assert.Equal(ScrollBarVisibility.Auto, scroller.VerticalScrollBarVisibility);
            Assert.Equal(ScrollBarVisibility.Disabled, scroller.HorizontalScrollBarVisibility);
            Assert.True(scroller.MaxHeight <= 360);
            Assert.True(flyoutRoot.Bounds.Width <= 400, $"Flyout content width {flyoutRoot.Bounds.Width} exceeded 400.");
            Assert.True(flyoutRoot.Bounds.Height <= 440, $"Flyout content height {flyoutRoot.Bounds.Height} exceeded safe height for 1000x640 window.");

            if (Environment.GetEnvironmentVariable("SPARKIE_SCREENSHOTS") is { Length: > 0 })
            {
                ui.Screenshot("banner-queued-flyout-3items-1000x640");
            }

            flyout.Hide();
            UiHarness.Pump();
        }
        finally
        {
            Directory.Delete(tempBlocker, recursive: true);
        }

        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Sync_start_error_outranks_update_banners_exposes_retry_and_log_and_clears_on_retry_or_stop()
    {
        var handler = new UpdateUiTests.FakeReleaseHandler { Gate = new TaskCompletionSource() };
        var config = new AppConfig
        {
            Devices = [new DeviceConfig { Name = "Desk Strip", Sku = "H6199", Address = "LAN", SegmentCount = 10, Enabled = true }],
        };

        await using var ui = UiHarness.Create(config, handler);

        await ui.Main.CheckForUpdatesAsync(silent: true);
        ui.Main.InstallUpdateCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(ui.Main.IsUpdateBannerActive);
        Assert.True(ui.Main.IsWaitingToInstall);

        var attempts = 0;
        ui.Main.StartEngineForTesting = cfg =>
        {
            attempts++;
            if (attempts == 1)
            {
                throw new InvalidOperationException("Screen capture failed to initialize");
            }

            ui.Host.Engine.Start(cfg);
        };

        await ui.Main.StartSyncAsync();
        UiHarness.Pump();

        Assert.False(ui.Main.IsSyncing);
        Assert.True(ui.Main.HasNotice);
        Assert.True(ui.Main.IsNoticeBannerActive);
        Assert.Equal(BannerSeverity.Error, ui.Main.BannerSeverity);
        Assert.Equal("Couldn't start sync: Screen capture failed to initialize", ui.Main.Notice);
        Assert.True(ui.Main.CanRetryNotice);
        Assert.Equal("Retry sync", ui.Main.NoticeRetryText);
        Assert.True(ui.Main.ShowNoticeLogAction);
        Assert.False(ui.Main.ShowNoticeOpenLightsAction);
        Assert.Equal(1, ui.Main.QueuedBannerCount);
        Assert.Equal([NoticeKind.UpdateInProgress], ui.Main.QueuedBanners.Select(q => q.Kind).ToArray());

        var banner = ui.Window.FindControl<Border>("GlobalBanner");
        Assert.NotNull(banner);
        Assert.Contains("error", banner.Classes);

        var visibleButtons = ui.Window.GetVisualDescendants()
            .OfType<Button>()
            .Where(b => b.IsEffectivelyVisible && b.Content is string)
            .Select(b => (string)b.Content!)
            .ToArray();
        Assert.Contains("Retry sync", visibleButtons);
        Assert.Contains("View log", visibleButtons);
        Assert.Contains("Dismiss", visibleButtons);

        // View log navigates to Log page.
        ui.Main.ViewLogFromNoticeCommand.Execute(null);
        UiHarness.Pump();
        Assert.Equal(AppPage.Log, ui.Main.CurrentPage);

        // Also seed a general notice to verify it clears on successful sync start.
        ui.Main.Notice = "Transient info notice";
        UiHarness.Pump();
        Assert.Equal([NoticeKind.UpdateInProgress, NoticeKind.General], ui.Main.QueuedBanners.Select(q => q.Kind).ToArray());

        // Clicking Retry sync invokes StartSyncAsync and clears SyncStartError and General on success.
        await ui.Main.RetryNoticeCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.Equal(2, attempts);
        Assert.True(ui.Main.IsSyncing);
        Assert.True(ui.Main.IsUpdateBannerActive);
        Assert.Equal(0, ui.Main.QueuedBannerCount);
        Assert.Empty(ui.Main.QueuedBanners);

        await ui.Main.StopSyncAsync();
        UiHarness.Pump();

        // Release download gate so UpdateAvailable is active, then verify SyncStartError outranks UpdateAvailable too.
        handler.Gate.SetResult();
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsUpdateReadyToInstall, TimeSpan.FromSeconds(10)));
        ui.Main.DismissUpdateBannerCommand.Execute(null);
        UiHarness.Pump();

        // Trigger a second failure and verify StopSyncAsync clears SyncStartError and General even when not syncing.
        ui.Main.StartEngineForTesting = _ => throw new InvalidOperationException("Capture unavailable");
        ui.Main.Notice = "Ad-hoc notice";
        await ui.Main.StartSyncAsync();
        UiHarness.Pump();

        Assert.Equal(BannerSeverity.Error, ui.Main.BannerSeverity);
        Assert.Equal("Couldn't start sync: Capture unavailable", ui.Main.Notice);
        Assert.Equal([NoticeKind.General], ui.Main.QueuedBanners.Select(q => q.Kind).ToArray());

        await ui.Main.StopSyncAsync();
        UiHarness.Pump();

        Assert.False(ui.Main.HasNotice);
        Assert.False(ui.Main.HasBanner);
        Assert.Empty(ui.Main.QueuedBanners);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Config_save_error_queues_sync_start_error_with_retry_log_and_dismiss_in_flyout()
    {
        var config = new AppConfig
        {
            Devices = [new DeviceConfig { Name = "Desk Strip", Sku = "H6199", Address = "LAN", SegmentCount = 10, Enabled = true }],
        };

        await using var ui = UiHarness.Create(config);

        var attempts = 0;
        ui.Main.StartEngineForTesting = cfg =>
        {
            attempts++;
            if (attempts == 1)
            {
                throw new InvalidOperationException("Capture driver busy");
            }

            ui.Host.Engine.Start(cfg);
        };

        var tempBlocker = ui.ConfigPath + ".tmp";
        Directory.CreateDirectory(tempBlocker);
        try
        {
            ui.Main.FlushSave();
            await ui.Main.StartSyncAsync();
            UiHarness.Pump();

            // ConfigSave stays on top; SyncStartError is queued in the flyout.
            Assert.Equal(BannerSeverity.Error, ui.Main.BannerSeverity);
            Assert.Contains("Couldn't save settings", ui.Main.Notice);
            Assert.Equal(1, ui.Main.QueuedBannerCount);
            Assert.Equal([NoticeKind.SyncStartError], ui.Main.QueuedBanners.Select(q => q.Kind).ToArray());

            var queuedSyncError = ui.Main.QueuedBanners[0];
            Assert.Equal(BannerSeverity.Error, queuedSyncError.Severity);
            Assert.True(queuedSyncError.CanRetry);
            Assert.Equal("Retry sync", queuedSyncError.RetryText);
            Assert.True(queuedSyncError.ShowLogAction);
            Assert.False(queuedSyncError.ShowOpenLightsAction);

            var badge = ui.Window.FindControl<Button>("NoticeQueuedBadge");
            Assert.NotNull(badge);
            var flyout = Assert.IsType<Flyout>(badge.Flyout);
            flyout.ShowAt(badge);
            UiHarness.Pump();

            var flyoutRoot = Assert.IsAssignableFrom<Control>(flyout.Content);
            var retryButton = flyoutRoot.GetVisualDescendants()
                .OfType<Button>()
                .Single(b => b.IsEffectivelyVisible && Equals(b.Content, "Retry sync") && Equals(b.CommandParameter, NoticeKind.SyncStartError));
            var viewLogButton = flyoutRoot.GetVisualDescendants()
                .OfType<Button>()
                .Single(b => b.IsEffectivelyVisible && Equals(b.Content, "View log") && Equals(b.CommandParameter, NoticeKind.SyncStartError));
            var dismissButton = flyoutRoot.GetVisualDescendants()
                .OfType<Button>()
                .Single(b => b.IsEffectivelyVisible && Equals(b.Content, "Dismiss") && Equals(b.CommandParameter, NoticeKind.SyncStartError));
            Assert.NotNull(viewLogButton);
            Assert.NotNull(dismissButton);

            await Assert.IsAssignableFrom<CommunityToolkit.Mvvm.Input.IAsyncRelayCommand>(retryButton.Command)
                .ExecuteAsync(retryButton.CommandParameter);
            UiHarness.Pump();

            Assert.Equal(2, attempts);
            Assert.True(ui.Main.IsSyncing);
            Assert.Equal(0, ui.Main.QueuedBannerCount);
            Assert.False(flyout.IsOpen);

            await ui.Main.StopSyncAsync();
            UiHarness.Pump();
        }
        finally
        {
            Directory.Delete(tempBlocker, recursive: true);
        }

        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task No_lights_notice_shows_open_lights_action_and_auto_clears_on_device_changes_and_stop()
    {
        await using var ui = UiHarness.Create(new AppConfig());

        // 1. Start sync with no lights on the Live sync page -> info banner with Open Lights button.
        ui.ShowPage(AppPage.Sync);
        await ui.Main.StartSyncAsync();
        UiHarness.Pump();

        Assert.True(ui.Main.IsSyncing);
        Assert.True(ui.Main.HasNotice);
        Assert.Equal(BannerSeverity.Info, ui.Main.BannerSeverity);
        Assert.Contains("No lights are set up yet", ui.Main.Notice);
        Assert.True(ui.Main.ShowNoticeOpenLightsAction);
        Assert.False(ui.Main.CanRetryNotice);
        Assert.False(ui.Main.ShowNoticeLogAction);

        var openLightsButton = ui.Window.GetVisualDescendants()
            .OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && Equals(b.Content, "Open Lights"));
        Assert.NotNull(openLightsButton);

        if (Environment.GetEnvironmentVariable("SPARKIE_SCREENSHOTS") is { Length: > 0 })
        {
            ui.Screenshot("banner-no-lights-info");
        }

        openLightsButton.Command!.Execute(openLightsButton.CommandParameter);
        UiHarness.Pump();
        Assert.Equal(AppPage.Lights, ui.Main.CurrentPage);

        // Adding a disabled light or an unaddressed light does NOT clear the no-lights notice.
        var disabledAddressed = ui.Main.AddDevice(new DeviceConfig { Name = "Disabled Strip", Sku = "H6199", Address = "127.0.0.1", Enabled = false });
        var enabledUnaddressed = ui.Main.AddDevice(new DeviceConfig { Name = "Unaddressed Strip", Sku = "H6199", Address = "", Enabled = true });
        UiHarness.Pump();
        Assert.True(ui.Main.HasNotice);
        Assert.True(ui.Main.ShowNoticeOpenLightsAction);

        // 2a. Auto-clear via AddDevice with an enabled addressed light.
        var added = ui.Main.AddDevice(new DeviceConfig { Name = "Desk Strip", Sku = "H6199", Address = "127.0.0.1", Enabled = true });
        UiHarness.Pump();
        Assert.False(ui.Main.HasNotice);
        Assert.False(ui.Main.ShowNoticeOpenLightsAction);

        // 2b. Auto-clear via RestoreDevice.
        await ui.Main.RemoveDeviceAsync(added);
        await ui.Main.StopSyncAsync();
        await ui.Main.StartSyncAsync();
        UiHarness.Pump();
        Assert.True(ui.Main.ShowNoticeOpenLightsAction);

        var restored = ui.Main.RestoreDevice(new DeviceConfig { Name = "Restored Strip", Sku = "H6199", Address = "127.0.0.1", Enabled = true }, 0);
        UiHarness.Pump();
        Assert.False(ui.Main.HasNotice);

        // 2c. Auto-clear via SetDevicesEnabled.
        await ui.Main.RemoveDeviceAsync(restored);
        await ui.Main.StopSyncAsync();
        await ui.Main.StartSyncAsync();
        UiHarness.Pump();
        Assert.True(ui.Main.ShowNoticeOpenLightsAction);

        ui.Main.SetDevicesEnabled([disabledAddressed], enabled: true);
        UiHarness.Pump();
        Assert.False(ui.Main.HasNotice);

        // 2d. Auto-clear via OnDeviceChanged when Address is updated on an enabled light.
        ui.Main.SetDevicesEnabled([disabledAddressed], enabled: false);
        await ui.Main.StopSyncAsync();
        await ui.Main.StartSyncAsync();
        UiHarness.Pump();
        Assert.True(ui.Main.ShowNoticeOpenLightsAction);

        enabledUnaddressed.Address = "192.168.1.42";
        UiHarness.Pump();
        Assert.False(ui.Main.HasNotice);

        // 2e. Auto-clear via StopSyncAsync.
        enabledUnaddressed.Address = "";
        await ui.Main.StopSyncAsync();
        await ui.Main.StartSyncAsync();
        UiHarness.Pump();
        Assert.True(ui.Main.ShowNoticeOpenLightsAction);

        await ui.Main.StopSyncAsync();
        UiHarness.Pump();
        Assert.False(ui.Main.HasNotice);
        Assert.False(ui.Main.HasBanner);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Sync_start_error_with_no_lights_and_update_available_matches_queued_flyout_layout()
    {
        await using var ui = UiHarness.Create(new AppConfig(), new UpdateUiTests.FakeReleaseHandler());
        ui.ShowPage(AppPage.Sync);

        await ui.Main.CheckForUpdatesAsync(silent: true);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsUpdateReadyToInstall, TimeSpan.FromSeconds(10)));

        // Start sync with no lights to populate NoLightsConfigured, then simulate a subsequent sync startup failure
        // by stopping the underlying engine and triggering StartSyncAsync with a throwing start seam while keeping
        // NoLightsConfigured active (or by starting with no lights, then triggering a sync start error).
        await ui.Main.StartSyncAsync();
        UiHarness.Pump();
        Assert.True(ui.Main.ShowNoticeOpenLightsAction);
        Assert.Equal([NoticeKind.UpdateAvailable], ui.Main.QueuedBanners.Select(q => q.Kind).ToArray());

        // Stop the underlying engine directly without clearing notices, then fail the next StartSyncAsync
        // to exercise the exact 3-notice state shown in the approved design mockup.
        await ui.Host.Engine.StopAsync();
        var isSyncingProp = typeof(MainViewModel).GetProperty(nameof(MainViewModel.IsSyncing))!;
        isSyncingProp.SetValue(ui.Main, false);
        ui.Main.StartEngineForTesting = _ => throw new InvalidOperationException("Screen capture failed to initialize");

        await ui.Main.StartSyncAsync();
        UiHarness.Pump();

        Assert.Equal(BannerSeverity.Error, ui.Main.BannerSeverity);
        Assert.Equal("Couldn't start sync: Screen capture failed to initialize", ui.Main.Notice);
        Assert.Equal(2, ui.Main.QueuedBannerCount);
        Assert.Equal("+2 more", ui.Main.QueuedBannersText);
        Assert.Equal([NoticeKind.NoLightsConfigured, NoticeKind.UpdateAvailable], ui.Main.QueuedBanners.Select(q => q.Kind).ToArray());

        var badge = ui.Window.FindControl<Button>("NoticeQueuedBadge");
        Assert.NotNull(badge);
        var flyout = Assert.IsType<Flyout>(badge.Flyout);
        flyout.ShowAt(badge);
        UiHarness.Pump();

        Assert.True(flyout.IsOpen);
        var flyoutRoot = Assert.IsAssignableFrom<Control>(flyout.Content);
        var flyoutTexts = UiHarness.VisibleTexts(flyoutRoot).ToList();
        Assert.Contains("Queued notices", flyoutTexts);
        Assert.Contains("2 waiting", flyoutTexts);
        Assert.Contains("No lights are set up yet. Add one on the Lights page; the preview shows what would be sent.", flyoutTexts);
        Assert.Contains("Sparkie 9.9.9 is ready to install", flyoutTexts);

        if (Environment.GetEnvironmentVariable("SPARKIE_SCREENSHOTS") is { Length: > 0 })
        {
            ui.Screenshot("banner-sync-error-queued-flyout");
        }

        // Clicking Open Lights in the flyout navigates to Lights and auto-closes the flyout.
        var queuedOpenLights = flyoutRoot.GetVisualDescendants()
            .OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && Equals(b.Content, "Open Lights") && Equals(b.CommandParameter, NoticeKind.NoLightsConfigured));
        queuedOpenLights.Command!.Execute(queuedOpenLights.CommandParameter);
        UiHarness.Pump();

        Assert.Equal(AppPage.Lights, ui.Main.CurrentPage);
        Assert.False(flyout.IsOpen);

        await ui.Main.StopSyncAsync();
        UiHarness.Pump();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task All_lights_disabled_banner_shows_warning_and_reenable_all_resumes_output_in_place()
    {
        var config = new AppConfig
        {
            Devices =
            [
                new DeviceConfig
                {
                    Id = "desk-strip",
                    Name = "Desk Strip",
                    Sku = "H6199",
                    Transport = TransportKind.Lan,
                    Address = "LAN",
                    LanMode = LanStreamMode.Razer,
                    RazerStartDelayMs = 0,
                    Enabled = false,
                },
                new DeviceConfig
                {
                    Id = "corner-lamp",
                    Name = "Corner Lamp",
                    Sku = "H6076",
                    Transport = TransportKind.Ble,
                    Address = "A4:C1:38:00:00:99",
                    Brightness = 0.85,
                    Enabled = false,
                },
            ],
        };

        await using var ui = UiHarness.Create(config);
        ui.ShowPage(AppPage.Sync);

        await ui.Main.StartSyncAsync();
        UiHarness.Pump();

        Assert.True(ui.Main.IsSyncing);
        Assert.True(ui.Main.HasBanner);
        Assert.True(ui.Main.HasNotice);
        Assert.Equal(BannerSeverity.Warning, ui.Main.BannerSeverity);
        Assert.True(ui.Main.IsBannerWarning);
        Assert.Equal(
            "All configured lights are turned off in Sparkie. Re-enable lights to send sync output; the preview shows what would be sent.",
            ui.Main.Notice);
        Assert.True(ui.Main.ShowNoticeReenableLightsAction);
        Assert.True(ui.Main.ShowNoticeOpenLightsAction);
        Assert.False(ui.Main.CanRetryNotice);
        Assert.False(ui.Main.ShowNoticeLogAction);

        var reenableButton = ui.Window.FindControl<Button>("NoticeReenableLightsButton");
        Assert.NotNull(reenableButton);
        Assert.True(reenableButton.IsEffectivelyVisible);
        Assert.Equal("Turn all on & start", reenableButton.Content);

        var openLightsButton = ui.Window.GetVisualDescendants()
            .OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && Equals(b.Content, "Open Lights"));
        var dismissButton = ui.Window.GetVisualDescendants()
            .OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && Equals(b.Content, "Dismiss"));
        Assert.NotNull(openLightsButton);
        Assert.NotNull(dismissButton);

        if (Environment.GetEnvironmentVariable("SPARKIE_SCREENSHOTS") is { Length: > 0 })
        {
            ui.Screenshot("banner-all-lights-disabled-warning");
        }

        // Clicking Turn all on & start enables all addressed lights, dismisses the banner,
        // keeps the user on Sync, and immediately begins delivering live output.
        await ui.Main.ReenableAllLightsAndStartCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.All(ui.Main.Devices, d => Assert.True(d.Enabled));
        Assert.False(ui.Main.HasNotice);
        Assert.False(ui.Main.HasBanner);
        Assert.False(ui.Main.ShowNoticeReenableLightsAction);
        Assert.Equal(AppPage.Sync, ui.Main.CurrentPage);
        Assert.True(ui.Main.IsSyncing);
        Assert.True(await UiHarness.WaitUntilAsync(() => !ui.Light.RazerFrames.IsEmpty, TimeSpan.FromSeconds(8)));

        await ui.Main.StopSyncAsync();
        UiHarness.Pump();
        Assert.Empty(ui.BindingErrors);
    }
}
