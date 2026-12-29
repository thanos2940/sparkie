using System.Net;
using Avalonia.Headless.XUnit;
using Sparkie.App.ViewModels;
using Sparkie.Core.Cloud;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Lighting;
using Sparkie.Core.Tests.Fakes;
using Xunit;

namespace Sparkie.App.Tests;

public sealed class DeviceScenesUiTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private static AppConfig CreateWifiAndBleConfig() =>
        new()
        {
            Devices =
            [
                new DeviceConfig
                {
                    Id = "desk-bars",
                    Name = "Desk Bars",
                    Sku = "H6056",
                    LanDeviceId = "AA:BB:CC:DD:EE:FF:00:11",
                    Address = "LAN",
                    Transport = TransportKind.Lan,
                    Enabled = true,
                    SegmentCount = 10,
                },
                new DeviceConfig
                {
                    Id = "floor-lamp",
                    Name = "Floor Lamp",
                    Sku = "H6076",
                    LanDeviceId = "11:22:33:44:55:66:77:88",
                    Address = "LAN",
                    Transport = TransportKind.Lan,
                    Enabled = true,
                    SegmentCount = 10,
                },
                new DeviceConfig
                {
                    Id = "bedside-ble",
                    Name = "Bedside Lamp",
                    Sku = "H6008",
                    Address = "A4:C1:38:12:E1:4F",
                    Transport = TransportKind.Ble,
                    Enabled = true,
                    SegmentCount = 1,
                },
            ],
        };

    private static void ConfigureMockScenes(FakeGoveeCloud cloud)
    {
        cloud.RespondRequest = (_, uri, body) =>
        {
            if (uri == GoveeCloudClient.DevicesUri)
            {
                return (HttpStatusCode.OK, FakeGoveeCloud.DevicesJson(
                    ("AA:BB:CC:DD:EE:FF:00:11", "H6056", "Desk Bars"),
                    ("11:22:33:44:55:66:77:88", "H6076", "Floor Lamp")));
            }

            if (uri == GoveeCloudClient.DeviceScenesUri)
            {
                if (body is not null && body.Contains("11:22:33:44:55:66:77:88", StringComparison.OrdinalIgnoreCase))
                {
                    return (HttpStatusCode.OK, FakeGoveeCloud.DeviceScenesJson(
                        "H6076",
                        "11:22:33:44:55:66:77:88",
                        ("Sunrise", 3853, 4280),
                        ("Rainbow", 4001, 4300),
                        ("Forest", 5002, 4310),
                        ("Floor Only", 7777, 8888)));
                }

                return (HttpStatusCode.OK, FakeGoveeCloud.DeviceScenesJson(
                    "H6056",
                    "AA:BB:CC:DD:EE:FF:00:11",
                    ("Sunrise", 3853, 4280),
                    ("Rainbow", 4001, 4300),
                    ("Forest", 5002, 4310),
                    ("Fireworks", 6003, 4320),
                    ("Reading", 7004, 4330),
                    ("Nightlight", 8005, 4340)));
            }

            if (uri == GoveeCloudClient.DeviceDiyScenesUri)
            {
                if (body is not null && body.Contains("11:22:33:44:55:66:77:88", StringComparison.OrdinalIgnoreCase))
                {
                    return (HttpStatusCode.OK, FakeGoveeCloud.DeviceDiyScenesJson(
                        "H6076",
                        "11:22:33:44:55:66:77:88",
                        ("Cyberpunk Desk", 900100)));
                }

                return (HttpStatusCode.OK, FakeGoveeCloud.DeviceDiyScenesJson(
                    "H6056",
                    "AA:BB:CC:DD:EE:FF:00:11",
                    ("Cyberpunk Desk", 900100),
                    ("Lo-Fi Study", 900200)));
            }

            if (uri == GoveeCloudClient.DeviceControlUri)
            {
                return (HttpStatusCode.OK, FakeGoveeCloud.ControlSuccessJson());
            }

            return (HttpStatusCode.NotFound, "");
        };
    }

    [AvaloniaFact]
    public async Task DeviceScenes_InlineSetup_BrowserFilters_Launch_AndMultiLightIntersection()
    {
        await using var ui = UiHarness.Create(CreateWifiAndBleConfig());
        ConfigureMockScenes(ui.Cloud);

        ui.ShowPage(AppPage.Ambient);
        var vm = ui.Main.AmbientPage;

        // 1. Switching to Device scenes without a saved key shows inline setup prompt.
        vm.IsDeviceSceneMode = true;
        UiHarness.Pump();
        Assert.True(vm.IsDeviceSceneMode);
        Assert.True(vm.ShowDeviceSceneApiKeySetup);
        Assert.False(vm.ShowDeviceSceneBrowser);
        Assert.Contains("Device scenes", ui.VisibleTexts());
        ui.Screenshot("device-scenes-setup");

        // 2. Saving API key stores it in ISecretStore (never config.json) and fetches common scenes.
        vm.DeviceSceneApiKeyInput = "govee-test-key-xyz";
        await vm.SaveDeviceSceneApiKeyCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => vm.ShowDeviceSceneBrowser && vm.FilteredDeviceScenes.Count > 0, Timeout));

        Assert.Equal("govee-test-key-xyz", ui.Secrets.Load(ISecretStore.GoveeApiKeyName));
        var configText = await File.ReadAllTextAsync(ui.ConfigPath, TestContext.Current.CancellationToken);
        Assert.DoesNotContain("govee-test-key-xyz", configText);

        // "All lights" has 2 Wi-Fi lights + 1 BLE light -> shows Bluetooth-only notice and common scenes only.
        Assert.True(vm.HasUnsupportedDeviceSceneTargets);
        Assert.Contains("Bedside Lamp", vm.UnsupportedDeviceSceneTargetsText);
        Assert.Contains(vm.FilteredDeviceScenes, s => s.Name == "Sunrise");
        Assert.Contains(vm.FilteredDeviceScenes, s => s.Name == "Cyberpunk Desk");
        Assert.DoesNotContain(vm.FilteredDeviceScenes, s => s.Name == "Floor Only");
        Assert.DoesNotContain(vm.FilteredDeviceScenes, s => s.Name == "Fireworks");

        // 3. Filter by source: DIY only, then Built-in only, then All.
        vm.IsDeviceSceneSourceDiy = true;
        UiHarness.Pump();
        Assert.Equal("Cyberpunk Desk", Assert.Single(vm.FilteredDeviceScenes).Name);

        vm.IsDeviceSceneSourceBuiltIn = true;
        UiHarness.Pump();
        Assert.DoesNotContain(vm.FilteredDeviceScenes, s => s.IsDiy);
        Assert.Equal(3, vm.FilteredDeviceScenes.Count);

        vm.IsDeviceSceneSourceAll = true;
        UiHarness.Pump();

        // 4. Filter by search query.
        vm.DeviceSceneSearchQuery = "sun";
        UiHarness.Pump();
        Assert.Equal("Sunrise", Assert.Single(vm.FilteredDeviceScenes).Name);
        vm.DeviceSceneSearchQuery = "";
        UiHarness.Pump();

        // 5. Launch "Sunrise" on All lights -> sends POST /router/api/v1/device/control for both Wi-Fi lights.
        var sunrise = vm.FilteredDeviceScenes.Single(s => s.Name == "Sunrise");
        sunrise.SelectCommand.Execute(null);
        Assert.True(await UiHarness.WaitUntilAsync(() =>
            ui.Cloud.DetailedRequests.Count(r => r.Uri == GoveeCloudClient.DeviceControlUri) == 2 &&
            !vm.IsLaunchingDeviceScene, Timeout));

        Assert.Equal(LightingMode.DeviceScene, ui.Host.Config.Lighting.Mode);
        Assert.Equal("Sunrise", ui.Host.Config.Lighting.DeviceScene?.Name);
        Assert.Equal(3853, ui.Host.Config.Lighting.DeviceScene?.SceneId);
        Assert.Equal(4280, ui.Host.Config.Lighting.DeviceScene?.ParamId);
        Assert.True(sunrise.IsSelected);

        // Capture screenshots at 1280px and 1000px to verify responsive layout.
        ui.Window.Width = 1280;
        ui.Window.Height = 900;
        UiHarness.Pump();
        ui.Screenshot("device-scenes-browser-1280");

        ui.Window.Width = 1000;
        ui.Window.Height = 800;
        UiHarness.Pump();
        ui.Screenshot("device-scenes-browser-1000");

        // 6. Manual Refresh re-queries Govee OpenAPI v2.
        var sceneRequestsBefore = ui.Cloud.DetailedRequests.Count(r => r.Uri == GoveeCloudClient.DeviceScenesUri);
        await vm.RefreshDeviceScenesCommand.ExecuteAsync(null);
        Assert.True(ui.Cloud.DetailedRequests.Count(r => r.Uri == GoveeCloudClient.DeviceScenesUri) > sceneRequestsBefore);

        // 7. Clearing key from Lights page removes it from ISecretStore and returns Ambient page to setup prompt.
        ui.ShowPage(AppPage.Lights);
        Assert.True(ui.Main.LightsPage.HasSavedApiKey);
        ui.Main.LightsPage.ClearSavedApiKeyCommand.Execute(null);
        UiHarness.Pump();

        Assert.False(ui.Main.LightsPage.HasSavedApiKey);
        Assert.Null(ui.Secrets.Load(ISecretStore.GoveeApiKeyName));
        Assert.True(vm.ShowDeviceSceneApiKeySetup);
        Assert.Empty(ui.BindingErrors);
    }
}
