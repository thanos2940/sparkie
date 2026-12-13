using System.Net;
using System.Text;
using Avalonia.Headless.XUnit;
using Sparkie.App.Services;
using Sparkie.App.ViewModels;
using Xunit;

namespace Sparkie.App.Tests;

public sealed class UpdateUiTests
{
    [AvaloniaFact]
    public async Task Checking_for_updates_shows_banner_and_settings_controls_without_binding_errors()
    {
        var handler = new FakeReleaseHandler();
        await using var ui = UiHarness.Create(UiTests.DemoConfig(), handler);

        Assert.False(ui.Main.ShowUpdateBanner);
        await ui.Main.CheckForUpdatesAsync(silent: false);
        UiHarness.Pump();

        Assert.True(ui.Main.HasAvailableUpdate);
        Assert.True(ui.Main.ShowUpdateBanner);
        Assert.Equal("Sparkie 9.9.9 is available", ui.Main.UpdateBannerTitle);
        Assert.Contains("Sparkie 9.9.9 is available", ui.VisibleTexts());

        // Dismiss hides the top banner, while Settings still shows the available update.
        ui.Main.DismissUpdateBannerCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(ui.Main.ShowUpdateBanner);

        ui.ShowPage(AppPage.Settings);
        var texts = ui.VisibleTexts().ToList();
        Assert.Contains("Check for updates when Sparkie opens", texts);
        Assert.Contains("Check for updates", texts);

        ui.Main.SettingsPage.CheckForUpdatesOnLaunch = false;
        Assert.False(ui.Host.Config.CheckForUpdatesOnLaunch);

        // Verify swap script contains PID wait, backup, move, and relaunch.
        var script = AppUpdater.BuildSwapScript(12345, @"C:\Temp\Sparkie-9.9.9.exe", @"C:\Apps\Sparkie.exe");
        Assert.Contains("set \"PID=12345\"", script);
        Assert.Contains("Sparkie-9.9.9.exe", script);
        Assert.Contains("start \"\" \"%TARGET%\"", script);

        Assert.Empty(ui.BindingErrors);
    }

    private sealed class FakeReleaseHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            const string json = """
                {
                  "tag_name": "v9.9.9",
                  "name": "Sparkie v9.9.9",
                  "body": "Test release",
                  "html_url": "https://example.test/releases/v9.9.9",
                  "draft": false,
                  "prerelease": false,
                  "assets": [
                    {
                      "name": "Sparkie.exe",
                      "size": 1024,
                      "browser_download_url": "https://example.test/Sparkie.exe"
                    }
                  ]
                }
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
        }
    }
}
