using System.Net;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Sparkie.App.Controls;
using Sparkie.App.ViewModels;
using Sparkie.App.Views;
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

    private const string SavedKey = "govee-saved-key";

    private static InMemorySecretStore StoreWithKey()
    {
        var store = new InMemorySecretStore();
        store.Save(ISecretStore.GoveeApiKeyName, SavedKey);
        return store;
    }

    private static int ControlRequests(UiHarness ui) =>
        ui.Cloud.DetailedRequests.Count(r => r.Uri == GoveeCloudClient.DeviceControlUri);

    private static async Task<AmbientPageViewModel> OpenBrowserAsync(UiHarness ui)
    {
        ui.ShowPage(AppPage.Ambient);
        var vm = ui.Main.AmbientPage;
        vm.IsDeviceSceneMode = true;
        Assert.True(await UiHarness.WaitUntilAsync(() => vm.FilteredDeviceScenes.Count > 0, Timeout));
        return vm;
    }

    private static Task LaunchAsync(AmbientPageViewModel vm, string name) =>
        vm.SelectDeviceSceneAsync(vm.FilteredDeviceScenes.Single(s => s.Name == name));

    [AvaloniaFact]
    public async Task Launch_WhileSyncing_HandsOverWifiLights_KeepsTheBluetoothLight_AndStartsScenesAgainWithSync()
    {
        await using var ui = UiHarness.Create(CreateWifiAndBleConfig(), secretStore: StoreWithKey());
        ConfigureMockScenes(ui.Cloud);
        ui.Host.Config.Lighting.Mode = LightingMode.SolidColor;
        await ui.Main.StartSyncAsync();
        var vm = await OpenBrowserAsync(ui);
        Assert.Equal(0, ControlRequests(ui));

        await LaunchAsync(vm, "Sunrise");
        UiHarness.Pump();

        Assert.Equal(2, ControlRequests(ui));
        Assert.Equal(LightingMode.DeviceScene, ui.Main.Devices[0].EffectiveLightingMode);
        Assert.Equal(LightingMode.DeviceScene, ui.Main.Devices[1].EffectiveLightingMode);
        Assert.Equal(LightingMode.SolidColor, ui.Main.Devices[2].EffectiveLightingMode);
        Assert.False(ui.Host.Engine.HasOutputFor("desk-bars"));
        Assert.False(ui.Host.Engine.HasOutputFor("floor-lamp"));
        Assert.True(ui.Host.Engine.HasOutputFor("bedside-ble"));
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.Devices[0].StatusText == "Playing Sunrise on the light itself", Timeout));

        // The tab stays open, and nothing starts the scene again by itself.
        await Task.Delay(400, TestContext.Current.CancellationToken);
        UiHarness.Pump();
        Assert.True(vm.IsDeviceSceneMode);
        Assert.Equal(2, ControlRequests(ui));

        // Stopping leaves the scenes alone; the next start plays them again.
        await ui.Main.StopSyncAsync();
        Assert.Equal(2, ControlRequests(ui));
        await ui.Main.StartSyncAsync();
        Assert.True(await UiHarness.WaitUntilAsync(() => ControlRequests(ui) == 4 && !vm.IsLaunchingDeviceScene, Timeout));
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task FailedLaunch_PutsBackWhatTheLightsShowed_AndExplainsWhy()
    {
        await using var ui = UiHarness.Create(CreateWifiAndBleConfig(), secretStore: StoreWithKey());
        ConfigureMockScenes(ui.Cloud);
        var respond = ui.Cloud.RespondRequest!;
        var failFor = "";
        ui.Cloud.RespondRequest = (method, uri, body) =>
            uri == GoveeCloudClient.DeviceControlUri && body!.Contains(failFor, StringComparison.OrdinalIgnoreCase)
                ? (HttpStatusCode.InternalServerError, "")
                : respond(method, uri, body);
        ui.Host.Config.Lighting.Mode = LightingMode.SolidColor;
        var vm = await OpenBrowserAsync(ui);

        // No light starts it: everything is as before.
        await LaunchAsync(vm, "Sunrise");
        UiHarness.Pump();
        Assert.Equal(LightingMode.SolidColor, ui.Host.Config.Lighting.Mode);
        Assert.All(ui.Main.Devices, d => Assert.False(d.HasLightingOverride));
        Assert.True(vm.HasDeviceSceneError);
        Assert.Contains("Desk Bars, Floor Lamp", vm.DeviceSceneError);
        Assert.False(vm.IsLaunchingDeviceScene);

        // One light starts it: the scene stays picked, and the other light is named.
        failFor = "11:22:33:44:55:66:77:88";
        vm.IsDeviceSceneMode = true;
        Assert.True(await UiHarness.WaitUntilAsync(() => vm.FilteredDeviceScenes.Count > 0, Timeout));
        await LaunchAsync(vm, "Rainbow");
        UiHarness.Pump();
        Assert.Equal("Rainbow", ui.Host.Config.Lighting.DeviceScene?.Name);
        Assert.Equal(LightingMode.DeviceScene, ui.Host.Config.Lighting.Mode);
        Assert.Contains("Floor Lamp", vm.DeviceSceneError);
        Assert.DoesNotContain("Desk Bars", vm.DeviceSceneError);
        Assert.Contains(vm.DeviceSceneError, ui.VisibleTexts());
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task ResetThenUndo_StartsTheLightsSceneAgain()
    {
        await using var ui = UiHarness.Create(CreateWifiAndBleConfig(), secretStore: StoreWithKey());
        ConfigureMockScenes(ui.Cloud);
        ui.Host.Config.Lighting.Mode = LightingMode.SolidColor;
        await ui.Main.StartSyncAsync();
        ui.ShowPage(AppPage.Ambient);
        var vm = ui.Main.AmbientPage;
        var desk = ui.Main.Devices[0];
        vm.SelectedTarget = vm.Targets.Single(t => ReferenceEquals(t.Device, desk));
        await OpenBrowserAsync(ui);

        await LaunchAsync(vm, "Fireworks"); // Only this light has it.
        Assert.Equal(1, ControlRequests(ui));
        Assert.Equal(LightingMode.DeviceScene, desk.Model.LightingOverride?.Mode);
        Assert.Equal(LightingMode.SolidColor, ui.Host.Config.Lighting.Mode);

        vm.ClearSelectedTargetOverrideCommand.Execute(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Host.Engine.HasOutputFor("desk-bars"), Timeout));
        await Task.Delay(400, TestContext.Current.CancellationToken);
        UiHarness.Pump();
        Assert.Equal(1, ControlRequests(ui));

        await vm.UndoClearedOverridesCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ControlRequests(ui) == 2 && !vm.IsLaunchingDeviceScene, Timeout));
        Assert.Equal("Fireworks", desk.EffectiveLighting.DeviceScene?.Name);
        Assert.False(ui.Host.Engine.HasOutputFor("desk-bars"));
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task SelectDeviceScene_RoomWithPoweredOffLight_WhileSyncing_SendsOneControlPostPerLight_AndRollsBackOn429()
    {
        var config = CreateWifiAndBleConfig();
        config.Devices[0].Room = "Office";
        config.Devices[1].Room = "Office";
        config.Lighting.Mode = LightingMode.SolidColor;

        await using var ui = UiHarness.Create(config, secretStore: StoreWithKey());
        ConfigureMockScenes(ui.Cloud);
        var defaultRespond = ui.Cloud.RespondRequest!;
        var rateLimitControl = false;
        ui.Cloud.RespondRequest = (method, uri, body) =>
            rateLimitControl && uri == GoveeCloudClient.DeviceControlUri
                ? (HttpStatusCode.TooManyRequests, "")
                : defaultRespond(method, uri, body);

        await ui.Main.StartSyncAsync();
        var desk = ui.Main.Devices[0];
        var floor = ui.Main.Devices[1];
        Assert.True(await UiHarness.WaitUntilAsync(
            () => ui.Host.Engine.HasOutputFor("desk-bars") && ui.Host.Engine.HasOutputFor("floor-lamp"), Timeout));

        await ui.Main.PowerOffLightAsync(floor, TestContext.Current.CancellationToken);
        Assert.False(desk.IsSessionPoweredOff);
        Assert.True(floor.IsSessionPoweredOff);

        ui.ShowPage(AppPage.Ambient);
        var vm = ui.Main.AmbientPage;
        vm.SelectedTarget = vm.Targets.Single(t => t.IsRoom && t.RoomName == "Office");
        vm.IsDeviceSceneMode = true;
        Assert.True(await UiHarness.WaitUntilAsync(() => vm.FilteredDeviceScenes.Count > 0, Timeout));
        Assert.Equal(0, ControlRequests(ui));

        // 1. HTTP 429 on control: no duplicate fire-and-forget launch, clean rollback, error preserved, woken light resumes streaming.
        rateLimitControl = true;
        await LaunchAsync(vm, "Sunrise");
        UiHarness.Pump();

        Assert.False(floor.IsSessionPoweredOff);
        Assert.Equal(1, ControlRequests(ui));
        Assert.True(vm.HasDeviceSceneError);
        Assert.Equal(LightingMode.SolidColor, desk.EffectiveLightingMode);
        Assert.Equal(LightingMode.SolidColor, floor.EffectiveLightingMode);
        Assert.False(desk.HasLightingOverride);
        Assert.False(floor.HasLightingOverride);
        Assert.True(await UiHarness.WaitUntilAsync(
            () => ui.Host.Engine.HasOutputFor("desk-bars") && ui.Host.Engine.HasOutputFor("floor-lamp"), Timeout));
        await Task.Delay(300, TestContext.Current.CancellationToken);
        UiHarness.Pump();
        Assert.Equal(1, ControlRequests(ui));

        // 2. Normal launch for the same room with a powered-off light sends exactly one control POST per compatible light.
        rateLimitControl = false;
        await ui.Main.PowerOffLightAsync(floor, TestContext.Current.CancellationToken);
        Assert.True(floor.IsSessionPoweredOff);

        vm.IsDeviceSceneMode = true;
        Assert.True(await UiHarness.WaitUntilAsync(() => vm.FilteredDeviceScenes.Count > 0, Timeout));
        var beforeSuccess = ui.Cloud.DetailedRequests.Count(r => r.Uri == GoveeCloudClient.DeviceControlUri);

        await LaunchAsync(vm, "Sunrise");
        UiHarness.Pump();

        Assert.False(floor.IsSessionPoweredOff);
        Assert.Equal(LightingMode.DeviceScene, desk.EffectiveLightingMode);
        Assert.Equal(LightingMode.DeviceScene, floor.EffectiveLightingMode);
        Assert.Equal("Sunrise", desk.EffectiveLighting.DeviceScene?.Name);
        Assert.Equal("Sunrise", floor.EffectiveLighting.DeviceScene?.Name);
        Assert.False(ui.Host.Engine.HasOutputFor("desk-bars"));
        Assert.False(ui.Host.Engine.HasOutputFor("floor-lamp"));
        Assert.False(vm.HasDeviceSceneError);

        await Task.Delay(300, TestContext.Current.CancellationToken);
        UiHarness.Pump();
        var controlBodies = ui.Cloud.DetailedRequests
            .Where(r => r.Uri == GoveeCloudClient.DeviceControlUri)
            .Skip(beforeSuccess)
            .Select(r => r.Body ?? "")
            .ToList();
        Assert.Equal(2, controlBodies.Count);
        Assert.Single(controlBodies, b => b.Contains("AA:BB:CC:DD:EE:FF:00:11", StringComparison.OrdinalIgnoreCase));
        Assert.Single(controlBodies, b => b.Contains("11:22:33:44:55:66:77:88", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task SelectDeviceScene_SinglePoweredOffLight_WhileSyncing_SendsOneControlPost_RollsBackOnFailure_AndManualWakeStillReconciles()
    {
        var config = CreateWifiAndBleConfig();
        config.Lighting.Mode = LightingMode.SolidColor;

        await using var ui = UiHarness.Create(config, secretStore: StoreWithKey());
        ConfigureMockScenes(ui.Cloud);
        var defaultRespond = ui.Cloud.RespondRequest!;
        var failControl = false;
        ui.Cloud.RespondRequest = (method, uri, body) =>
            failControl && uri == GoveeCloudClient.DeviceControlUri
                ? (HttpStatusCode.TooManyRequests, "")
                : defaultRespond(method, uri, body);

        await ui.Main.StartSyncAsync();
        var desk = ui.Main.Devices[0];
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Host.Engine.HasOutputFor("desk-bars"), Timeout));

        ui.ShowPage(AppPage.Ambient);
        var vm = ui.Main.AmbientPage;
        vm.SelectedTarget = vm.Targets.Single(t => ReferenceEquals(t.Device, desk));
        vm.IsDeviceSceneMode = true;
        Assert.True(await UiHarness.WaitUntilAsync(() => vm.FilteredDeviceScenes.Count > 0, Timeout));

        // 1. Powered-off single light failing with HTTP 429 sends only one control POST and rolls back cleanly.
        await ui.Main.PowerOffLightAsync(desk, TestContext.Current.CancellationToken);
        Assert.True(desk.IsSessionPoweredOff);

        failControl = true;
        await LaunchAsync(vm, "Fireworks");
        UiHarness.Pump();

        Assert.False(desk.IsSessionPoweredOff);
        Assert.Equal(1, ControlRequests(ui));
        Assert.True(vm.HasDeviceSceneError);
        Assert.Equal(LightingMode.SolidColor, desk.EffectiveLightingMode);
        Assert.False(desk.HasLightingOverride);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Host.Engine.HasOutputFor("desk-bars"), Timeout));

        // 2. Powered-off single light succeeding sends exactly one control POST.
        failControl = false;
        await ui.Main.PowerOffLightAsync(desk, TestContext.Current.CancellationToken);
        Assert.True(desk.IsSessionPoweredOff);

        vm.IsDeviceSceneMode = true;
        Assert.True(await UiHarness.WaitUntilAsync(() => vm.FilteredDeviceScenes.Count > 0, Timeout));
        await LaunchAsync(vm, "Fireworks");
        UiHarness.Pump();

        Assert.False(desk.IsSessionPoweredOff);
        Assert.Equal(LightingMode.DeviceScene, desk.EffectiveLightingMode);
        Assert.Equal("Fireworks", desk.EffectiveLighting.DeviceScene?.Name);
        Assert.False(ui.Host.Engine.HasOutputFor("desk-bars"));
        Assert.False(vm.HasDeviceSceneError);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        UiHarness.Pump();
        Assert.Equal(2, ControlRequests(ui));

        // 3. Manual WakeLightAsync with default reconcileDeviceScenes still reconciles and re-launches the device scene.
        await ui.Main.PowerOffLightAsync(desk, TestContext.Current.CancellationToken);
        Assert.True(desk.IsSessionPoweredOff);

        await ui.Main.WakeLightAsync(desk);
        Assert.True(await UiHarness.WaitUntilAsync(() => ControlRequests(ui) == 3 && !vm.IsLaunchingDeviceScene, Timeout));
        Assert.False(desk.IsSessionPoweredOff);
        Assert.Equal(LightingMode.DeviceScene, desk.EffectiveLightingMode);
        Assert.Equal("Fireworks", desk.EffectiveLighting.DeviceScene?.Name);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task LightModeMenu_WithoutAScene_OpensThePickerForThatLight_AndLaterGoesBackToItsScene()
    {
        await using var ui = UiHarness.Create(CreateWifiAndBleConfig(), secretStore: StoreWithKey());
        ConfigureMockScenes(ui.Cloud);
        ui.ShowPage(AppPage.Sync);
        var vm = ui.Main.AmbientPage;
        var desk = ui.Main.Devices[0];
        var opened = 0;
        using var tray = new TrayFlyoutViewModel(ui.Main, () => opened++, static () => { });

        desk.SetLightingModeCommand.Execute(LightingMode.DeviceScene);
        UiHarness.Pump();
        Assert.Equal(AppPage.Ambient, ui.Main.CurrentPage);
        Assert.Same(desk, vm.SelectedTarget.Device);
        Assert.True(vm.IsDeviceSceneMode);
        Assert.False(desk.HasLightingOverride);
        Assert.Equal(1, opened);

        Assert.True(await UiHarness.WaitUntilAsync(() => vm.FilteredDeviceScenes.Count > 0, Timeout));
        await LaunchAsync(vm, "Reading");
        desk.SetLightingModeCommand.Execute(LightingMode.SolidColor);
        Assert.Equal(LightingMode.SolidColor, desk.EffectiveLightingMode);
        desk.SetLightingModeCommand.Execute(LightingMode.DeviceScene);
        Assert.Equal(LightingMode.DeviceScene, desk.EffectiveLightingMode);
        Assert.Equal("Reading", desk.LightingModeBadge);
        Assert.Equal(1, opened);

        // A Bluetooth light can't play any: the page says so, and its mode stays.
        var lamp = ui.Main.Devices[2];
        lamp.SetLightingModeCommand.Execute(LightingMode.DeviceScene);
        UiHarness.Pump();
        Assert.Same(lamp, vm.SelectedTarget.Device);
        Assert.NotEqual(LightingMode.DeviceScene, lamp.EffectiveLightingMode);
        Assert.Contains("Bedside Lamp (Bluetooth)", vm.UnsupportedDeviceSceneTargetsText);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task AmbientPower_WithoutAPickedScene_AsksForOneInsteadOfDarkeningTheLights()
    {
        await using var ui = UiHarness.Create(CreateWifiAndBleConfig(), secretStore: StoreWithKey());
        ConfigureMockScenes(ui.Cloud);
        var vm = await OpenBrowserAsync(ui);

        await vm.ToggleAmbientCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.False(ui.Main.IsSyncing);
        Assert.Equal(LightingMode.ScreenSync, ui.Host.Config.Lighting.Mode);
        Assert.Contains("Pick a scene below to start it.", ui.VisibleTexts());
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Tray_ShowsThePlayingScene_WithoutBrightness_AndOpensItsTab()
    {
        var config = CreateWifiAndBleConfig();
        config.Devices.RemoveAt(2);
        config.Lighting = new LightingSettings
        {
            Mode = LightingMode.DeviceScene,
            DeviceScene = new DeviceSceneSelection { SceneId = 3853, ParamId = 4280, Name = "Sunrise" },
        };
        await using var ui = UiHarness.Create(config, secretStore: StoreWithKey());
        ConfigureMockScenes(ui.Cloud);
        using var tray = new TrayFlyoutViewModel(ui.Main, static () => { }, static () => { });
        var window = new Window { Width = 380, SizeToContent = SizeToContent.Height, Content = new TrayFlyoutView { DataContext = tray } };
        window.Show();
        try
        {
            UiHarness.Pump();
            Assert.True(tray.IsDeviceSceneMode);
            Assert.False(tray.ShowBrightness);
            Assert.Contains("Sunrise · playing on the lights", UiHarness.VisibleTexts(window));
            UiHarness.Screenshot(window, "tray-flyout-device-scene");

            tray.OpenAmbientCommand.Execute(LightingMode.DeviceScene);
            Assert.Equal(AppPage.Ambient, ui.Main.CurrentPage);
            Assert.True(ui.Main.AmbientPage.IsDeviceSceneMode);

            tray.IsSolidColorMode = true;
            UiHarness.Pump();
            Assert.False(tray.IsDeviceSceneMode);
            Assert.True(tray.ShowBrightness);
        }
        finally
        {
            window.Close();
        }

        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task ConnectionTab_SyncDelaySlider_ShowsSavesAndResets()
    {
        await using var ui = UiHarness.Create(CreateWifiAndBleConfig());
        ui.ShowPage(AppPage.Lights);
        var page = ui.Main.LightsPage;
        page.SelectedDevice = ui.Main.Devices[0];
        page.SelectedDetailTab = DevicesPageViewModel.ConnectionTab;
        UiHarness.Pump();

        var slider = ui.Window.GetVisualDescendants().OfType<Slider>().Single(s => s.Name == "SyncDelaySlider");
        Assert.Equal("Sync delay", AutomationProperties.GetName(slider));
        Assert.Contains(SliderReset.ResetHintSuffix, ToolTip.GetTip(slider) as string);
        Assert.Equal((0, DeviceConfig.MaxSyncDelayMs), (slider.Value, slider.Maximum));
        Assert.Equal("Off", ui.Main.Devices[0].SyncDelayText);

        slider.Value = 120;
        UiHarness.Pump();
        Assert.Equal(120, ui.Main.Devices[0].Model.SyncDelayMs);
        Assert.Contains("120 ms", ui.VisibleTexts());
        Assert.Equal(0, ui.Main.Devices[1].Model.SyncDelayMs);
        slider.BringIntoView();
        ui.Screenshot("lights-connection-sync-delay");
        Assert.True(await UiHarness.WaitUntilAsync(
            () => ConfigStore.Load(ui.ConfigPath, out _).Devices[0].SyncDelayMs == 120, Timeout));

        slider.Focus();
        ui.Window.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
        UiHarness.Pump();
        Assert.Equal(0, ui.Main.Devices[0].Model.SyncDelayMs);
        Assert.Equal("Off", ui.Main.Devices[0].SyncDelayText);
        Assert.Empty(ui.BindingErrors);
    }

#if WINDOWS
    [Fact]
    public void WindowsSecretStore_RoundTrips_AndNeverWritesTheKeyAsText()
    {
        var folder = Directory.CreateTempSubdirectory("sparkie-secret-");
        try
        {
            var store = new Sparkie.Platform.Windows.WindowsSecretStore(folder.FullName);
            Assert.Null(store.Load(ISecretStore.GoveeApiKeyName));
            store.Save(ISecretStore.GoveeApiKeyName, SavedKey);
            Assert.Equal(SavedKey, new Sparkie.Platform.Windows.WindowsSecretStore(folder.FullName).Load(ISecretStore.GoveeApiKeyName));

            var file = Assert.Single(folder.GetFiles());
            Assert.DoesNotContain(SavedKey, System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(file.FullName)));

            // A file from another Windows account (or a damaged one) counts as no key.
            File.WriteAllBytes(file.FullName, [1, 2, 3, 4]);
            Assert.Null(store.Load(ISecretStore.GoveeApiKeyName));
            store.Delete(ISecretStore.GoveeApiKeyName);
            Assert.Empty(folder.GetFiles());
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }
#endif
}
