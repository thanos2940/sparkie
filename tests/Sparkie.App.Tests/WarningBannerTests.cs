using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using Avalonia.Controls;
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
}
