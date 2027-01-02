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
using Sparkie.Core.Color;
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

    [AvaloniaFact]
    public async Task ToggleAmbient_OnDeviceScenesTab_PreservesIncompatibleLights_AcrossSingleRoomAndAllLights()
    {
        var config = CreateWifiAndBleConfig();
        config.Devices[1].Room = "Bedroom";
        config.Devices[2].Room = "Bedroom";
        config.Devices.Add(new DeviceConfig
        {
            Id = "hall-ble",
            Name = "Hall Bulb",
            Sku = "H6008",
            Room = "Hallway",
            Address = "A4:C1:38:12:E1:50",
            Transport = TransportKind.Ble,
            Enabled = true,
            SegmentCount = 1,
        });
        config.Lighting = new LightingSettings
        {
            Mode = LightingMode.SolidColor,
            SolidColor = new Rgb(255, 180, 90),
            DeviceScene = new DeviceSceneSelection { SceneId = 3853, ParamId = 4280, Name = "Sunrise" },
        };

        await using var ui = UiHarness.Create(config, secretStore: StoreWithKey());
        ConfigureMockScenes(ui.Cloud);
        ui.ShowPage(AppPage.Ambient);
        var vm = ui.Main.AmbientPage;
        var desk = ui.Main.Devices[0];
        var floor = ui.Main.Devices[1];
        var bedside = ui.Main.Devices[2];
        var hall = ui.Main.Devices[3];

        vm.IsDeviceSceneMode = true;
        UiHarness.Pump();

        // 1. Single Bluetooth light: refused with an error; mode unchanged and sync stays off.
        vm.SelectedTarget = vm.Targets.Single(t => ReferenceEquals(t.Device, bedside));
        vm.IsDeviceSceneMode = true;
        UiHarness.Pump();
        await vm.ToggleAmbientCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.False(ui.Main.IsSyncing);
        Assert.NotEqual(LightingMode.DeviceScene, bedside.EffectiveLightingMode);
        Assert.True(vm.HasDeviceSceneError);
        Assert.Contains("Bedside Lamp (Bluetooth)", vm.DeviceSceneError);

        // 2. BLE-only room: refused with an error; mode unchanged and sync stays off.
        vm.SelectedTarget = vm.Targets.Single(t => t.IsRoom && t.RoomKey == "Hallway");
        vm.IsDeviceSceneMode = true;
        UiHarness.Pump();
        await vm.ToggleAmbientCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.False(ui.Main.IsSyncing);
        Assert.NotEqual(LightingMode.DeviceScene, hall.EffectiveLightingMode);
        Assert.True(vm.HasDeviceSceneError);
        Assert.Contains("Hall Bulb (Bluetooth)", vm.DeviceSceneError);

        // 3. Mixed room (Wi-Fi + BLE): only the Wi-Fi light enters DeviceScene; BLE light stays SolidColor with an output slot.
        vm.SelectedTarget = vm.Targets.Single(t => t.IsRoom && t.RoomKey == "Bedroom");
        vm.IsDeviceSceneMode = true;
        UiHarness.Pump();
        await vm.ToggleAmbientCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && !vm.IsLaunchingDeviceScene, Timeout));
        UiHarness.Pump();

        Assert.Equal(LightingMode.DeviceScene, floor.EffectiveLightingMode);
        Assert.Equal(LightingMode.SolidColor, bedside.EffectiveLightingMode);
        Assert.False(ui.Host.Engine.HasOutputFor("floor-lamp"));
        Assert.True(ui.Host.Engine.HasOutputFor("bedside-ble"));

        // 4. All lights toggle from stopped: global enters DeviceScene, BLE lights are preserved with SolidColor overrides.
        await ui.Main.StopSyncAsync();
        floor.ClearLightingOverride();
        vm.SelectedTarget = vm.Targets[0]; // All lights
        vm.IsDeviceSceneMode = true;
        UiHarness.Pump();

        await vm.ToggleAmbientCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && !vm.IsLaunchingDeviceScene, Timeout));
        UiHarness.Pump();

        Assert.Equal(LightingMode.DeviceScene, ui.Host.Config.Lighting.Mode);
        Assert.Equal(LightingMode.DeviceScene, desk.EffectiveLightingMode);
        Assert.Equal(LightingMode.DeviceScene, floor.EffectiveLightingMode);
        Assert.Equal(LightingMode.SolidColor, bedside.EffectiveLightingMode);
        Assert.Equal(LightingMode.SolidColor, hall.EffectiveLightingMode);
        Assert.True(bedside.HasLightingOverride);
        Assert.True(hall.HasLightingOverride);
        Assert.False(ui.Host.Engine.HasOutputFor("desk-bars"));
        Assert.False(ui.Host.Engine.HasOutputFor("floor-lamp"));
        Assert.True(ui.Host.Engine.HasOutputFor("bedside-ble"));
        Assert.True(ui.Host.Engine.HasOutputFor("hall-ble"));
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task AmbientAll_OnDeviceScenesTab_PreservesIncompatibleLights_AndRestoresCleanlyOnUndo()
    {
        var config = CreateWifiAndBleConfig();
        config.Devices.Add(new DeviceConfig
        {
            Id = "hall-ble",
            Name = "Hall Bulb",
            Sku = "H6008",
            Address = "A4:C1:38:12:E1:50",
            Transport = TransportKind.Ble,
            Enabled = true,
            SegmentCount = 1,
        });
        config.Lighting = new LightingSettings
        {
            Mode = LightingMode.ScreenSync,
            DeviceScene = new DeviceSceneSelection { SceneId = 3853, ParamId = 4280, Name = "Sunrise" },
        };

        await using var ui = UiHarness.Create(config, secretStore: StoreWithKey());
        ConfigureMockScenes(ui.Cloud);
        ui.ShowPage(AppPage.Ambient);
        var vm = ui.Main.AmbientPage;
        var desk = ui.Main.Devices[0];
        var floor = ui.Main.Devices[1];
        var bedside = ui.Main.Devices[2];
        var hall = ui.Main.Devices[3];

        // Desk Bars (Wi-Fi) has a Scene override; Hall Bulb (BLE) has a Gradient override; Bedside Lamp (BLE) follows global ScreenSync.
        desk.SetLightingOverride(new LightingSettings { Mode = LightingMode.Scene, SceneId = "sunset" });
        hall.SetLightingOverride(new LightingSettings { Mode = LightingMode.Gradient });
        ui.Main.RefreshLightingStatus();

        vm.IsDeviceSceneMode = true;
        UiHarness.Pump();

        await vm.RequestAmbientAllCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && !vm.IsLaunchingDeviceScene, Timeout));
        UiHarness.Pump();

        // No confirmation modal; compatible override cleared; incompatible lights preserved; UndoBar mentions only Desk Bars.
        Assert.False(vm.IsAmbientAllConfirmationOpen);
        Assert.Equal(LightingMode.DeviceScene, ui.Host.Config.Lighting.Mode);
        Assert.False(desk.HasLightingOverride);
        Assert.Equal(LightingMode.DeviceScene, desk.EffectiveLightingMode);
        Assert.Equal(LightingMode.DeviceScene, floor.EffectiveLightingMode);
        Assert.True(bedside.HasLightingOverride);
        Assert.Equal(LightingMode.ScreenSync, bedside.EffectiveLightingMode);
        Assert.True(hall.HasLightingOverride);
        Assert.Equal(LightingMode.Gradient, hall.EffectiveLightingMode);
        Assert.True(ui.Host.Engine.HasOutputFor("bedside-ble"));
        Assert.True(ui.Host.Engine.HasOutputFor("hall-ble"));

        Assert.True(vm.IsOverrideUndoVisible);
        Assert.Contains("Desk Bars", ui.Main.OverrideUndoText);
        Assert.DoesNotContain("Bedside Lamp", ui.Main.OverrideUndoText);
        Assert.DoesNotContain("Hall Bulb", ui.Main.OverrideUndoText);

        // Undo restores global ScreenSync, Desk Bars's Scene override, clears Bedside Lamp's preservation override, and keeps Hall Bulb's Gradient.
        await vm.UndoClearedOverridesCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.False(ui.Main.IsSyncing);
        Assert.False(vm.IsOverrideUndoVisible);
        Assert.Equal(LightingMode.ScreenSync, ui.Host.Config.Lighting.Mode);
        Assert.True(desk.HasLightingOverride);
        Assert.Equal(LightingMode.Scene, desk.EffectiveLightingMode);
        Assert.False(bedside.HasLightingOverride);
        Assert.Equal(LightingMode.ScreenSync, bedside.EffectiveLightingMode);
        Assert.True(hall.HasLightingOverride);
        Assert.Equal(LightingMode.Gradient, hall.EffectiveLightingMode);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task EnablingOrWakingIncompatibleLight_WhileGlobalDeviceSceneActive_PreservesPriorModeAndOutputSlot()
    {
        var config = CreateWifiAndBleConfig();
        config.Devices[2].Enabled = false; // Disabled BLE light
        config.Devices.Add(new DeviceConfig
        {
            Id = "asleep-ble",
            Name = "Asleep Lamp",
            Sku = "H6008",
            Address = "A4:C1:38:12:E1:51",
            Transport = TransportKind.Ble,
            Enabled = true,
            SegmentCount = 1,
        });
        config.Lighting = new LightingSettings
        {
            Mode = LightingMode.SolidColor,
            SolidColor = new Rgb(255, 160, 60),
        };

        await using var ui = UiHarness.Create(config, secretStore: StoreWithKey());
        ConfigureMockScenes(ui.Cloud);
        await ui.Main.StartSyncAsync();

        var disabledBle = ui.Main.Devices[2];
        var asleepBle = ui.Main.Devices[3];

        // Power off asleepBle for the session before launching a global device scene.
        await ui.Main.PowerOffLightAsync(asleepBle);
        Assert.True(asleepBle.IsSessionPoweredOff);

        var vm = await OpenBrowserAsync(ui);
        await LaunchAsync(vm, "Sunrise");
        UiHarness.Pump();

        // Both disabled and session-powered-off BLE lights were protected with SolidColor overrides.
        Assert.Equal(LightingMode.DeviceScene, ui.Host.Config.Lighting.Mode);
        Assert.True(disabledBle.HasLightingOverride);
        Assert.Equal(LightingMode.SolidColor, disabledBle.EffectiveLightingMode);
        Assert.True(asleepBle.HasLightingOverride);
        Assert.Equal(LightingMode.SolidColor, asleepBle.EffectiveLightingMode);

        // Enable the disabled BLE light and wake the powered-off BLE light -> both stay SolidColor and get engine slots.
        disabledBle.Enabled = true;
        await ui.Main.WakeLightAsync(asleepBle);
        Assert.True(await UiHarness.WaitUntilAsync(
            () => ui.Host.Engine.HasOutputFor("bedside-ble") && ui.Host.Engine.HasOutputFor("asleep-ble"),
            Timeout));

        Assert.Equal(LightingMode.SolidColor, disabledBle.EffectiveLightingMode);
        Assert.Equal(LightingMode.SolidColor, asleepBle.EffectiveLightingMode);
        Assert.False(ui.Host.Engine.HasOutputFor("desk-bars"));
        Assert.False(ui.Host.Engine.HasOutputFor("floor-lamp"));
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task LegacyGlobalDeviceScene_WithDisconnectedBluetoothLight_DoesNotCountItAsRunning()
    {
        var config = new AppConfig
        {
            Lighting = new LightingSettings
            {
                Mode = LightingMode.DeviceScene,
                SolidColor = new Rgb(200, 120, 40),
                DeviceScene = new DeviceSceneSelection { SceneId = 3853, ParamId = 4280, Name = "Sunrise" },
            },
            Devices =
            [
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

        await using var ui = UiHarness.Create(config, secretStore: StoreWithKey());
        await ui.Main.StartSyncAsync();
        UiHarness.Pump();

        // Engine keeps the Bluetooth slot alive, and because the fake BLE output is not Running,
        // UpdateSyncSummary must NOT count the incompatible light as running via DeviceScene.
        Assert.True(ui.Host.Engine.HasOutputFor("bedside-ble"));
        var ble = ui.Main.Devices[0];
        ble.ApplyRuntime(OutputState.Connecting, "Connecting…");
        ui.Main.RefreshLightingStatus();
        UiHarness.Pump();

        Assert.Contains("connecting to 1 light", ui.Main.SyncHeadline, StringComparison.OrdinalIgnoreCase);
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
