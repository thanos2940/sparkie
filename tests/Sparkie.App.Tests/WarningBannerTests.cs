using System.Net;
using System.Net.Sockets;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Sparkie.App.ViewModels;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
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
        Assert.Equal(ui.Host.Lan.ListenWarning, ui.Main.Notice);
        Assert.True(ui.Main.CanRetryNotice);
        Assert.Equal("Retry now", ui.Main.NoticeRetryText);
        Assert.True(ui.Main.ShowNoticeLogAction);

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
    public async Task Ui_exception_surfaces_rate_limited_banner_and_respects_slot_priority_and_dismissal()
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
        Assert.Equal(ui.Host.Lan.ListenWarning, ui.Main.Notice);

        var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        ui.Main.UtcNow = () => now;

        // UI thread exception takes higher priority over LAN warning.
        Assert.True(ui.Main.ReportUiException(new InvalidOperationException("Button handler failed")));
        UiHarness.Pump();
        Assert.True(ui.Main.HasNotice);
        Assert.Contains("Button handler failed", ui.Main.Notice);
        Assert.True(ui.Main.ShowNoticeLogAction);
        Assert.False(ui.Main.CanRetryNotice);

        // Repeated UI exceptions inside cooldown are rate-limited and do not overwrite the banner.
        now = now.AddSeconds(1);
        Assert.False(ui.Main.ReportUiException(new InvalidOperationException("Repeated storm error")));
        UiHarness.Pump();
        Assert.Contains("Button handler failed", ui.Main.Notice);

        // Dismissing the UI exception reveals the still-active lower-priority LAN warning.
        ui.Main.DismissNoticeCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(ui.Main.HasNotice);
        Assert.Equal(ui.Host.Lan.ListenWarning, ui.Main.Notice);

        // Dismissing the LAN warning hides the banner cleanly.
        ui.Main.DismissNoticeCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(ui.Main.HasNotice);

        // After the cooldown elapses, a new UI exception surfaces again.
        now = now.Add(MainViewModel.UiExceptionCooldown).AddSeconds(1);
        Assert.True(ui.Main.ReportUiException(new InvalidOperationException("After cooldown")));
        UiHarness.Pump();
        Assert.True(ui.Main.HasNotice);
        Assert.Contains("After cooldown", ui.Main.Notice);

        ui.Main.DismissNoticeCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(ui.Main.HasNotice);
        Assert.Empty(ui.BindingErrors);
    }
}
