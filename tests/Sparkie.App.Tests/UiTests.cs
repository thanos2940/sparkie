using System.Net;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Sparkie.App.ViewModels;
using Sparkie.Core.Ble;
using Sparkie.Core.Capture;
using Sparkie.Core.Cloud;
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
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.SyncHeadline == "3 lights following your screen" && ui.Main.DetailFacts.Count > 0, Timeout),
            $"Headline: '{ui.Main.SyncHeadline}', detail facts: {string.Join(", ", ui.Main.DetailFacts)}");
        Assert.Contains("3 lights following your screen", ui.VisibleTexts());
        Assert.Contains("Sync on", ui.VisibleTexts());

        // Technical facts such as the capture method stay behind the Details toggle.
        Assert.DoesNotContain("Test pattern", ui.VisibleTexts());
        ui.Main.SyncPage.ShowDetails = true;
        UiHarness.Pump();
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.VisibleTexts().Contains("Test pattern"), Timeout),
            "Details should show the capture facts: " + string.Join(", ", ui.Main.DetailFacts));
        Assert.Contains("Test pattern", ui.VisibleTexts());
        ui.Main.SyncPage.ShowDetails = false;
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
    public async Task Names_from_the_govee_home_app_replace_bluetooth_names()
    {
        var config = new AppConfig
        {
            Devices =
            [
                new DeviceConfig { Name = "ihoment_H6008_E14F", Sku = "H6008", Transport = TransportKind.Ble, Address = "A4:C1:38:12:E1:4F" },
                new DeviceConfig { Name = "Desk bulb", Sku = "H6008", Transport = TransportKind.Ble, Address = "A4:C1:38:12:47:85" },
            ],
        };
        await using var ui = UiHarness.Create(config);
        ui.Bluetooth.Advertisements.Add(new BleAdvertisement("D0:C9:07:00:46:13", "ihoment_H6008_4613", -60, "H6008", true));
        ui.Bluetooth.Advertisements.Add(new BleAdvertisement("D0:C9:07:00:9C:21", "ihoment_H6008_9C21", -64, "H6008", true));
        ui.Bluetooth.Advertisements.Add(new BleAdvertisement("A4:C1:38:00:6B:18", "Govee_H617C_6B18", -70, "H617C", true));
        var page = ui.Main.LightsPage;

        var search = page.FindLightsCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => page.Discovered.Count == 3, Timeout));
        page.StopDiscoveryCommand.Execute(null);
        await search;

        // Without names, lights of one model are told apart by the end of their address, as in their Bluetooth names.
        Assert.Equal(["RGBIC LED Strip (10m)", "Smart LED Bulb (4613)", "Smart LED Bulb (9C21)"], page.Discovered.Select(d => d.Title).Order());

        // A wrong key is explained, and the key stays in the open flyout so the user can edit and retry.
        ui.Cloud.Respond = _ => (HttpStatusCode.Unauthorized, "");
        Assert.False(page.ShowNameImport);
        page.ShowNameImport = true;
        Assert.True(page.ShowNameImport);
        page.ApiKey = "wrong-key";
        await page.GetNamesCommand.ExecuteAsync(null);
        Assert.Contains("didn't accept that API key", page.NamesStatus);
        Assert.Equal("wrong-key", page.ApiKey);
        Assert.True(page.ShowNameImport);
        ui.ShowPage(AppPage.Lights);
        ui.Screenshot("discovery-key");

        ui.Cloud.Requests.Clear();
        ui.Cloud.Respond = _ => (HttpStatusCode.OK, FakeGoveeCloud.DevicesJson(
            ("11:22:A4:C1:38:12:E1:4F", "H6008", "Kitchen"),
            ("33:44:A4:C1:38:12:47:85", "H6008", "Hallway"),
            ("55:66:D0:C9:07:00:46:13", "H6008", "Bedroom")));
        page.ApiKey = "secret-test-key";
        await page.GetNamesCommand.ExecuteAsync(null);
        Assert.Equal((GoveeCloudClient.DevicesUri, "secret-test-key"), Assert.Single(ui.Cloud.Requests));
        Assert.Equal(string.Empty, page.ApiKey);
        Assert.False(page.ShowNameImport);

        // The light still called by its Bluetooth name gets its Govee Home name; one named here keeps its name.
        Assert.Equal("Kitchen", ui.Main.Devices[0].Name);
        Assert.Equal("Desk bulb", ui.Main.Devices[1].Name);
        Assert.Equal(["Bedroom", "RGBIC LED Strip (10m)", "Smart LED Bulb"], page.Discovered.Select(d => d.Title).Order());
        Assert.Equal(
            "Read 3 names from the Govee Home app. Renamed 1 light. 1 light you named here kept its name. 2 lights aren't in " +
            "Govee's list (often lights that only have Bluetooth): type their names under Name.",
            page.NamesStatus);
        Assert.Equal("Using 3 names from the Govee Home app.", page.NamesSummary);
        ui.ShowPage(AppPage.Lights);
        ui.Screenshot("discovery-names");

        // Lights found later are added under their Govee Home names.
        page.AddDiscoveredCommand.Execute(page.Discovered.Single(d => d.Title == "Bedroom"));
        Assert.Equal("Bedroom", ui.Main.Devices[2].Name);

        // The names are saved; the key never is.
        ui.Main.FlushSave();
        var saved = ConfigStore.Load(ui.ConfigPath, out var problem);
        Assert.Null(problem);
        Assert.Equal(["Kitchen", "Hallway", "Bedroom"], saved.GoveeNames.Select(n => n.Name));
        var file = File.ReadAllText(ui.ConfigPath);
        Assert.DoesNotContain("secret-test-key", file);
        Assert.DoesNotContain("wrong-key", file);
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
    public async Task Segments_can_be_combined_to_act_as_one()
    {
        await using var ui = UiHarness.Create(DemoConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        layout.SelectedDevice = ui.Main.Devices[1];
        var tv = layout.SelectedDevice!;
        var device = tv.Model;

        // Three segments in the middle of the top edge (segments 4–8) become one area...
        layout.SelectedSegments = [4, 5, 6];
        layout.MergeSelectionCommand.Execute(null);
        var group = Assert.Single(device.Groups);
        Assert.Equal((4, 3), (group.Start, group.Count));
        Assert.Equal("Segments 5–7 now act as one.", layout.GroupStatus);
        Assert.Equal("Segments 5–7", Assert.Single(layout.Groups).Description);

        // Advanced keeps only unique power-user tools: Orientation, Clear custom regions, and Runs (no duplicate
        // coordinate sliders, spread mode buttons, or Combined segments form).
        string[] advancedTexts =
        [
            "Orientation", "Reset calibration", "Clear custom regions", "Runs", "Flip all", "Add run", "First segment",
        ];
        string[] removedDuplicateTexts =
        [
            "When multiple segments are selected", "Auto spread", "Custom area for the selection",
            "Combined segments", "From segment", "To segment", "Combine",
        ];
        var advanced = ui.Window.GetVisualDescendants().OfType<Expander>().Single(e => Equals(e.Header, "Advanced"));
        layout.ShowAdvanced = false;
        UiHarness.Pump();
        Assert.False(advanced.IsExpanded);
        var collapsedTexts = UiHarness.VisibleTexts(advanced).ToList();
        Assert.Contains("Advanced", collapsedTexts);
        foreach (var hidden in advancedTexts)
        {
            Assert.DoesNotContain(hidden, collapsedTexts);
        }

        layout.ShowAdvanced = true;
        UiHarness.Pump();
        Assert.True(advanced.IsExpanded);
        var expandedTexts = UiHarness.VisibleTexts(advanced).ToList();
        foreach (var expected in advancedTexts)
        {
            Assert.Contains(expected, expandedTexts);
        }

        foreach (var duplicate in removedDuplicateTexts)
        {
            Assert.DoesNotContain(duplicate, expandedTexts);
        }

        var advancedButtons = advanced.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToList();
        foreach (var command in new System.Windows.Input.ICommand[]
                 {
                     layout.ResetCalibrationCommand, layout.ClearCustomRegionsCommand,
                     layout.ReverseAllCommand, layout.AddRunCommand,
                 })
        {
            Assert.Contains(advancedButtons, b => ReferenceEquals(b.Command, command));
        }

        Assert.DoesNotContain(advancedButtons, b => ReferenceEquals(b.Command, layout.SetSpreadModeCommand));
        Assert.DoesNotContain(advancedButtons, b => ReferenceEquals(b.Command, layout.MergeSelectionCommand));
        Assert.Equal(layout.Runs.Count, advancedButtons.Count(b => Equals(b.Content, "Remove")));
        Assert.Equal(layout.SupportsOrientationToggle, advancedButtons.Any(b => ReferenceEquals(b.Command, layout.SetVerticalCommand)));
        Assert.Equal(layout.SupportsOrientationToggle, advancedButtons.Any(b => ReferenceEquals(b.Command, layout.SetHorizontalCommand)));
        ui.Screenshot("layout-combined");
        ui.ScrollToEnd();
        ui.Screenshot("layout-combined-list");

        // ...that the preview draws as one box.
        var layer = Assert.Single(ui.Main.Preview.Layers!, l => l.Id == tv.Id);
        Assert.Equal([0, 1, 2, 3, 4, 4, 4, 7, 8, 9, 10, 11, 12, 13, 14], layer.Leaders);

        // A whole run can act as one too; it replaces the group it overlaps, and keeps acting as one as it grows.
        var top = layout.Runs[1];
        Assert.Equal("Segments 4–8", top.Summary);
        Assert.True(top.CanActAsOne);
        Assert.False(top.ActsAsOne);
        top.ActsAsOne = true;
        group = Assert.Single(device.Groups);
        Assert.Equal((3, 5), (group.Start, group.Count));
        top.Count = 6;
        group = Assert.Single(device.Groups);
        Assert.Equal((3, 6), (group.Start, group.Count));
        Assert.True(top.ActsAsOne);

        // Combining across it replaces it, and says so.
        layout.SelectedSegments = [7, 8, 9];
        layout.MergeSelectionCommand.Execute(null);
        group = Assert.Single(device.Groups);
        Assert.Equal((7, 3), (group.Start, group.Count));
        Assert.Equal("Segments 8–10 now act as one (replacing 4–9).", layout.GroupStatus);
        Assert.False(top.ActsAsOne);

        // Separate gives every segment its own colour again.
        layout.Groups[0].SeparateCommand.Execute(null);
        Assert.Empty(device.Groups);
        Assert.False(layout.HasGroups);
        Assert.Equal("Segments 8–10 show their own colours again.", layout.GroupStatus);
        Assert.Null(Assert.Single(ui.Main.Preview.Layers!, l => l.Id == tv.Id).Leaders);

        // A one-segment light has nothing to combine.
        layout.SelectedDevice = ui.Main.Devices[2];
        layout.SelectedSegments = [0];
        Assert.False(layout.CanMergeSelection);
        layout.MergeSelectionCommand.Execute(null);
        Assert.Empty(layout.SelectedDevice.Model.Groups);
        Assert.False(layout.Runs[0].CanActAsOne);

        layout.SelectedDevice = tv;
        layout.Runs[0].ActsAsOne = true;
        ui.Main.FlushSave();
        var saved = ConfigStore.Load(ui.ConfigPath, out var problem);
        Assert.Null(problem);
        var savedGroup = Assert.Single(saved.Devices[1].Groups);
        Assert.Equal((0, 3), (savedGroup.Start, savedGroup.Count));

        // The light bars' shape has the vertical/horizontal orientation toggle, and it is under Advanced too.
        layout.SelectedDevice = ui.Main.Devices[0];
        UiHarness.Pump();
        Assert.True(layout.SupportsOrientationToggle);
        var barsButtons = advanced.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToList();
        Assert.Contains(barsButtons, b => ReferenceEquals(b.Command, layout.SetVerticalCommand));
        Assert.Contains(barsButtons, b => ReferenceEquals(b.Command, layout.SetHorizontalCommand));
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
        ui.Main.OnLanDeviceSeen(new LanDeviceInfo(IPAddress.Loopback, id, "H6056"));
        Assert.Equal(id, bars.Model.LanDeviceId);

        // ...so a later reply from another address means the router gave it a new one.
        ui.Main.OnLanDeviceSeen(new LanDeviceInfo(IPAddress.Parse("192.168.1.77"), id, "H6056"));
        Assert.Equal("192.168.1.77", bars.Address);

        // Other lights are left alone.
        ui.Main.OnLanDeviceSeen(new LanDeviceInfo(IPAddress.Parse("192.168.1.78"), "99:99:99:99:99:99:99:99", "H6056"));
        Assert.Equal("192.168.1.77", bars.Address);

        ui.Main.FlushSave();
        var saved = ConfigStore.Load(ui.ConfigPath, out var problem);
        Assert.Null(problem);
        Assert.Equal("192.168.1.77", saved.Devices[0].Address);
        Assert.Equal(id, saved.Devices[0].LanDeviceId);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Guided_calibration_steps_through_presets_and_drives_light_live()
    {
        var config = DemoConfig();
        config.Devices[0].RazerStartDelayMs = 0;
        await using var ui = UiHarness.Create(config);
        ui.ShowPage(AppPage.Lights);
        var page = ui.Main.LightsPage;
        var device = ui.Main.Devices[0];
        page.SelectedDevice = device;
        UiHarness.Pump();

        Assert.Equal(6500, device.ColorTemperatureK);
        Assert.Equal("6500 K (Neutral)", device.ColorTemperatureText);
        Assert.Equal(1.0, device.Gamma);

        await page.StartCalibrationCommand.ExecuteAsync(null);
        Assert.True(page.IsCalibrating);
        Assert.Equal(DevicesPageViewModel.ColourTab, page.SelectedDetailTab);
        var cal = Assert.IsType<GuidedCalibrationViewModel>(page.Calibration);
        Assert.Equal("Step 1 of 5: White Balance", cal.StepHeader);
        Assert.False(cal.CanGoPrevious);
        Assert.True(cal.CanGoNext);
        Assert.True(await UiHarness.WaitUntilAsync(() =>
            ui.Light.RazerFrames.Any(f => f.Length == 12 && f.All(c => c == Rgb.White)), Timeout));

        // Warming colour temperature shifts the live white output warmer (red > blue).
        device.ColorTemperatureK = 4000;
        Assert.Equal("4000 K (Warm)", device.ColorTemperatureText);
        Assert.True(await UiHarness.WaitUntilAsync(() =>
            ui.Light.RazerFrames.Any(f => f.Length == 12 && f[0].R > f[0].B + 20), Timeout));

        // Step 2: Mid-Grey & Gamma
        await cal.NextStepCommand.ExecuteAsync(null);
        Assert.Equal("Step 2 of 5: Mid-Grey & Gamma", cal.StepHeader);
        Assert.True(cal.CanGoPrevious);
        Assert.True(cal.HasMultipleSwatches);
        device.Gamma = 1.6;
        Assert.Equal(1.6f, device.Model.Gamma);

        // Step 4: Primaries & Saturation (multi-swatch pills) — capture calibration screenshot here.
        await cal.GoToStepAsync(3);
        Assert.Equal("Step 4 of 5: Primaries & Saturation", cal.StepHeader);
        Assert.Equal(4, cal.Swatches.Count);
        cal.Swatches[3].SelectCommand.Execute(null); // Pure Yellow
        Assert.Equal("Pure Yellow", cal.ReferenceSwatchLabel);
        UiHarness.Pump();
        ui.Screenshot("calibration");

        // Stepping back to Step 3 resets global black level while preserving per-light edits; Step 4 resets per-light values.
        ui.Main.SettingsPage.BlackThreshold = 25;
        ui.Main.SettingsPage.MinBrightnessPercent = 12;
        await cal.PreviousStepCommand.ExecuteAsync(null);
        Assert.Equal("Step 3 of 5: Dark Scene & Black Level", cal.StepHeader);
        Assert.Equal("Reset black level", cal.ResetStepLabel);
        cal.ResetStepCommand.Execute(null);
        Assert.Equal(10, ui.Main.SettingsPage.BlackThreshold);
        Assert.Equal(0, ui.Main.SettingsPage.MinBrightnessPercent);
        Assert.Equal(4000, device.ColorTemperatureK);
        Assert.Equal(1.6, device.Gamma);

        await cal.NextStepCommand.ExecuteAsync(null);
        Assert.Equal("Reset light", cal.ResetStepLabel);
        cal.ResetStepCommand.Execute(null);
        Assert.Equal(6500, device.ColorTemperatureK);
        Assert.Equal(1.0, device.Gamma);

        // New global settings also round-trip cleanly.
        ui.Main.SettingsPage.AdaptiveSmoothing = false;
        ui.Main.SettingsPage.MinBrightnessPercent = 12;
        device.ColorTemperatureK = 5200;
        device.Gamma = 1.25;
        ui.Main.FlushSave();
        var saved = ConfigStore.Load(ui.ConfigPath, out var problem);
        Assert.Null(problem);
        Assert.False(saved.Color.AdaptiveSmoothing);
        Assert.Equal(0.12f, saved.Color.MinBrightness, 3);
        Assert.Equal(5200, saved.Devices[0].ColorTemperatureK);
        Assert.Equal(1.25f, saved.Devices[0].Gamma, 3);

        // Exiting calibration stops the live output cleanly.
        await cal.DoneCommand.ExecuteAsync(null);
        Assert.False(page.IsCalibrating);
        Assert.Null(page.Calibration);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.RazerDisables > 0, Timeout));
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Relative_brightness_persists_clamps_resets_and_discovery_prioritizes_wifi()
    {
        await using var ui = UiHarness.Create(DemoConfig());
        var settings = ui.Main.SettingsPage;
        var device = ui.Main.Devices[0];

        Assert.Equal(0, settings.RelativeBrightnessPercent);
        Assert.Equal(0, device.RelativeBrightnessPercent);

        // Global and per-light sliders update config, clamp bounds, and reset cleanly.
        settings.RelativeBrightnessPercent = 45;
        Assert.Equal(0.45f, ui.Host.Config.Color.RelativeBrightness, 3);
        settings.RelativeBrightnessPercent = 180;
        Assert.Equal(1.0f, ui.Host.Config.Color.RelativeBrightness, 3);
        settings.RelativeBrightnessPercent = -20;
        Assert.Equal(0.0f, ui.Host.Config.Color.RelativeBrightness, 3);
        settings.RelativeBrightnessPercent = 40;

        device.RelativeBrightnessPercent = 35;
        Assert.Equal(0.35f, device.Model.RelativeBrightness, 3);
        device.RelativeBrightnessPercent = 150;
        Assert.Equal(1.0f, device.Model.RelativeBrightness, 3);
        device.RelativeBrightnessPercent = -10;
        Assert.Equal(0.0f, device.Model.RelativeBrightness, 3);
        device.RelativeBrightnessPercent = 25;

        // Round-trip through disk persistence.
        ui.Main.FlushSave();
        var saved = ConfigStore.Load(ui.ConfigPath, out var problem);
        Assert.Null(problem);
        Assert.Equal(0.40f, saved.Color.RelativeBrightness, 3);
        Assert.Equal(0.25f, saved.Devices[0].RelativeBrightness, 3);

        // ConfigStore.Load clamps out-of-range persisted values to 0..1.
        saved.Color.RelativeBrightness = 2.5f;
        saved.Devices[0].RelativeBrightness = -0.5f;
        ConfigStore.Save(saved, ui.ConfigPath);
        var normalized = ConfigStore.Load(ui.ConfigPath, out var normProblem);
        Assert.Null(normProblem);
        Assert.Equal(1.0f, normalized.Color.RelativeBrightness, 3);
        Assert.Equal(0.0f, normalized.Devices[0].RelativeBrightness, 3);

        // Global colour reset is scoped to advanced tuning and leaves Live sync Relative brightness intact;
        // per-light calibration reset still restores the device's Relative brightness to 0.
        settings.ResetColorCommand.Execute(null);
        Assert.Equal(40, settings.RelativeBrightnessPercent);
        Assert.Equal(0.40f, ui.Host.Config.Color.RelativeBrightness, 3);

        device.ResetColorCalibration();
        Assert.Equal(0, device.RelativeBrightnessPercent);
        Assert.Equal(0.0f, device.Model.RelativeBrightness, 3);

        // Live sync and Lights (per-light Colour tab) expose Relative brightness without binding errors;
        // Settings links to Live sync instead of duplicating the slider.
        ui.ShowPage(AppPage.Sync);
        Assert.Contains("Relative brightness", ui.VisibleTexts());
        ui.ShowPage(AppPage.Settings);
        Assert.Contains("Open Live sync controls", ui.VisibleTexts());
        // On the Lights page the per-light colour sliders live on the Colour tab.
        ui.Main.LightsPage.SelectedDetailTab = DevicesPageViewModel.ColourTab;
        ui.ShowPage(AppPage.Lights);
        Assert.Contains("Relative brightness", ui.VisibleTexts());

        // Discovery sorts Wi-Fi (LAN) lights ahead of Bluetooth even when BLE is seen first.
        var lightsPage = ui.Main.LightsPage;
        lightsPage.ShowDiscovery = true;
        lightsPage.OnBleFound(new BleAdvertisement("A4:C1:38:00:11:22", "ihoment_H6199_1A2B", -42, "H6199", true));
        lightsPage.OnLanDevice(new LanDeviceInfo(IPAddress.Parse("192.168.1.99"), "AA:BB:CC:DD:EE:FF:00:11", "H6056"));
        UiHarness.Pump();

        Assert.Equal(2, lightsPage.Discovered.Count);
        Assert.Equal(TransportKind.Lan, lightsPage.Discovered[0].Transport);
        Assert.True(lightsPage.Discovered[0].IsLan);
        Assert.Equal(TransportKind.Ble, lightsPage.Discovered[1].Transport);
        Assert.False(lightsPage.Discovered[1].IsLan);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Settings_collapses_advanced_controls_and_fits_primary_cards_above_the_fold()
    {
        var config = DemoConfig();
        config.Capture.Backend = CaptureBackendKind.Auto;
        await using var ui = UiHarness.Create(config, captureProvider: new LiveCaptureTestProvider());
        var settings = ui.Main.SettingsPage;
        ui.ShowPage(AppPage.Settings);

        Assert.False(settings.ShowAdvancedCapture);
        Assert.False(settings.ShowAdvancedColour);

        // At 1280x840 with both expanders collapsed, Screen capture, Colour, Startup, and Network fit above the fold.
        var cards = ui.Window.GetVisualDescendants()
            .OfType<Border>()
            .Where(b => b.Classes.Contains("card") && b.IsVisible)
            .ToList();
        Assert.True(cards.Count >= 4, $"Expected at least 4 cards, found {cards.Count}.");

        foreach (var heading in new[] { "Screen capture", "Colour", "Startup", "Network" })
        {
            var card = cards.FirstOrDefault(c => c.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == heading));
            Assert.NotNull(card);
            var topLeft = card.TranslatePoint(new Avalonia.Point(0, 0), ui.Window);
            Assert.NotNull(topLeft);
            var bottom = topLeft.Value.Y + card.Bounds.Height;
            Assert.True(bottom <= ui.Window.Height, $"Card '{heading}' bottom ({bottom:0.#}) exceeds viewport height ({ui.Window.Height}).");
        }

        // Clicking "Open Live sync controls" navigates to Live sync, and Reset restores defaults.
        var linkButton = ui.Window.GetVisualDescendants()
            .OfType<Button>()
            .First(b => b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Open Live sync controls"));
        linkButton.Command!.Execute(linkButton.CommandParameter);
        UiHarness.Pump();
        Assert.Equal(AppPage.Sync, ui.Main.CurrentPage);

        ui.ShowPage(AppPage.Settings);
        settings.Gamma = 1.9;
        settings.BlackThreshold = 40;
        settings.Saturation = 1.8;
        settings.ResetColorCommand.Execute(null);
        Assert.Equal(new ColorSettings().Gamma, settings.Gamma);
        Assert.Equal(new ColorSettings().BlackThreshold, settings.BlackThreshold);
        Assert.Equal(1.8, settings.Saturation);

        // Expanding Advanced colour tuning shows all 9 non-duplicated controls in plain language without DSP jargon.
        settings.ShowAdvancedColour = true;
        UiHarness.Pump();
        var expandedColourTexts = ui.VisibleTexts();
        foreach (var label in new[]
        {
            "Gamma",
            "Black level",
            "Minimum brightness",
            "Snap on scene change",
            "Chroma-weighted sampling",
            "Spatial segment blend",
            "Screen edge inset",
            "Adaptive smoothing",
            "Eye-comfort flash damping",
        })
        {
            Assert.Contains(expandedColourTexts, t => t.Contains(label, StringComparison.Ordinal));
        }

        Assert.DoesNotContain(expandedColourTexts, t => t.Contains("One-Euro", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(expandedColourTexts, t => t.Contains("fixed exponential smoothing", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(expandedColourTexts, t => t == "Saturation");
        Assert.DoesNotContain(expandedColourTexts, t => t == "Brightness");
        Assert.DoesNotContain(expandedColourTexts, t => t == "Relative brightness");
        Assert.DoesNotContain(expandedColourTexts, t => t == "Smoothing");

        // Expanding Advanced capture and test patterns exposes Capture method and Sampling resolution.
        settings.ShowAdvancedCapture = true;
        UiHarness.Pump();
        var expandedCaptureTexts = ui.VisibleTexts();
        Assert.Contains("Capture method", expandedCaptureTexts);
        Assert.Contains("Sampling resolution", expandedCaptureTexts);

        ui.Screenshot("settings-expanded");

        // Selecting a test pattern shows the warning banner even after collapsing the expander.
        settings.Backend = Choices.Find(settings.Backends, CaptureBackendKind.TestEdges);
        settings.ShowAdvancedCapture = false;
        settings.ShowAdvancedColour = false;
        UiHarness.Pump();
        Assert.True(settings.IsTestPattern);
        Assert.Contains(ui.VisibleTexts(), t => t.Contains("test pattern", StringComparison.OrdinalIgnoreCase));

        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Extra_lan_addresses_validates_ipv4_and_ipv6_inline_and_applies_valid_targets()
    {
        var config = DemoConfig();
        config.Capture.Backend = CaptureBackendKind.Auto;
        await using var ui = UiHarness.Create(config, captureProvider: new LiveCaptureTestProvider());
        var settings = ui.Main.SettingsPage;
        ui.ShowPage(AppPage.Settings);

        Assert.False(settings.HasInvalidLanAddresses);
        Assert.Empty(settings.InvalidLanAddresses);
        Assert.Null(settings.ExtraLanAddressesWarning);

        // Mix valid IPv4, valid IPv6, and an invalid host token.
        settings.ExtraLanAddresses = "192.168.1.42\nfe80::1\nbad-host";
        UiHarness.Pump();

        Assert.True(settings.HasInvalidLanAddresses);
        Assert.Equal(["bad-host"], settings.InvalidLanAddresses);
        Assert.NotNull(settings.ExtraLanAddressesWarning);
        Assert.Contains("bad-host", settings.ExtraLanAddressesWarning, StringComparison.Ordinal);
        Assert.Contains(settings.ExtraLanAddressesWarning, ui.VisibleTexts());

        // Valid IPv4 and IPv6 addresses are still applied to LAN scan targets.
        Assert.Equal(2, ui.Host.Lan.ExtraScanTargets.Count);
        Assert.Contains(IPAddress.Parse("192.168.1.42"), ui.Host.Lan.ExtraScanTargets);
        Assert.Contains(IPAddress.Parse("fe80::1"), ui.Host.Lan.ExtraScanTargets);

        // Capture screenshot of compact Settings page with inline LAN warning visible.
        settings.ExtraLanAddresses = "192.168.1.42\n192.168.1.999";
        UiHarness.Pump();
        Assert.Contains("192.168.1.999", settings.ExtraLanAddressesWarning!, StringComparison.Ordinal);
        ui.Screenshot("settings-compact");

        // Fixing the entry clears the warning.
        settings.ExtraLanAddresses = "192.168.1.42\n2001:db8::1";
        UiHarness.Pump();
        Assert.False(settings.HasInvalidLanAddresses);
        Assert.Null(settings.ExtraLanAddressesWarning);
        Assert.Equal(2, ui.Host.Lan.ExtraScanTargets.Count);

        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task More_colour_settings_expands_advanced_colour_and_gates_flash_damping()
    {
        var config = DemoConfig();
        config.Capture.Backend = CaptureBackendKind.Auto;
        await using var ui = UiHarness.Create(config, captureProvider: new LiveCaptureTestProvider());
        var settings = ui.Main.SettingsPage;

        // Direct navigation to Settings keeps both expanders collapsed.
        ui.Main.NavigateCommand.Execute(AppPage.Settings);
        UiHarness.Pump();
        Assert.Equal(AppPage.Settings, ui.Main.CurrentPage);
        Assert.False(settings.ShowAdvancedCapture);
        Assert.False(settings.ShowAdvancedColour);

        // Return to Live sync and inspect "More colour settings" tooltip and navigation behavior.
        ui.ShowPage(AppPage.Sync);
        var moreColourButton = ui.Window.GetVisualDescendants()
            .OfType<Button>()
            .Single(b => b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "More colour settings"));

        var tooltip = ToolTip.GetTip(moreColourButton)?.ToString() ?? string.Empty;
        Assert.DoesNotContain("warmth", tooltip, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("scenes", tooltip, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("gamma", tooltip, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("black level", tooltip, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("smoothing", tooltip, StringComparison.OrdinalIgnoreCase);

        moreColourButton.Command!.Execute(moreColourButton.CommandParameter);
        UiHarness.Pump();

        Assert.Equal(AppPage.Settings, ui.Main.CurrentPage);
        Assert.True(settings.ShowAdvancedColour);
        Assert.False(settings.ShowAdvancedCapture);

        // In default Responsive mode, Eye-comfort flash damping is disabled and its caption notes Smooth blend.
        var flashDampingToggle = ui.Window.GetVisualDescendants()
            .OfType<ToggleSwitch>()
            .Single(t => string.Equals(t.OnContent?.ToString(), "Eye-comfort flash damping", StringComparison.Ordinal));
        Assert.False(settings.IsBlendTransition);
        Assert.False(flashDampingToggle.IsEnabled);
        Assert.Contains(
            ui.VisibleTexts(),
            t => t.Contains("Applies when Smooth blend is on", StringComparison.Ordinal));

        ui.ScrollToEnd();
        ui.Screenshot("settings-from-live-sync-responsive");

        // Enabling Smooth blend immediately enables Eye-comfort flash damping.
        settings.IsBlendTransition = true;
        UiHarness.Pump();
        Assert.True(flashDampingToggle.IsEnabled);

        ui.Screenshot("settings-smooth-blend-enabled");

        // Switching back to Responsive mode disables it again.
        settings.IsBlendTransition = false;
        UiHarness.Pump();
        Assert.False(flashDampingToggle.IsEnabled);

        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Scoped_colour_reset_undo_deep_link_blend_gating_and_live_screen_recovery_work_end_to_end()
    {
        var config = DemoConfig();
        config.Capture.Backend = CaptureBackendKind.Auto;
        await using var ui = UiHarness.Create(config, captureProvider: new LiveCaptureTestProvider());
        var settings = ui.Main.SettingsPage;

        // 1. Live sync "More colour settings" tooltip omits warmth/scenes and deep-links with Advanced colour tuning expanded.
        ui.ShowPage(AppPage.Sync);
        Assert.False(settings.ShowAdvancedColour);

        var moreColourButton = ui.Window.GetVisualDescendants()
            .OfType<Button>()
            .Single(b => b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "More colour settings"));
        var moreColourTip = ToolTip.GetTip(moreColourButton)?.ToString() ?? string.Empty;
        Assert.DoesNotContain("warmth", moreColourTip, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("scenes", moreColourTip, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("gamma", moreColourTip, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("black level", moreColourTip, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("smoothing", moreColourTip, StringComparison.OrdinalIgnoreCase);

        moreColourButton.Command!.Execute(moreColourButton.CommandParameter);
        UiHarness.Pump();
        Assert.Equal(AppPage.Settings, ui.Main.CurrentPage);
        Assert.True(settings.ShowAdvancedColour);

        // 2. Scoped reset button sits inside Advanced colour tuning with clear tooltip, resets only the 9 advanced fields, and supports Undo.
        var resetButton = ui.Window.GetVisualDescendants()
            .OfType<Button>()
            .Single(b => Equals(b.Content, "Reset advanced defaults"));
        var resetTip = ToolTip.GetTip(resetButton)?.ToString() ?? string.Empty;
        Assert.Contains("Live sync", resetTip, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(ui.Window.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "Reset"));

        // Set non-default Live sync fields.
        settings.BrightnessPercent = 70;
        settings.Saturation = 1.65;
        settings.RelativeBrightnessPercent = 45;
        settings.ReactionSpeed = 25;
        settings.SyncMode = SyncMode.All;
        settings.IsBlendTransition = true;
        settings.IgnoreSmallChanges = 60;
        var expectedReactionSpeed = settings.ReactionSpeed;
        var expectedSmoothingMs = ui.Host.Config.Color.SmoothingMs;
        var expectedDeadband = ui.Host.Config.Color.BlendDeadband;

        // Set non-default advanced tuning fields.
        settings.Gamma = 2.0;
        settings.BlackThreshold = 38;
        settings.MinBrightnessPercent = 15;
        settings.FastChangeThreshold = 60;
        settings.ChromaWeightPercent = 80;
        settings.SpatialBlendPercent = 65;
        settings.EdgeInsetPercent = 7;
        settings.AdaptiveSmoothing = false;
        settings.EyeComfortDamping = false;
        UiHarness.Pump();

        Assert.False(settings.CanUndoColorReset);

        resetButton.Command!.Execute(null);
        UiHarness.Pump();

        var defaults = new ColorSettings();
        Assert.Equal(defaults.Gamma, settings.Gamma);
        Assert.Equal(defaults.BlackThreshold, settings.BlackThreshold);
        Assert.Equal(Math.Round(defaults.MinBrightness * 100), settings.MinBrightnessPercent);
        Assert.Equal(defaults.FastChangeThreshold, settings.FastChangeThreshold);
        Assert.Equal(Math.Round(defaults.ChromaWeight * 100), settings.ChromaWeightPercent);
        Assert.Equal(Math.Round(defaults.SpatialBlend * 100), settings.SpatialBlendPercent);
        Assert.Equal(Math.Round(defaults.EdgeInset * 100), settings.EdgeInsetPercent);
        Assert.Equal(defaults.AdaptiveSmoothing, settings.AdaptiveSmoothing);
        Assert.Equal(defaults.EyeComfortDamping, settings.EyeComfortDamping);

        // Live sync fields remain intact.
        Assert.Equal(70, settings.BrightnessPercent);
        Assert.Equal(1.65, settings.Saturation);
        Assert.Equal(45, settings.RelativeBrightnessPercent);
        Assert.Equal(expectedReactionSpeed, settings.ReactionSpeed);
        Assert.Equal(expectedSmoothingMs, ui.Host.Config.Color.SmoothingMs);
        Assert.Equal(SyncMode.All, settings.SyncMode);
        Assert.True(settings.IsBlendTransition);
        Assert.Equal(expectedDeadband, ui.Host.Config.Color.BlendDeadband);

        // Inline Undo notice appears and survives non-colour edits.
        Assert.True(settings.CanUndoColorReset);
        var undoButton = ui.Window.GetVisualDescendants()
            .OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && Equals(b.Content, "Undo"));
        ui.Screenshot("settings-advanced-colour-undo");

        settings.TargetFps = 45;
        UiHarness.Pump();
        Assert.True(settings.CanUndoColorReset);

        // Clicking Undo restores exact pre-reset ColorSettings and hides the notice.
        undoButton.Command!.Execute(null);
        UiHarness.Pump();
        Assert.False(settings.CanUndoColorReset);
        Assert.Equal(2.0, settings.Gamma);
        Assert.Equal(38, settings.BlackThreshold);
        Assert.Equal(15, settings.MinBrightnessPercent);
        Assert.Equal(60, settings.FastChangeThreshold);
        Assert.Equal(80, settings.ChromaWeightPercent);
        Assert.Equal(65, settings.SpatialBlendPercent);
        Assert.Equal(7, settings.EdgeInsetPercent);
        Assert.False(settings.AdaptiveSmoothing);
        Assert.False(settings.EyeComfortDamping);

        // Editing another colour setting after Reset clears the Undo snapshot.
        resetButton.Command!.Execute(null);
        UiHarness.Pump();
        Assert.True(settings.CanUndoColorReset);
        settings.Gamma = 1.55;
        UiHarness.Pump();
        Assert.False(settings.CanUndoColorReset);

        // 3. Eye-comfort flash damping disables when Smooth blend is off and enables when on.
        var eyeComfortToggle = ui.Window.GetVisualDescendants()
            .OfType<ToggleSwitch>()
            .Single(t => Equals(t.OnContent, "Eye-comfort flash damping"));
        Assert.True(settings.IsBlendTransition);
        Assert.True(eyeComfortToggle.IsEnabled);
        Assert.Contains(ui.VisibleTexts(), t => t.Contains("Applies when Smooth blend is on.", StringComparison.Ordinal));

        settings.IsBlendTransition = false;
        UiHarness.Pump();
        Assert.False(eyeComfortToggle.IsEnabled);

        settings.IsBlendTransition = true;
        UiHarness.Pump();
        Assert.True(eyeComfortToggle.IsEnabled);

        // 4. Test pattern warning banner offers one-click "Use live screen" recovery to the previous live backend.
        var liveBackend = settings.Backends.Any(b => b.Value == CaptureBackendKind.Gdi)
            ? CaptureBackendKind.Gdi
            : CaptureBackendKind.Auto;
        settings.Backend = Choices.Find(settings.Backends, liveBackend);
        settings.Backend = Choices.Find(settings.Backends, CaptureBackendKind.TestEdges);
        settings.ShowAdvancedCapture = false;
        settings.ShowAdvancedColour = false;
        UiHarness.Pump();

        Assert.True(settings.IsTestPattern);
        var useLiveButton = ui.Window.GetVisualDescendants()
            .OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && Equals(b.Content, "Use live screen"));
        ui.Screenshot("settings-test-pattern-banner");

        useLiveButton.Command!.Execute(null);
        UiHarness.Pump();

        Assert.False(settings.IsTestPattern);
        Assert.Equal(liveBackend, ui.Host.Config.Capture.Backend);
        Assert.DoesNotContain(ui.Window.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && Equals(b.Content, "Use live screen"));

        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Test_pattern_banner_offers_inline_exit_only_when_live_capture_is_supported()
    {
        // Live-capture platform: button is visible when a test pattern is active and returns to Auto in one click.
        var liveConfig = DemoConfig();
        liveConfig.Capture.Backend = CaptureBackendKind.TestEdges;
        await using (var ui = UiHarness.Create(liveConfig, captureProvider: new LiveCaptureTestProvider()))
        {
            var settings = ui.Main.SettingsPage;
            ui.ShowPage(AppPage.Settings);

            Assert.False(settings.ShowAdvancedCapture);
            Assert.True(settings.IsTestPattern);
            Assert.True(settings.CanExitTestPattern);

            var exitButton = ui.Window.GetVisualDescendants()
                .OfType<Button>()
                .Single(b => string.Equals(b.Content?.ToString(), "Use live screen", StringComparison.Ordinal));
            Assert.True(exitButton.IsEffectivelyVisible);

            ui.Screenshot("settings-test-pattern-inline-exit");

            exitButton.Command!.Execute(exitButton.CommandParameter);
            UiHarness.Pump();

            Assert.Equal(CaptureBackendKind.Auto, settings.Backend.Value);
            Assert.False(settings.IsTestPattern);
            Assert.False(settings.CanExitTestPattern);
            Assert.False(exitButton.IsEffectivelyVisible);
            AssertNoBindingErrors(ui);
        }

        // Test-only platform (PortableCaptureProvider): banner is shown, but inline exit button stays hidden.
        var portableConfig = DemoConfig();
        portableConfig.Capture.Backend = CaptureBackendKind.TestEdges;
        await using (var ui = UiHarness.Create(portableConfig))
        {
            var settings = ui.Main.SettingsPage;
            ui.ShowPage(AppPage.Settings);

            Assert.True(settings.IsTestPattern);
            Assert.False(settings.CanExitTestPattern);

            var exitButton = ui.Window.GetVisualDescendants()
                .OfType<Button>()
                .Single(b => string.Equals(b.Content?.ToString(), "Use live screen", StringComparison.Ordinal));
            Assert.False(exitButton.IsEffectivelyVisible);
            AssertNoBindingErrors(ui);
        }
    }

    private sealed class LiveCaptureTestProvider : IScreenCaptureProvider
    {
        public IReadOnlyList<CaptureBackendKind> SupportedBackends { get; } =
            [CaptureBackendKind.Auto, CaptureBackendKind.DesktopDuplication, CaptureBackendKind.Gdi, CaptureBackendKind.TestRainbow, CaptureBackendKind.TestEdges];

        public IReadOnlyList<MonitorDescriptor> GetMonitors() =>
            [new MonitorDescriptor("display-1", "Main Display", 1920, 1080, true)];

        public IScreenCapture Create(CaptureSettings settings) =>
            new TestPatternCapture(settings.Backend == CaptureBackendKind.TestEdges ? TestPatternKind.Edges : TestPatternKind.Rainbow);
    }

    [AvaloniaFact]
    public async Task Use_live_screen_falls_back_to_automatic_when_started_in_test_pattern_mode()
    {
        var config = DemoConfig();
        config.Capture.Backend = CaptureBackendKind.TestRainbow;
        await using var ui = UiHarness.Create(config, captureProvider: new LiveCaptureTestProvider());
        var settings = ui.Main.SettingsPage;
        ui.ShowPage(AppPage.Settings);

        Assert.True(settings.IsTestPattern);
        var useLiveButton = ui.Window.GetVisualDescendants()
            .OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && Equals(b.Content, "Use live screen"));

        useLiveButton.Command!.Execute(null);
        UiHarness.Pump();

        Assert.False(settings.IsTestPattern);
        Assert.Equal(CaptureBackendKind.Auto, ui.Host.Config.Capture.Backend);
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
