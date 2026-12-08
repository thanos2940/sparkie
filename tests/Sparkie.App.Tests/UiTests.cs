using System.Net;
using Avalonia.Headless.XUnit;
using Sparkie.App.ViewModels;
using Sparkie.Core.Ble;
using Sparkie.Core.Capture;
using Sparkie.Core.Color;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Layout;
using Sparkie.Core.Protocol;
using Sparkie.Core.Tests.Fakes;
using Xunit;

namespace Sparkie.App.Tests;

public sealed class UiTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    [AvaloniaFact]
    public async Task Every_page_renders_without_binding_errors()
    {
        await using var ui = UiHarness.Create(DemoConfig());
        foreach (var page in Enum.GetValues<AppPage>())
        {
            ui.ShowPage(page);
            ui.Screenshot($"idle-{page.ToString().ToLowerInvariant()}");
        }

        ui.ShowPage(AppPage.Lights);
        var texts = ui.VisibleTexts().ToList();
        Assert.Contains("Flow Plus bars", texts);
        Assert.Contains("Connection", texts);

        ui.ShowPage(AppPage.Layout);
        Assert.Contains("All 12 segments are placed.", ui.VisibleTexts());
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Sync_streams_edge_colours_to_a_wifi_light_and_shows_a_live_preview()
    {
        var config = DemoConfig();
        var bars = config.Devices[0];
        bars.SegmentCount = 4;
        bars.RazerStartDelayMs = 0;
        bars.Runs = LayoutBuilder.Perimeter(1, 1, 1, 1, StartCorner.BottomLeft, clockwise: true, depth: 0.1);
        await using var ui = UiHarness.Create(config);

        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        Assert.True(ui.Main.IsSyncing);

        // Left, top, right and bottom of the edge test pattern are red, green, blue and yellow.
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.RazerFrames.Any(f =>
            f.Length == 4 && IsRed(f[0]) && IsGreen(f[1]) && IsBlue(f[2]) && IsYellow(f[3])), Timeout),
            "The light never received the edge colours: " + string.Join(" | ", ui.Light.RazerFrames.TakeLast(3).Select(f => string.Join(",", f))));

        var device = ui.Main.Devices[0];
        Assert.True(await UiHarness.WaitUntilAsync(() => device.State == OutputState.Running && ui.Main.Preview.Frame is not null
            && ui.Main.Devices.Skip(1).All(d => d.State == OutputState.Running), Timeout));
        Assert.Equal(4, device.Colors.Count);
        Assert.True(ui.Bluetooth.Writes > 0, "Bluetooth lights should have been sent colours too.");

        // The light was added by IP address; Sparkie asks it for its device id so it can follow it if the IP changes.
        Assert.True(await UiHarness.WaitUntilAsync(() => device.Model.LanDeviceId == FakeGoveeLanDevice.DefaultDeviceId, Timeout),
            "The Wi-Fi light's device id should have been learned.");

        ui.ShowPage(AppPage.Sync);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.LightsSummary == "3 of 3 lights connected" && ui.Main.CaptureFacts.Count > 0, Timeout),
            $"Status: '{ui.Main.SyncSummary}', capture facts: {string.Join(", ", ui.Main.CaptureFacts)}");
        Assert.Contains("Syncing · 3 of 3 lights connected", ui.VisibleTexts());
        Assert.Contains("Test pattern", ui.VisibleTexts());
        await Task.Delay(300);
        ui.Screenshot("sync-running");
        ui.ScrollToEnd();
        ui.Screenshot("sync-running-lights");

        // Previews are only copied for the pages that show them.
        Assert.True(ui.Host.Engine.PreviewFrames);
        ui.ShowPage(AppPage.Settings);
        Assert.False(ui.Host.Engine.PreviewFrames);

        // A light's card on the Sync page opens it on the Lights page.
        ui.ShowPage(AppPage.Sync);
        ui.Main.OpenLightCommand.Execute(ui.Main.Devices[2]);
        Assert.Equal(AppPage.Lights, ui.Main.CurrentPage);
        Assert.Same(ui.Main.Devices[2], ui.Main.LightsPage.SelectedDevice);

        ui.Main.LayoutPage.SelectedDevice = ui.Main.Devices[1];
        ui.ShowPage(AppPage.Layout);
        Assert.True(ui.Host.Engine.PreviewFrames);
        ui.Screenshot("layout-running");

        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        Assert.False(ui.Main.IsSyncing);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.RazerDisables > 0, Timeout), "Razer mode should be turned off when sync stops.");
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Find_lights_lists_wifi_and_govee_bluetooth_lights_and_adds_one()
    {
        var config = new AppConfig { ExtraLanAddresses = ["127.0.0.1"] };
        await using var ui = UiHarness.Create(config);
        ui.Bluetooth.Advertisements.Add(new BleAdvertisement("A4:C1:38:00:11:22", "ihoment_H6199_1A2B", -58, "H6199", true));
        ui.Bluetooth.Advertisements.Add(new BleAdvertisement("11:22:33:44:55:66", "JBL Flip 5", -70, null, false));
        var page = ui.Main.LightsPage;
        Assert.Equal(AppPage.Lights, ui.Main.CurrentPage);

        var search = page.FindLightsCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => page.Discovered.Count == 2, Timeout),
            "Expected the Wi-Fi light and the Govee Bluetooth light; found: " + string.Join(", ", page.Discovered.Select(d => d.Title)));
        ui.Screenshot("discovery");
        page.StopDiscoveryCommand.Execute(null);
        await search;

        var wifi = Assert.Single(page.Discovered, d => d.Transport == TransportKind.Lan);
        Assert.Equal("H6056", wifi.Sku);
        Assert.Equal("Flow Plus Light Bars", wifi.Title);
        var ble = Assert.Single(page.Discovered, d => d.Transport == TransportKind.Ble);
        Assert.Equal("DreamView T1 TV Backlight", ble.Title);

        page.ShowAllBluetooth = true;
        Assert.Equal(3, page.Discovered.Count);

        page.AddDiscoveredCommand.Execute(wifi);
        var addedWifi = Assert.Single(ui.Main.Devices);
        Assert.Equal("127.0.0.1", addedWifi.Address);
        Assert.Equal(FakeGoveeLanDevice.DefaultDeviceId, addedWifi.Model.LanDeviceId);
        Assert.True(wifi.IsAdded);

        page.AddDiscoveredCommand.Execute(ble);
        var added = ui.Main.Devices[1];
        Assert.Equal(TransportKind.Ble, added.Model.Transport);
        Assert.Equal("A4:C1:38:00:11:22", added.Address);
        Assert.Equal(15, added.Model.SegmentCount);
        Assert.Equal(BleStreamMode.Segments, added.Model.BleMode);
        Assert.True(ble.IsAdded);
        Assert.Same(added, page.SelectedDevice);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Test_buttons_drive_a_light_without_syncing()
    {
        await using var ui = UiHarness.Create(DemoConfig());
        var page = ui.Main.LightsPage;
        page.SelectedDevice = ui.Main.Devices[0];

        await page.TestCommand.ExecuteAsync("Green");
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.RazerFrames.Any(f => f.Length == 12 && f.All(c => c == new Rgb(0, 255, 0))), Timeout));
        Assert.True(await UiHarness.WaitUntilAsync(() => page.SelectedDevice.State == OutputState.Running, Timeout));
        ui.ShowPage(AppPage.Lights);
        ui.Screenshot("lights-testing");

        await page.TestCommand.ExecuteAsync("Off");
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.RazerDisables > 0, Timeout));
        Assert.Null(ui.Main.TestingDevice);
    }

    [AvaloniaFact]
    public async Task Layout_tools_rewrite_the_runs_and_report_gaps()
    {
        await using var ui = UiHarness.Create(DemoConfig());
        var layout = ui.Main.LayoutPage;
        layout.SelectedDevice = ui.Main.Devices[1];
        var device = layout.SelectedDevice!.Model;
        Assert.Equal(15, device.SegmentCount);

        layout.ApplyEdgeCommand.Execute("Left");
        var run = Assert.Single(device.Runs);
        Assert.Equal(EdgePreset.Left, run.Edge);
        Assert.True(run.Reverse, "Vertical edges count from the bottom by default.");
        Assert.Equal("All 15 segments are placed.", layout.MappingSummary);

        layout.PerimeterLeft = 3;
        layout.PerimeterTop = 5;
        layout.PerimeterRight = 3;
        layout.PerimeterBottom = 4;
        Assert.Equal("Uses all 15 segments.", layout.PerimeterTotalText);
        layout.ApplyPerimeterCommand.Execute(null);
        Assert.Equal(4, device.Runs.Count);
        Assert.Equal(4, layout.Runs.Count);
        Assert.False(layout.HasMappingWarning);

        layout.RemoveRunCommand.Execute(layout.Runs[3]);
        Assert.True(layout.HasMappingWarning);
        Assert.Contains("12–15", layout.MappingSummary);

        layout.Runs[0].Count = 5;
        Assert.Equal(5, device.Runs[0].Count);
        Assert.Contains("more than one run", layout.MappingSummary);

        layout.ReverseAllCommand.Execute(null);
        Assert.Equal(0, device.Runs[0].Start);
        Assert.Equal(EdgePreset.Right, device.Runs[0].Edge);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Edits_are_saved_to_the_config_file()
    {
        await using var ui = UiHarness.Create(DemoConfig());
        ui.Main.SettingsPage.Saturation = 1.6;
        ui.Main.SettingsPage.Backend = Choices.Find(Choices.Backends, CaptureBackendKind.Gdi);
        ui.Main.Devices[0].Name = "Desk bars";
        ui.Main.Devices[0].Transport = Choices.Find(Choices.Transports, TransportKind.Ble);
        ui.Main.SettingsPage.ExtraLanAddresses = "192.168.1.50, 192.168.1.51";
        ui.Main.FlushSave();

        var saved = ConfigStore.Load(ui.ConfigPath, out var problem);
        Assert.Null(problem);
        Assert.Equal(1.6, saved.Color.Saturation);
        Assert.Equal(CaptureBackendKind.Gdi, saved.Capture.Backend);
        Assert.Equal("Desk bars", saved.Devices[0].Name);
        Assert.Equal(TransportKind.Ble, saved.Devices[0].Transport);
        Assert.Equal(["192.168.1.50", "192.168.1.51"], saved.ExtraLanAddresses);
    }

    [AvaloniaFact]
    public async Task Wifi_lights_remember_their_id_and_follow_a_new_address()
    {
        await using var ui = UiHarness.Create(DemoConfig());
        var bars = ui.Main.Devices[0];
        Assert.Equal(string.Empty, bars.Model.LanDeviceId);
        const string id = "11:22:33:44:55:66:77:88";

        // A scan reply from the light's address teaches Sparkie its device id...
        ui.Main.OnLanDeviceSeen(new LanDeviceInfo(IPAddress.Loopback, id, "H6056", "", "", "", ""));
        Assert.Equal(id, bars.Model.LanDeviceId);

        // ...so a later reply from another address means the router gave it a new one.
        ui.Main.OnLanDeviceSeen(new LanDeviceInfo(IPAddress.Parse("192.168.1.77"), id, "H6056", "", "", "", ""));
        Assert.Equal("192.168.1.77", bars.Address);

        // Other lights are left alone.
        ui.Main.OnLanDeviceSeen(new LanDeviceInfo(IPAddress.Parse("192.168.1.78"), "99:99:99:99:99:99:99:99", "H6056", "", "", "", ""));
        Assert.Equal("192.168.1.77", bars.Address);

        ui.Main.FlushSave();
        var saved = ConfigStore.Load(ui.ConfigPath, out var problem);
        Assert.Null(problem);
        Assert.Equal("192.168.1.77", saved.Devices[0].Address);
        Assert.Equal(id, saved.Devices[0].LanDeviceId);
        AssertNoBindingErrors(ui);
    }

    internal static AppConfig DemoConfig()
    {
        var bars = new DeviceConfig
        {
            Name = "Flow Plus bars",
            Sku = "H6056",
            Transport = TransportKind.Lan,
            Address = "LAN",
            SegmentCount = 12,
            Runs =
            [
                new SegmentRun { Start = 0, Count = 6, Edge = EdgePreset.Left, Reverse = true, Depth = 0.18 },
                new SegmentRun { Start = 6, Count = 6, Edge = EdgePreset.Right, Reverse = true, Depth = 0.18 },
            ],
        };
        var tv = new DeviceConfig
        {
            Name = "TV backlight",
            Sku = "H6199",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:12:34:56",
            SegmentCount = 15,
            Runs = LayoutBuilder.Perimeter(3, 5, 3, 4, StartCorner.BottomLeft, clockwise: true, depth: 0.12),
        };
        var lamp = new DeviceConfig
        {
            Name = "Desk lamp",
            Sku = "H6127",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:AB:CD:EF",
            SegmentCount = 1,
            BleMode = BleStreamMode.SingleColor,
            Runs = [LayoutBuilder.EdgeRun(EdgePreset.Center, 1)],
        };
        return new AppConfig
        {
            Capture = { Backend = CaptureBackendKind.TestEdges },
            Devices = [bars, tv, lamp],
        };
    }

    private static void AssertNoBindingErrors(UiHarness ui) =>
        Assert.True(ui.BindingErrors.Count == 0, "Binding errors:\n" + string.Join("\n", ui.BindingErrors.Distinct()));

    private static bool IsRed(Rgb c) => c.R > 150 && c.G < 110 && c.B < 110;

    private static bool IsGreen(Rgb c) => c.G > 150 && c.R < 110 && c.B < 110;

    private static bool IsBlue(Rgb c) => c.B > 150 && c.R < 110 && c.G < 110;

    private static bool IsYellow(Rgb c) => c.R > 150 && c.G > 110 && c.B < 110;
}
