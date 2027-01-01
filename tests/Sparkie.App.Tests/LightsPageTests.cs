using System.Diagnostics;
using System.Net;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Sparkie.App.Controls;
using Sparkie.App.ViewModels;
using Sparkie.Core.Ble;
using Sparkie.Core.Cloud;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Layout;
using Sparkie.Core.Protocol;
using Sparkie.Core.Tests.Fakes;
using Xunit;

namespace Sparkie.App.Tests;

/// <summary>The redesigned Lights page: header, list rows with thumbnails, and the detail card's tabs and Identify.</summary>
public sealed class LightsPageTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    [AvaloniaFact]
    public async Task Header_counts_lights_by_transport_and_follows_changes()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var page = ui.Main.LightsPage;
        ui.ShowPage(AppPage.Lights);

        // The demo config has one Wi-Fi light bar and two Bluetooth lights.
        Assert.Equal("3 lights · 1 Wi-Fi · 2 Bluetooth", page.LightsCountSummary);
        var texts = ui.VisibleTexts().ToList();
        foreach (var expected in new[] { "Lights", "3 lights · 1 Wi-Fi · 2 Bluetooth", "Govee names", "Add by address", "Find lights" })
        {
            Assert.Contains(expected, texts);
        }

        Assert.DoesNotContain("Stop searching", texts);

        var raised = new List<string?>();
        page.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        ui.Main.Devices[0].Transport = Choices.Find(Choices.Transports, TransportKind.Ble);
        Assert.Contains(nameof(DevicesPageViewModel.LightsCountSummary), raised);
        Assert.Equal("3 lights · 3 Bluetooth", page.LightsCountSummary);

        ui.Main.Devices[0].Transport = Choices.Find(Choices.Transports, TransportKind.Lan);
        Assert.Equal("3 lights · 1 Wi-Fi · 2 Bluetooth", page.LightsCountSummary);

        // Removing lights updates the count, down to the empty state.
        while (ui.Main.Devices.Count > 0)
        {
            page.SelectedDevice = ui.Main.Devices[0];
            await page.ConfirmRemoveSelectedCommand.ExecuteAsync(null);
        }

        Assert.Equal("No lights yet", page.LightsCountSummary);
        UiHarness.Pump();
        Assert.Contains("Add your first light", ui.VisibleTexts());
        Assert.DoesNotContain("Select a light", ui.VisibleTexts());
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Rows_and_detail_line_describe_each_light()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var bars = ui.Main.Devices[0];
        var lamp = ui.Main.Devices[2];
        var model = ModelCatalog.Find("H6056")!.Name;

        Assert.Equal($"{model} · 12 segments · Not syncing", bars.ListMeta);
        Assert.Equal($"{model} · Wi-Fi · 127.0.0.1", bars.DetailLine);
        Assert.Equal("DreamView streaming", bars.ModeLabel);
        Assert.EndsWith(" · 1 segment · Not syncing", lamp.ListMeta);
        Assert.Contains(" · Bluetooth · A4:C1:38:AB:CD:EF", lamp.DetailLine);

        var raised = new List<string?>();
        bars.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        bars.Address = string.Empty;
        Assert.Contains(nameof(DeviceViewModel.DetailLine), raised);
        Assert.Equal($"{model} · Wi-Fi · no address yet", bars.DetailLine);

        raised.Clear();
        bars.SegmentCount = 8;
        Assert.Contains(nameof(DeviceViewModel.ListMeta), raised);
        Assert.Equal($"{model} · 8 segments · Not syncing", bars.ListMeta);

        // The shape is cached per light and rebuilt when the light changes (the page's change hook invalidates it).
        Assert.Contains(nameof(DeviceViewModel.PhysicalLayout), raised);
        Assert.Equal(8, bars.PhysicalLayout.Nodes.Count);
        Assert.Same(bars.PhysicalLayout, bars.PhysicalLayout);
        Assert.Equal(8, bars.VisualToHardware.Count);

        // Single colour sends one colour: the row says so.
        raised.Clear();
        bars.IsSingleColourMode = true;
        Assert.Equal(LanStreamMode.ColorWc, bars.Model.LanMode);
        Assert.False(bars.IsDreamViewMode);
        Assert.Equal("Single colour", bars.ModeLabel);
        Assert.Contains(nameof(DeviceViewModel.ModeLabel), raised);
        Assert.Equal($"{model} · 1 segment · Not syncing", bars.ListMeta);

        bars.IsSingleColourMode = false; // Ignored: pick the other option instead.
        Assert.Equal(LanStreamMode.ColorWc, bars.Model.LanMode);
        bars.IsDreamViewMode = true;
        Assert.Equal(LanStreamMode.Razer, bars.Model.LanMode);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Detail_tab_is_remembered_across_lights_and_calibration_opens_the_colour_tab()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var page = ui.Main.LightsPage;
        ui.ShowPage(AppPage.Lights);
        page.SelectedDevice = ui.Main.Devices[0];
        UiHarness.Pump();

        Assert.Equal(DevicesPageViewModel.OverviewTab, page.SelectedDetailTab);
        var texts = ui.VisibleTexts().ToList();
        foreach (var expected in new[] { "Overview", "Connection", "Colour", "Test this light", "Segments", "Map to screen", "Calibrate segment order", "About this light", "Blink light", "Used when syncing", "Segment 1 is outlined in white" })
        {
            Assert.Contains(expected, texts);
        }

        Assert.DoesNotContain("Identify", texts);
        Assert.DoesNotContain("Identify & calibrate", texts);

        Assert.DoesNotContain("Connect with", texts);
        ui.Screenshot("lights-overview");

        page.SelectedDetailTab = DevicesPageViewModel.ConnectionTab;
        UiHarness.Pump();
        Assert.True(page.IsConnectionTab);
        texts = ui.VisibleTexts().ToList();
        Assert.Contains("Connect with", texts);
        Assert.Contains("Wi-Fi mode", texts);
        Assert.Contains("DreamView streaming", texts);
        Assert.Contains("Remove this light", texts.Concat(ButtonTexts(ui)));
        Assert.DoesNotContain("Test this light", texts);
        ui.Screenshot("lights-connection");

        // Picking another light keeps the Connection tab, and shows its Bluetooth settings.
        page.SelectedDevice = ui.Main.Devices[1];
        UiHarness.Pump();
        Assert.Equal(DevicesPageViewModel.ConnectionTab, page.SelectedDetailTab);
        var tabs = ui.Window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Classes.Contains("tabs"));
        Assert.Equal(DevicesPageViewModel.ConnectionTab, tabs.SelectedIndex);
        texts = ui.VisibleTexts().ToList();
        Assert.Contains("Connect with", texts);
        Assert.Contains("Bluetooth mode", texts);
        Assert.DoesNotContain("Wi-Fi mode", texts);

        // Clicking a tab header drives the page's tab.
        tabs.SelectedIndex = DevicesPageViewModel.ColourTab;
        UiHarness.Pump();
        Assert.True(page.IsColourTab);
        texts = ui.VisibleTexts().ToList();
        foreach (var expected in new[] { "Guided colour calibration", "Warmth", "Brightness", "Relative brightness", "Gamma", "Red", "Green", "Blue" })
        {
            Assert.Contains(expected, texts);
        }

        ui.Screenshot("lights-colour");

        // Out-of-range tabs clamp.
        page.SelectedDetailTab = 7;
        Assert.Equal(DevicesPageViewModel.ColourTab, page.SelectedDetailTab);

        // Reset to defaults restores the light's colour calibration.
        var tv = ui.Main.Devices[1];
        tv.ColorTemperatureK = 4000;
        tv.Gamma = 1.8;
        page.ResetColourCalibrationCommand.Execute(null);
        Assert.Equal(6500, tv.ColorTemperatureK);
        Assert.Equal(1.0, tv.Gamma);

        // Starting a calibration from another tab jumps to Colour.
        page.SelectedDetailTab = DevicesPageViewModel.OverviewTab;
        page.SelectedDevice = ui.Main.Devices[0];
        await page.StartCalibrationCommand.ExecuteAsync(null);
        Assert.Equal(DevicesPageViewModel.ColourTab, page.SelectedDetailTab);
        UiHarness.Pump();
        var guidedTexts = ui.VisibleTexts().ToList();
        Assert.Contains("Step 1 of 5: White Balance", guidedTexts);
        Assert.DoesNotContain("Guided colour calibration", guidedTexts);
        Assert.Contains("Warmth", guidedTexts);
        var moreSliders = ui.Window.GetVisualDescendants().OfType<Expander>().Single(e => Equals(e.Header, "More light sliders"));
        moreSliders.IsExpanded = true;
        UiHarness.Pump();
        var expandedTexts = ui.VisibleTexts().ToList();
        foreach (var expected in new[] { "Warmth", "Brightness", "Gamma", "Red", "Green", "Blue" })
        {
            Assert.Contains(expected, expandedTexts);
        }
        Assert.DoesNotContain("Relative brightness", expandedTexts);

        foreach (var drifted in new[] { "Colour warmth", "Red gain", "Green gain", "Blue gain" })
        {
            Assert.DoesNotContain(drifted, guidedTexts);
        }

        ui.Screenshot("lights-calibration");
        await page.CloseCalibrationAsync();
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Connect_with_and_wifi_mode_choices_write_through()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var page = ui.Main.LightsPage;
        var bars = ui.Main.Devices[0];
        page.SelectedDevice = bars;
        page.SelectedDetailTab = DevicesPageViewModel.ConnectionTab;
        ui.ShowPage(AppPage.Lights);

        Assert.True(bars.UseWifi);
        Assert.False(bars.UseBluetooth);
        var raised = new List<string?>();
        bars.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        bars.UseBluetooth = true;
        Assert.Equal(TransportKind.Ble, bars.Model.Transport);
        Assert.False(bars.IsLan);
        Assert.True(bars.UseBluetooth);
        Assert.False(bars.UseWifi);
        Assert.Contains(nameof(DeviceViewModel.UseWifi), raised);
        Assert.Contains(nameof(DeviceViewModel.UseBluetooth), raised);
        Assert.Contains(nameof(DeviceViewModel.ModeLabel), raised);
        Assert.Contains(" · Bluetooth · ", bars.DetailLine);
        UiHarness.Pump();
        Assert.Contains("Bluetooth mode", ui.VisibleTexts());
        Assert.DoesNotContain("Wi-Fi mode", ui.VisibleTexts());

        bars.UseWifi = false; // Ignored: pick Bluetooth or Wi-Fi, never neither.
        Assert.Equal(TransportKind.Ble, bars.Model.Transport);
        bars.UseWifi = true;
        Assert.Equal(TransportKind.Lan, bars.Model.Transport);
        Assert.True(bars.IsLan);

        // Clicking the segmented Wi-Fi mode buttons drives the light's mode; the full list stays in More Wi-Fi options.
        UiHarness.Pump();
        var single = ui.Window.GetVisualDescendants().OfType<RadioButton>()
            .Single(r => r.IsEffectivelyVisible && r.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Single colour"));
        single.IsChecked = true;
        UiHarness.Pump();
        Assert.Equal(LanStreamMode.ColorWc, bars.Model.LanMode);
        var expander = ui.Window.GetVisualDescendants().OfType<Expander>().Single(e => Equals(e.Header, "More Wi-Fi options"));
        expander.IsExpanded = true;
        UiHarness.Pump();
        var modes = ui.Window.GetVisualDescendants().OfType<ComboBox>().Single(c => c.IsEffectivelyVisible && ReferenceEquals(c.ItemsSource, Choices.LanModes));
        modes.SelectedItem = Choices.Find(Choices.LanModes, LanStreamMode.PtRealSegments);
        Assert.Equal(LanStreamMode.PtRealSegments, bars.Model.LanMode);
        Assert.Equal("Per-segment (experimental)", bars.ModeLabel);
        Assert.False(bars.IsDreamViewMode);
        Assert.False(bars.IsSingleColourMode);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Identify_blinks_the_light_and_stops_by_itself_but_not_a_newer_test()
    {
        var config = UiTests.DemoConfig();
        config.Devices[0].RazerStartDelayMs = 0;
        await using var ui = UiHarness.Create(config);
        var page = ui.Main.LightsPage;
        var bars = ui.Main.Devices[0];
        page.SelectedDevice = bars;
        ui.ShowPage(AppPage.Lights);

        await page.IdentifyCommand.ExecuteAsync(null);
        Assert.Equal(TestPattern.Identify, ui.Main.ActiveTestPattern);
        Assert.Same(bars, ui.Main.TestingDevice);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.RazerFrames.Any(f => f.Length == 12 && f.All(c => c == Core.Color.Rgb.White)), Timeout),
            "Identify should blink the light white.");

        // It stops on its own after about three seconds.
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.ActiveTestPattern is null && ui.Host.Tests.Output is null, DevicesPageViewModel.IdentifyDuration + TimeSpan.FromSeconds(5)),
            $"Identify kept running: {ui.Main.ActiveTestPattern}");
        Assert.Null(ui.Main.TestingDevice);

        // A test picked while Identify runs is not stopped by Identify's timer.
        await page.IdentifyCommand.ExecuteAsync(null);
        Assert.Equal(TestPattern.Identify, ui.Main.ActiveTestPattern);
        await page.TestCommand.ExecuteAsync("Green");
        Assert.Equal(TestPattern.Green, ui.Main.ActiveTestPattern);
        // Waits past Identify's own timer, whatever its duration.
        Assert.False(await UiHarness.WaitUntilAsync(() => ui.Main.ActiveTestPattern != TestPattern.Green, DevicesPageViewModel.IdentifyDuration + TimeSpan.FromMilliseconds(500)),
            "Identify's timer stopped a newer test.");
        Assert.Same(bars, ui.Main.TestingDevice);

        await page.TestCommand.ExecuteAsync("Off");
        Assert.Null(ui.Main.ActiveTestPattern);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Identify_on_a_light_that_cannot_be_tested_still_lets_the_earlier_blink_stop()
    {
        var config = UiTests.DemoConfig();
        config.Devices[0].RazerStartDelayMs = 0;
        await using var ui = UiHarness.Create(config);
        var page = ui.Main.LightsPage;
        var bars = ui.Main.Devices[0];
        page.SelectedDevice = bars;
        ui.ShowPage(AppPage.Lights);

        await page.IdentifyCommand.ExecuteAsync(null);
        Assert.Equal(TestPattern.Identify, ui.Main.ActiveTestPattern);
        Assert.Same(bars, ui.Main.TestingDevice);

        // Within Identify's window, press Identify on a light that has no address yet: it can't blink...
        page.AddManuallyCommand.Execute(null);
        var noAddress = page.SelectedDevice!;
        Assert.NotSame(bars, noAddress);
        Assert.Equal(string.Empty, noAddress.Address);
        await page.IdentifyCommand.ExecuteAsync(null);
        Assert.Same(bars, ui.Main.TestingDevice);
        Assert.Equal(TestPattern.Identify, ui.Main.ActiveTestPattern);

        // ...and the first light's blink still stops by itself.
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.ActiveTestPattern is null && ui.Host.Tests.Output is null, DevicesPageViewModel.IdentifyDuration + TimeSpan.FromSeconds(5)),
            $"The earlier Identify kept blinking: {ui.Main.ActiveTestPattern} on {ui.Main.TestingDevice?.Title}");
        Assert.Null(ui.Main.TestingDevice);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Conditional_stop_never_stops_a_test_picked_at_the_same_moment()
    {
        var config = UiTests.DemoConfig();
        config.Devices[0].RazerStartDelayMs = 0;
        await using var ui = UiHarness.Create(config);
        var main = ui.Main;
        var bars = main.Devices[0];
        var lamp = main.Devices[2];

        // The stop re-checks under the test gate: only the named light and pattern are stopped.
        await main.RunTestAsync(bars, TestPattern.Red);
        Assert.False(await main.StopTestIfAsync(bars, TestPattern.Identify));
        Assert.False(await main.StopTestIfAsync(lamp, TestPattern.Red));
        Assert.Equal(TestPattern.Red, main.ActiveTestPattern);
        Assert.Same(bars, main.TestingDevice);

        // Identify's stop racing a newly picked pattern: whichever takes the gate first, the new pattern survives.
        await main.RunTestAsync(bars, TestPattern.Identify);
        var run = main.RunTestAsync(bars, TestPattern.Green);
        var stop = main.StopTestIfAsync(bars, TestPattern.Identify);
        await Task.WhenAll(run, stop);
        Assert.Equal(TestPattern.Green, main.ActiveTestPattern);
        Assert.Same(bars, main.TestingDevice);
        Assert.NotNull(ui.Host.Tests.Output);

        Assert.True(await main.StopTestIfAsync(bars, TestPattern.Green));
        Assert.Null(main.ActiveTestPattern);
        Assert.Null(main.TestingDevice);
        Assert.Null(ui.Host.Tests.Output);
    }

    [AvaloniaFact]
    public async Task Test_status_line_only_describes_a_test_on_the_selected_light()
    {
        var config = UiTests.DemoConfig();
        config.Devices[0].RazerStartDelayMs = 0;
        await using var ui = UiHarness.Create(config);
        var page = ui.Main.LightsPage;
        var bars = ui.Main.Devices[0];
        var tv = ui.Main.Devices[1];
        page.SelectedDevice = bars;
        page.SelectedDetailTab = DevicesPageViewModel.OverviewTab;
        ui.ShowPage(AppPage.Lights);

        await page.TestCommand.ExecuteAsync("SegmentWalk");
        var description = ui.Main.TestDescription;
        Assert.False(string.IsNullOrEmpty(description));
        Assert.Equal(description, page.SelectedTestDescription);
        UiHarness.Pump();
        Assert.Contains(description, ui.VisibleTexts());

        // Another light's Overview doesn't describe the walk running on the bars.
        page.SelectedDevice = tv;
        Assert.Null(page.SelectedTestDescription);
        UiHarness.Pump();
        Assert.DoesNotContain(description, ui.VisibleTexts());

        page.SelectedDevice = bars;
        Assert.Equal(description, page.SelectedTestDescription);

        var raised = new List<string?>();
        page.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        await page.TestCommand.ExecuteAsync("Off");
        Assert.Contains(nameof(DevicesPageViewModel.SelectedTestDescription), raised);
        Assert.Null(page.SelectedTestDescription);
        UiHarness.Pump();
        Assert.DoesNotContain(description, ui.VisibleTexts());
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Add_by_address_opens_the_new_light_on_its_connection_tab()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var page = ui.Main.LightsPage;
        page.SelectedDetailTab = DevicesPageViewModel.OverviewTab;
        ui.ShowPage(AppPage.Lights);

        page.AddManuallyCommand.Execute(null);
        Assert.Same(ui.Main.Devices[^1], page.SelectedDevice);
        Assert.True(page.IsConnectionTab);
        UiHarness.Pump();
        var texts = ui.VisibleTexts().ToList();
        Assert.Contains("Address", texts);
        Assert.Contains("Connect with", texts);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Bluetooth_lights_show_their_last_measured_signal()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var page = ui.Main.LightsPage;
        var bars = ui.Main.Devices[0];
        var tv = ui.Main.Devices[1];
        page.SelectedDevice = tv;
        ui.ShowPage(AppPage.Lights);

        // Not measured yet: no signal chip.
        Assert.Null(tv.SignalDbm);
        Assert.False(tv.HasSignal);
        UiHarness.Pump();
        Assert.DoesNotContain(ui.VisibleTexts(), t => t.StartsWith("Signal ", StringComparison.Ordinal));

        // A scan that sees the light's advertisement measures it (addresses match whatever their spelling).
        page.OnBleFound(new Core.Ble.BleAdvertisement(tv.Address.ToLowerInvariant(), "ihoment_H6199_3456", -62, "H6199", true));
        Assert.Equal((short)-62, tv.SignalDbm);
        Assert.True(tv.HasSignal);
        Assert.Equal("Signal good · -62 dBm", tv.SignalText);
        UiHarness.Pump();
        Assert.Contains("Signal good · -62 dBm", ui.VisibleTexts());
        Assert.Null(ui.Main.Devices[2].SignalDbm);

        // A new address forgets the old measurement.
        var address = tv.Address;
        tv.Address = "A4:C1:38:99:99:99";
        Assert.Null(tv.SignalDbm);
        Assert.False(tv.HasSignal);
        tv.Address = address;

        // Wi-Fi lights have no Bluetooth signal to show.
        bars.SignalDbm = -50;
        Assert.False(bars.HasSignal);

        // A light added from the scan keeps the signal the scan measured.
        page.OnBleFound(new Core.Ble.BleAdvertisement("A4:C1:38:00:00:77", "ihoment_H6008_0077", -88, "H6008", true));
        var found = page.Discovered.Single(f => f.Address == "A4:C1:38:00:00:77");
        page.AddDiscoveredCommand.Execute(found);
        Assert.Equal((short)-88, page.SelectedDevice!.SignalDbm);
        Assert.Equal("Signal weak · -88 dBm", page.SelectedDevice.SignalText);
        AssertNoBindingErrors(ui);
    }

    [Theory]
    [InlineData(-40, "strong")]
    [InlineData(-60, "strong")]
    [InlineData(-61, "good")]
    [InlineData(-75, "good")]
    [InlineData(-76, "fair")]
    [InlineData(-85, "fair")]
    [InlineData(-86, "weak")]
    public void Signal_quality_words_follow_the_rssi(short dbm, string expected) =>
        Assert.Equal(expected, DeviceViewModel.SignalQuality(dbm));

    [AvaloniaFact]
    public async Task Rows_show_compact_shape_thumbnails_with_live_colours_while_syncing()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var main = ui.Main;
        ui.ShowPage(AppPage.Lights);

        var thumbnails = ui.Window.GetVisualDescendants().OfType<DeviceShapeView>().Where(v => v.Compact).ToList();
        Assert.Equal(main.Devices.Count, thumbnails.Count);
        Assert.All(thumbnails, t => Assert.NotNull(t.Layout));
        Assert.All(thumbnails, t => Assert.False(t.ShowFirstSegmentMarker));
        Assert.Equal(main.Devices.Select(d => d.PhysicalLayout), thumbnails.Select(t => t.Layout));

        // The large drawing in the detail card marks segment 1.
        var large = Assert.Single(ui.Window.GetVisualDescendants().OfType<DeviceShapeView>(), v => !v.Compact);
        Assert.True(large.ShowFirstSegmentMarker);
        Assert.Same(main.LightsPage.SelectedDeviceLayout, large.Layout);

        // Without live colours the segment strip gives way to a hint, and there is no updates figure yet.
        Assert.False(main.LightsPage.HasSelectedDeviceVisualColors);
        Assert.DoesNotContain("Segment order, 1 → N", ui.VisibleTexts());
        Assert.False(main.Devices[0].IsRunning);

        await main.ToggleSyncCommand.ExecuteAsync(null);
        var bars = main.Devices[0];
        Assert.True(await UiHarness.WaitUntilAsync(() => bars.VisualColors.Count > 0, Timeout), "The Lights page got no live colours.");
        Assert.True(await UiHarness.WaitUntilAsync(() => thumbnails[0].Colors is { Count: > 0 }, Timeout), "The row thumbnail shows no live colours.");
        Assert.True(await UiHarness.WaitUntilAsync(() => bars.UpdatesText != "—" && bars.ListMeta.EndsWith(bars.StatusText, StringComparison.Ordinal), Timeout));
        Assert.True(bars.IsRunning);
        Assert.True(await UiHarness.WaitUntilAsync(() => main.LightsPage.HasSelectedDeviceVisualColors, Timeout));
        Assert.Contains("Segment order, 1 → N", ui.VisibleTexts());
        ui.Screenshot("lights-syncing");
        await main.StopSyncAsync();
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Inline_discovery_shows_progress_hint_and_added_items()
    {
        var config = new Core.Config.AppConfig { ExtraLanAddresses = ["127.0.0.1"] };
        await using var ui = UiHarness.Create(config);
        ui.Bluetooth.Advertisements.Add(new Core.Ble.BleAdvertisement("A4:C1:38:00:11:22", "ihoment_H6199_1A2B", -58, "H6199", true));
        var page = ui.Main.LightsPage;
        ui.ShowPage(AppPage.Lights);
        Assert.Equal("Nearby lights", page.DiscoveryTitle);

        var search = page.FindLightsCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => page.Discovered.Count == 2, Timeout));
        Assert.Equal("Looking for nearby lights…", page.DiscoveryTitle);
        var texts = ui.VisibleTexts().ToList();
        Assert.Contains("Looking for nearby lights…", texts);
        Assert.Contains("Stop searching", texts);
        Assert.DoesNotContain("Find lights", texts);
        Assert.Contains(texts, t => t.Contains("LAN Control", StringComparison.Ordinal) && t.Contains("close Govee Home", StringComparison.Ordinal));

        page.AddDiscoveredCommand.Execute(page.Discovered[0]);
        UiHarness.Pump();
        Assert.Contains("Added ✓", ui.VisibleTexts());
        ui.Screenshot("lights-discovery");

        page.StopDiscoveryCommand.Execute(null);
        await search;
        Assert.Equal("Nearby lights", page.DiscoveryTitle);
        UiHarness.Pump();
        Assert.Contains("Find lights", ui.VisibleTexts());
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Lights_page_fits_the_minimum_window_width()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.Window.Width = 1000;
        ui.ShowPage(AppPage.Lights);
        ui.Main.LightsPage.SelectedDevice = ui.Main.Devices[1];
        UiHarness.Pump();

        var list = ui.Window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Classes.Contains("lightRows"));
        Assert.InRange(list.Bounds.Width, 300, 380);
        var identify = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Command == ui.Main.LightsPage.IdentifyCommand);
        Assert.True(identify.IsEffectivelyVisible);
        ui.Screenshot("lights-narrow");
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Removing_or_editing_a_light_clears_Added_state_so_it_can_be_readded_from_discovery()
    {
        await using var ui = UiHarness.Create(new Sparkie.Core.Config.AppConfig());
        var page = ui.Main.LightsPage;
        ui.ShowPage(AppPage.Lights);
        page.ShowDiscovery = true;

        page.OnLanDevice(new Sparkie.Core.Protocol.LanDeviceInfo(
            System.Net.IPAddress.Parse("192.168.1.50"), "AA:BB:CC:DD:EE:01", "H6022"));
        page.OnBleFound(new Sparkie.Core.Ble.BleAdvertisement("A4:C1:38:11:22:33", "Govee_H6054_2233", -62, "H6054", true));
        UiHarness.Pump();

        Assert.Equal(2, page.Discovered.Count);
        var lanFound = page.Discovered.Single(d => d.IsLan);
        var bleFound = page.Discovered.Single(d => !d.IsLan);
        Assert.False(lanFound.IsAdded);
        Assert.False(bleFound.IsAdded);

        // Add both lights.
        lanFound.AddCommand.Execute(null);
        bleFound.AddCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(lanFound.IsAdded);
        Assert.False(lanFound.CanAdd);
        Assert.True(bleFound.IsAdded);
        Assert.False(bleFound.CanAdd);

        // Remove the Wi-Fi light -> must immediately clear IsAdded so it can be re-added.
        page.SelectedDevice = ui.Main.Devices.Single(d => d.IsLan);
        await page.ConfirmRemoveSelectedCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.False(lanFound.IsAdded);
        Assert.True(lanFound.CanAdd);

        // Re-adding the Wi-Fi light succeeds.
        lanFound.AddCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(lanFound.IsAdded);
        Assert.Equal(2, ui.Main.Devices.Count);

        // Editing a light's address also refreshes IsAdded immediately.
        var bleDevice = ui.Main.Devices.Single(d => d.IsBle);
        bleDevice.Address = "A4:C1:38:99:99:99";
        UiHarness.Pump();
        Assert.False(bleFound.IsAdded);
        Assert.True(bleFound.CanAdd);

        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Different_wifi_model_or_device_id_on_same_ip_is_not_marked_added()
    {
        var config = new Sparkie.Core.Config.AppConfig
        {
            Devices =
            [
                new DeviceConfig
                {
                    Name = "Rope",
                    Sku = "H61D5",
                    Transport = TransportKind.Lan,
                    Address = "192.168.1.3",
                    LanDeviceId = "AA:BB:CC:DD:EE:01",
                },
            ],
        };
        await using var ui = UiHarness.Create(config);
        var page = ui.Main.LightsPage;
        ui.ShowPage(AppPage.Lights);
        page.ShowDiscovery = true;

        // Another Wi-Fi light (H6048) answers at the same IP 192.168.1.3 with a different DeviceId.
        page.OnLanDevice(new Sparkie.Core.Protocol.LanDeviceInfo(
            System.Net.IPAddress.Parse("192.168.1.3"), "11:22:33:44:55:66", "H6048"));
        UiHarness.Pump();

        var h6048 = Assert.Single(page.Discovered);
        Assert.False(h6048.IsAdded);
        Assert.True(h6048.CanAdd);

        // Even if Rope had no LanDeviceId yet, mismatched SKU (H61D5 vs H6048) must not mark H6048 as Added or steal its id.
        ui.Main.Devices[0].Model.LanDeviceId = string.Empty;
        ui.Main.OnLanDeviceSeen(new Sparkie.Core.Protocol.LanDeviceInfo(
            System.Net.IPAddress.Parse("192.168.1.3"), "11:22:33:44:55:66", "H6048"));
        page.OnLanDevice(new Sparkie.Core.Protocol.LanDeviceInfo(
            System.Net.IPAddress.Parse("192.168.1.3"), "11:22:33:44:55:66", "H6048"));
        UiHarness.Pump();

        Assert.Equal(string.Empty, ui.Main.Devices[0].Model.LanDeviceId);
        Assert.False(h6048.IsAdded);
        Assert.True(h6048.CanAdd);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Govee_names_button_hides_with_zero_lights_until_discovery_or_a_light_exists()
    {
        await using var ui = UiHarness.Create(new AppConfig());
        var page = ui.Main.LightsPage;
        ui.ShowPage(AppPage.Lights);

        var goveeButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "GoveeNamesButton");
        Assert.False(page.ShowGoveeNamesButton);
        Assert.False(goveeButton.IsEffectivelyVisible);
        Assert.DoesNotContain("Govee names", ui.VisibleTexts());
        ui.Screenshot("lights-empty");

        // Opening discovery reveals the header button even with zero lights.
        page.ShowDiscovery = true;
        UiHarness.Pump();
        Assert.True(page.ShowGoveeNamesButton);
        Assert.True(goveeButton.IsEffectivelyVisible);

        // Closing discovery hides it again while there are still zero lights.
        page.CloseDiscoveryCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(page.ShowGoveeNamesButton);
        Assert.False(goveeButton.IsEffectivelyVisible);

        // Adding a light makes the header button visible.
        page.AddManuallyCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(page.ShowGoveeNamesButton);
        Assert.True(goveeButton.IsEffectivelyVisible);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Govee_names_flyout_leaves_devices_unclipped_supports_enter_and_dismissible_banner()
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
        ui.ShowPage(AppPage.Lights);

        // Open Nearby lights with 3 discovered lights.
        var search = page.FindLightsCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => page.Discovered.Count == 3, Timeout));
        page.StopDiscoveryCommand.Execute(null);
        await search;
        UiHarness.Pump();

        // Open the Govee names flyout from the header button.
        var goveeButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "GoveeNamesButton");
        var flyout = Assert.IsType<Flyout>(goveeButton.Flyout);
        flyout.ShowAt(goveeButton);
        UiHarness.Pump();

        Assert.True(flyout.IsOpen);
        Assert.True(page.ShowNameImport);

        // Both configured lights in column 0 must remain fully visible and unclipped inside the Devices ListBox.
        var list = ui.Window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Classes.Contains("lightRows"));
        var rows = list.GetVisualDescendants().OfType<ListBoxItem>().ToList();
        Assert.Equal(2, rows.Count);
        foreach (var row in rows)
        {
            var topLeft = row.TranslatePoint(new Point(0, 0), list);
            var bottomRight = row.TranslatePoint(new Point(row.Bounds.Width, row.Bounds.Height), list);
            Assert.NotNull(topLeft);
            Assert.NotNull(bottomRight);
            Assert.True(topLeft.Value.Y >= -1, $"Row top {topLeft.Value.Y} clipped above ListBox.");
            Assert.True(bottomRight.Value.Y <= list.Bounds.Height + 1, $"Row bottom {bottomRight.Value.Y} clipped below ListBox height {list.Bounds.Height}.");
        }

        ui.Screenshot("lights-govee-flyout-open");

        // Hold an in-flight request to verify Enter triggers GetNamesCommand and disables Read names while fetching.
        var gate = new TaskCompletionSource<(HttpStatusCode, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        ui.Cloud.RespondAsync = (_, _) => gate.Task;

        var flyoutContent = Assert.IsAssignableFrom<Control>(flyout.Content);
        var apiKeyBox = flyoutContent.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "GoveeApiKeyBox");
        var readNamesButton = flyoutContent.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Read names"));
        var readNamesRight = readNamesButton.TranslatePoint(new Point(readNamesButton.Bounds.Width, 0), flyoutContent);
        Assert.NotNull(readNamesRight);
        Assert.True(readNamesRight.Value.X <= flyoutContent.Bounds.Width + 1,
            $"Read names button right edge {readNamesRight.Value.X} overflowed flyout width {flyoutContent.Bounds.Width}.");
        Assert.False(page.CanFetchNames);
        Assert.False(readNamesButton.IsEnabled);

        // Whitespace-only input keeps Read names disabled and prevents Enter from calling the cloud client.
        page.ApiKey = "   ";
        apiKeyBox.Focus();
        UiHarness.Pump();
        Assert.False(page.CanFetchNames);
        Assert.False(readNamesButton.IsEnabled);
        ui.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        UiHarness.Pump();
        Assert.False(page.IsFetchingNames);
        Assert.Empty(ui.Cloud.Requests);

        page.ApiKey = "enter-test-key";
        UiHarness.Pump();
        Assert.True(page.CanFetchNames);
        Assert.True(readNamesButton.IsEnabled);
        apiKeyBox.Focus();
        UiHarness.Pump();
        ui.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Assert.True(await UiHarness.WaitUntilAsync(() => page.IsFetchingNames, Timeout), "Pressing Enter should start GetNamesCommand.");
        UiHarness.Pump();
        Assert.False(readNamesButton.IsEnabled);
        Assert.Equal("enter-test-key", page.ApiKey);
        Assert.False(page.HasNamesBanner);

        // Fail with 401: flyout stays open, ApiKey is preserved for retry, Read names re-enables, inline error is shown, no top banner.
        gate.SetResult((HttpStatusCode.Unauthorized, ""));
        Assert.True(await UiHarness.WaitUntilAsync(() => !page.IsFetchingNames, Timeout));
        UiHarness.Pump();
        Assert.True(flyout.IsOpen);
        Assert.True(page.ShowNameImport);
        Assert.Equal("enter-test-key", page.ApiKey);
        Assert.True(readNamesButton.IsEnabled);
        Assert.True(page.HasNamesError);
        Assert.False(page.HasNamesBanner);
        Assert.Equal([GoveeCloudClient.DevicesUri], ui.Cloud.Requests.Select(r => r.Uri));

        // Now succeed: flyout closes, ApiKey clears, and the dismissible top-level status banner appears.
        ui.Cloud.Requests.Clear();
        ui.Cloud.RespondAsync = null;
        ui.Cloud.Respond = _ => (HttpStatusCode.OK, FakeGoveeCloud.DevicesJson(
            ("11:22:A4:C1:38:12:E1:4F", "H6008", "Kitchen"),
            ("33:44:A4:C1:38:12:47:85", "H6008", "Hallway"),
            ("55:66:D0:C9:07:00:46:13", "H6008", "Bedroom")));
        page.ApiKey = "valid-key";
        await page.GetNamesCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.False(flyout.IsOpen);
        Assert.False(page.ShowNameImport);
        Assert.Equal(string.Empty, page.ApiKey);
        Assert.False(page.HasNamesError);
        Assert.True(page.HasNamesBanner);
        Assert.Contains(page.NamesStatus, ui.VisibleTexts());
        ui.Screenshot("lights-govee-banner");

        // Clicking Dismiss clears NamesStatus and hides the banner immediately.
        var dismissButton = ui.Window.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && b.Command == page.DismissNamesStatusCommand);
        dismissButton.Command!.Execute(null);
        UiHarness.Pump();

        Assert.Equal(string.Empty, page.NamesStatus);
        Assert.False(page.HasNamesStatus);
        Assert.False(page.HasNamesBanner);
        Assert.False(dismissButton.IsEffectivelyVisible);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Discovery_caps_non_govee_ble_with_lru_retains_lan_and_govee_and_clears_stale_on_close_or_rescan()
    {
        await using var ui = UiHarness.Create(new AppConfig());
        var page = ui.Main.LightsPage;
        ui.ShowPage(AppPage.Lights);
        page.ShowDiscovery = true;

        // Add 2 LAN lights and 3 Govee BLE lights.
        page.OnLanDevice(new Sparkie.Core.Protocol.LanDeviceInfo(
            IPAddress.Parse("192.168.1.10"), "AA:BB:CC:DD:EE:10", "H6056"));
        page.OnLanDevice(new Sparkie.Core.Protocol.LanDeviceInfo(
            IPAddress.Parse("192.168.1.11"), "AA:BB:CC:DD:EE:11", "H6022"));
        for (var i = 0; i < 3; i++)
        {
            page.OnBleFound(new BleAdvertisement($"A4:C1:38:00:01:{i:X2}", $"ihoment_H6008_01{i:X2}", (short)(-55 - i), "H6008", true));
        }

        // Feed MaxNonGoveeBleEntries + 30 non-Govee BLE devices, refreshing the oldest one before eviction.
        var totalNonGovee = DevicesPageViewModel.MaxNonGoveeBleEntries + 30;
        for (var i = 0; i < DevicesPageViewModel.MaxNonGoveeBleEntries; i++)
        {
            page.OnBleFound(new BleAdvertisement($"DE:AD:BE:00:{(i >> 8) & 0xFF:X2}:{i & 0xFF:X2}", $"Phone {i}", -75, null, false));
        }

        // Touch device 0 so it becomes most recently seen; device 1 should be evicted first.
        page.OnBleFound(new BleAdvertisement("DE:AD:BE:00:00:00", "Phone 0", -72, null, false));

        // Promote device 2 from non-Govee to Govee; it must never be evicted.
        page.OnBleFound(new BleAdvertisement("DE:AD:BE:00:00:02", "ihoment_H6008_0002", -68, "H6008", true));

        for (var i = DevicesPageViewModel.MaxNonGoveeBleEntries; i < totalNonGovee; i++)
        {
            page.OnBleFound(new BleAdvertisement($"DE:AD:BE:00:{(i >> 8) & 0xFF:X2}:{i & 0xFF:X2}", $"Phone {i}", -75, null, false));
        }

        // 2 LAN + 4 Govee BLE (including promoted device 2) + 200 capped non-Govee BLE = 206 total.
        Assert.Equal(2 + 4 + DevicesPageViewModel.MaxNonGoveeBleEntries, page.FoundCount);
        Assert.Equal(6, page.Discovered.Count);

        page.ShowAllBluetooth = true;
        Assert.Equal(2 + 4 + DevicesPageViewModel.MaxNonGoveeBleEntries, page.Discovered.Count);
        Assert.Contains(page.Discovered, d => d.Address == "DE:AD:BE:00:00:00");
        Assert.Contains(page.Discovered, d => d.Address == "DE:AD:BE:00:00:02");
        Assert.DoesNotContain(page.Discovered, d => d.Address == "DE:AD:BE:00:00:01");

        // CloseDiscovery clears stale non-Govee entries while retaining LAN and Govee entries.
        page.CloseDiscoveryCommand.Execute(null);
        Assert.Equal(6, page.FoundCount);
        Assert.Equal(6, page.Discovered.Count);

        // Re-populate non-Govee entries and verify a new FindLightsAsync session clears them.
        page.OnBleFound(new BleAdvertisement("DE:AD:BE:11:22:33", "Stale Headset", -80, null, false));
        Assert.Equal(7, page.FoundCount);
        var search = page.FindLightsCommand.ExecuteAsync(null);
        page.StopDiscoveryCommand.Execute(null);
        await search;
        Assert.Equal(6, page.FoundCount);
        Assert.DoesNotContain(page.Discovered, d => d.Address == "DE:AD:BE:11:22:33");
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Discovery_indexed_lookups_update_signal_isAdded_and_preserve_ordering()
    {
        var config = new AppConfig
        {
            Devices =
            [
                new DeviceConfig { Name = "Ble Lower", Sku = "H6008", Transport = TransportKind.Ble, Address = "a4-c1-38-11-22-33" },
                new DeviceConfig { Name = "Lan By Id", Sku = "H6056", Transport = TransportKind.Lan, Address = "192.168.1.20", LanDeviceId = "AA:BB:CC:DD:EE:20" },
                new DeviceConfig { Name = "Lan Manual No Id", Sku = "H6022", Transport = TransportKind.Lan, Address = "192.168.1.21", LanDeviceId = "" },
            ],
        };
        await using var ui = UiHarness.Create(config);
        var page = ui.Main.LightsPage;
        ui.ShowPage(AppPage.Lights);
        page.ShowDiscovery = true;

        // BLE signal update matches normalized address regardless of formatting.
        page.OnBleFound(new BleAdvertisement("A4:C1:38:11:22:33", "ihoment_H6008_2233", -61, "H6008", true));
        Assert.Equal((short)-61, ui.Main.Devices[0].SignalDbm);
        Assert.True(page.Discovered.Single(d => d.Address == "A4:C1:38:11:22:33").IsAdded);

        // LAN with matching DeviceId on a moved IP -> IsAdded = true.
        page.OnLanDevice(new Sparkie.Core.Protocol.LanDeviceInfo(
            IPAddress.Parse("192.168.1.99"), "aa:bb:cc:dd:ee:20", "H6056"));
        Assert.True(page.Discovered.Single(d => d.DeviceId == "aa:bb:cc:dd:ee:20").IsAdded);

        // LAN with matching IP and SKU against manual device with empty LanDeviceId -> IsAdded = true.
        page.OnLanDevice(new Sparkie.Core.Protocol.LanDeviceInfo(
            IPAddress.Parse("192.168.1.21"), "11:22:33:44:55:21", "H6022"));
        Assert.True(page.Discovered.Single(d => d.DeviceId == "11:22:33:44:55:21").IsAdded);

        // LAN with different DeviceId on Lan By Id's IP -> never falls back to IP -> IsAdded = false.
        page.OnLanDevice(new Sparkie.Core.Protocol.LanDeviceInfo(
            IPAddress.Parse("192.168.1.20"), "FF:FF:FF:FF:FF:20", "H6056"));
        Assert.False(page.Discovered.Single(d => d.DeviceId == "FF:FF:FF:FF:FF:20").IsAdded);

        // Incremental BLE updates preserve LAN-first, SortRssi descending, Title ascending ordering.
        page.OnBleFound(new BleAdvertisement("A4:C1:38:00:00:AA", "ihoment_H6199_00AA", -50, "H6199", true));
        page.OnBleFound(new BleAdvertisement("A4:C1:38:00:00:BB", "ihoment_H6008_00BB", -70, "H6008", true));
        // Live RSSI jitter must NOT reorder rows because SortRssi captures first observed RSSI.
        page.OnBleFound(new BleAdvertisement("A4:C1:38:00:00:BB", "ihoment_H6008_00BB", -40, "H6008", true));

        // First 3 items are LAN, followed by BLE sorted by SortRssi (-50, -61, -70).
        Assert.Equal(6, page.Discovered.Count);
        Assert.All(page.Discovered.Take(3), d => Assert.True(d.IsLan));
        var bleOrder = page.Discovered.Skip(3).Select(d => d.Address).ToList();
        Assert.Equal(["A4:C1:38:00:00:AA", "A4:C1:38:11:22:33", "A4:C1:38:00:00:BB"], bleOrder);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Discovered_list_virtualizes_rows_and_scales_with_dense_ble_and_cloud_names()
    {
        var config = new AppConfig();
        for (var n = 0; n < 55; n++)
        {
            config.GoveeNames.Add(new GoveeName
            {
                DeviceId = $"11:22:A4:C1:38:00:{n:X2}:{(n * 3) & 0xFF:X2}",
                Sku = "H6008",
                Name = $"Room Bulb {n}",
            });
        }

        await using var ui = UiHarness.Create(config);
        var page = ui.Main.LightsPage;
        ui.ShowPage(AppPage.Lights);
        page.ShowDiscovery = true;

        var sw = Stopwatch.StartNew();
        // 20 Govee BLE devices + 220 non-Govee BLE devices (240 total advertisements).
        for (var i = 0; i < 20; i++)
        {
            page.OnBleFound(new BleAdvertisement($"A4:C1:38:00:{i:X2}:{(i * 3) & 0xFF:X2}", $"ihoment_H6008_{i:X2}{(i * 3) & 0xFF:X2}", (short)(-50 - i), "H6008", true));
        }

        for (var i = 0; i < 220; i++)
        {
            page.OnBleFound(new BleAdvertisement($"FA:CE:00:00:{(i >> 8) & 0xFF:X2}:{i & 0xFF:X2}", $"Nearby BLE {i}", (short)(-60 - (i % 30)), null, false));
        }

        page.ShowAllBluetooth = true;
        sw.Stop();
        UiHarness.Pump();

        // 20 Govee + 200 capped non-Govee = 220 visible items.
        Assert.Equal(220, page.Discovered.Count);
        Assert.Contains(page.Discovered, d => d.Title == "Room Bulb 0");
        Assert.True(sw.ElapsedMilliseconds < 2000, $"Expected 240 BLE advertisements + ShowAllBluetooth toggle to complete quickly, took {sw.ElapsedMilliseconds} ms.");

        // Inspect DevicesPage.axaml visual tree: ListBox.discoveredRows with MaxHeight=200, owned ScrollViewer, VirtualizingStackPanel.
        var discoveredList = ui.Window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Classes.Contains("discoveredRows"));
        Assert.Equal(200, discoveredList.MaxHeight);
        Assert.NotNull(discoveredList.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault());
        Assert.IsType<VirtualizingStackPanel>(discoveredList.ItemsPanelRoot);

        // Virtualization check: materialized ListBoxItem count stays proportional to the 200px viewport, far below 220.
        var materialized = discoveredList.GetVisualDescendants().OfType<ListBoxItem>().Count();
        Assert.InRange(materialized, 1, 25);
        ui.Screenshot("lights-discovery-virtualized");
        AssertNoBindingErrors(ui);
    }

    private static IEnumerable<string> ButtonTexts(UiHarness ui) =>
        ui.Window.GetVisualDescendants().OfType<Button>()
            .Where(b => b.IsEffectivelyVisible && b.Content is string)
            .Select(b => (string)b.Content!);

    private static void AssertNoBindingErrors(UiHarness ui) =>
        Assert.True(ui.BindingErrors.Count == 0, "Binding errors:\n" + string.Join("\n", ui.BindingErrors.Distinct()));

    [AvaloniaFact]
    public async Task Govee_names_light_dismiss_surfaces_progress_and_error_in_banner_and_always_clears_api_key()
    {
        var config = new AppConfig
        {
            Devices =
            [
                new DeviceConfig { Name = "ihoment_H6008_E14F", Sku = "H6008", Transport = TransportKind.Ble, Address = "A4:C1:38:12:E1:4F" },
            ],
        };
        await using var ui = UiHarness.Create(config);
        var page = ui.Main.LightsPage;
        ui.ShowPage(AppPage.Lights);
        UiHarness.Pump();

        var goveeButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "GoveeNamesButton");
        var flyout = Assert.IsType<Flyout>(goveeButton.Flyout);

        // Opening the flyout focuses the API key box; dismissing without submitting clears the typed key.
        flyout.ShowAt(goveeButton);
        UiHarness.Pump();
        var flyoutContent = Assert.IsAssignableFrom<Control>(flyout.Content);
        var apiKeyBox = flyoutContent.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "GoveeApiKeyBox");
        Assert.True(apiKeyBox.IsFocused, "Opening the Govee names flyout should focus GoveeApiKeyBox.");

        page.ApiKey = "unsent-secret-key";
        flyout.Hide();
        UiHarness.Pump();
        Assert.False(page.ShowNameImport);
        Assert.Equal(string.Empty, page.ApiKey);

        // Reopen, start an in-flight request, then light-dismiss (hide) the flyout while fetching.
        var gate = new TaskCompletionSource<(HttpStatusCode, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        ui.Cloud.RespondAsync = (_, _) => gate.Task;

        flyout.ShowAt(goveeButton);
        UiHarness.Pump();
        page.ApiKey = "inflight-secret-key";
        var fetchTask = page.GetNamesCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => page.IsFetchingNames, Timeout));
        Assert.Equal("inflight-secret-key", page.ApiKey);
        Assert.False(page.HasNamesBanner);

        // Dismiss the flyout while the cloud request is still in flight; closing clears ApiKey immediately.
        flyout.Hide();
        UiHarness.Pump();

        Assert.False(flyout.IsOpen);
        Assert.False(page.ShowNameImport);
        Assert.Equal(string.Empty, page.ApiKey);
        Assert.True(page.HasNamesBanner);

        var banner = ui.Window.GetVisualDescendants().OfType<Border>()
            .Single(b => b.Classes.Contains("banner") && b.IsEffectivelyVisible);
        var bannerAccent = banner.GetVisualDescendants().OfType<Border>()
            .Single(b => b.Classes.Contains("bannerAccent"));
        var bannerText = banner.GetVisualDescendants().OfType<TextBlock>()
            .Single(t => t.Text == page.NamesStatus);
        var bannerProgress = banner.GetVisualDescendants().OfType<ProgressBar>().Single();
        var dismissButton = banner.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Dismiss"));
        var tryAgainButton = banner.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Try again"));

        Assert.Equal(page.NamesStatus, bannerText.Text);
        Assert.DoesNotContain("notice", banner.Classes);
        Assert.DoesNotContain("error", banner.Classes);
        Assert.DoesNotContain("error", bannerText.Classes);
        Assert.True(bannerAccent.IsEffectivelyVisible);
        Assert.True(bannerProgress.IsEffectivelyVisible);
        Assert.False(dismissButton.IsEffectivelyVisible);
        Assert.False(tryAgainButton.IsEffectivelyVisible);
        ui.Screenshot("lights-govee-banner-fetching");

        // Fail the in-flight request while the flyout is closed: error banner stays visible with Try again and Dismiss.
        gate.SetResult((HttpStatusCode.Unauthorized, ""));
        await fetchTask;
        UiHarness.Pump();

        Assert.Equal((GoveeCloudClient.DevicesUri, "inflight-secret-key"), Assert.Single(ui.Cloud.Requests));
        Assert.Equal(string.Empty, page.ApiKey);
        Assert.True(page.HasNamesError);
        Assert.True(page.HasNamesBanner);
        Assert.True(banner.IsEffectivelyVisible);
        Assert.Contains("banner", banner.Classes);
        Assert.Contains("error", banner.Classes);
        Assert.DoesNotContain("error", bannerText.Classes);
        Assert.True(bannerAccent.IsEffectivelyVisible);
        Assert.False(bannerProgress.IsEffectivelyVisible);
        Assert.True(dismissButton.IsEffectivelyVisible);
        Assert.True(tryAgainButton.IsEffectivelyVisible);
        ui.Screenshot("lights-govee-banner-error");

        // Clicking Try again reopens the flyout, hides the top banner, keeps the inline error, and focuses GoveeApiKeyBox.
        tryAgainButton.Command!.Execute(null);
        UiHarness.Pump();

        Assert.True(page.ShowNameImport);
        Assert.True(flyout.IsOpen);
        Assert.False(page.HasNamesBanner);
        Assert.False(banner.IsEffectivelyVisible);
        Assert.True(page.HasNamesError);
        Assert.True(apiKeyBox.IsFocused, "Clicking Try again should reopen the flyout and focus GoveeApiKeyBox.");
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Editing_segment_count_syncs_default_run_and_preserves_custom_runs()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var page = ui.Main.LightsPage;
        ui.ShowPage(AppPage.Lights);

        // A manually added light starts with 1 segment and a single full-screen run covering it.
        page.AddManuallyCommand.Execute(null);
        var manual = page.SelectedDevice!;
        Assert.Equal(1, manual.Model.SegmentCount);
        Assert.Equal(1, manual.Model.Runs.Single().Count);

        // Raising and lowering SegmentCount stretches and shrinks the default run so no segments stay dark.
        manual.SegmentCount = 15;
        Assert.Equal(15, manual.Model.SegmentCount);
        Assert.Equal(15, manual.Model.Runs.Single().Count);
        var raisedZones = LayoutBuilder.ResolveVisualZones(manual.Model);
        Assert.Equal(15, raisedZones.Length);
        Assert.All(raisedZones, z => Assert.NotNull(z));

        manual.SegmentCount = 8;
        Assert.Equal(8, manual.Model.SegmentCount);
        Assert.Equal(8, manual.Model.Runs.Single().Count);
        var loweredZones = LayoutBuilder.ResolveVisualZones(manual.Model);
        Assert.Equal(8, loweredZones.Length);
        Assert.All(loweredZones, z => Assert.NotNull(z));

        // ApplyModelDefaults uses the same helper to stretch a single full-coverage run.
        manual.Sku = "H6054";
        page.ApplyModelDefaultsCommand.Execute(null);
        Assert.Equal(12, manual.Model.SegmentCount);
        Assert.Equal(12, manual.Model.Runs.Single().Count);
        var defaultZones = LayoutBuilder.ResolveVisualZones(manual.Model);
        Assert.Equal(12, defaultZones.Length);
        Assert.All(defaultZones, z => Assert.NotNull(z));

        // A custom multi-run layout is preserved untouched when SegmentCount changes.
        var bars = ui.Main.Devices[0];
        Assert.Equal(2, bars.Model.Runs.Count);
        var firstRunCount = bars.Model.Runs[0].Count;
        var secondRunCount = bars.Model.Runs[1].Count;
        bars.SegmentCount = 16;
        Assert.Equal(16, bars.Model.SegmentCount);
        Assert.Equal(2, bars.Model.Runs.Count);
        Assert.Equal(firstRunCount, bars.Model.Runs[0].Count);
        Assert.Equal(secondRunCount, bars.Model.Runs[1].Count);

        // A single partial or offset run is also left untouched.
        manual.Model.Runs = [new SegmentRun { Start = 2, Count = 10, Edge = EdgePreset.Top }];
        manual.SegmentCount = 20;
        Assert.Equal(20, manual.Model.SegmentCount);
        Assert.Equal(2, manual.Model.Runs.Single().Start);
        Assert.Equal(10, manual.Model.Runs.Single().Count);

        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Overview_segment_input_reflects_protocol_limits_and_preserves_count_across_single_colour_toggles()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var page = ui.Main.LightsPage;
        var bars = ui.Main.Devices[0];
        page.SelectedDevice = bars;
        page.SelectedDetailTab = DevicesPageViewModel.OverviewTab;
        ui.ShowPage(AppPage.Lights);
        UiHarness.Pump();

        var segmentInput = ui.Window.GetVisualDescendants().OfType<NumericUpDown>()
            .Single(n => AutomationProperties.GetName(n) == "Number of segments");

        // LAN Razer: multi-segment up to GoveeRazer.MaxColors (255).
        Assert.True(bars.SupportsMultipleSegments);
        Assert.True(segmentInput.IsEnabled);
        Assert.Equal(GoveeRazer.MaxColors, segmentInput.Maximum);
        Assert.Equal(12, bars.Model.SegmentCount);
        Assert.Equal("Sends 12 colours, one per segment.", bars.ChannelSummary);

        // Switching to single-colour LAN mode disables the input without coercing Model.SegmentCount to 1.
        var raised = new List<string?>();
        bars.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        bars.IsSingleColourMode = true;
        UiHarness.Pump();

        Assert.Contains(nameof(DeviceViewModel.SupportsMultipleSegments), raised);
        Assert.Contains(nameof(DeviceViewModel.MaxSegmentCount), raised);
        Assert.False(bars.SupportsMultipleSegments);
        Assert.False(segmentInput.IsEnabled);
        Assert.Equal(GoveeRazer.MaxColors, segmentInput.Maximum);
        Assert.Equal(12, bars.Model.SegmentCount);
        Assert.Contains("1 segment", bars.ChannelSummary, StringComparison.Ordinal);
        ui.Screenshot("lights-overview-single-colour");

        // Switching back to DreamView streaming re-enables editing and keeps the saved 12 segments.
        bars.IsDreamViewMode = true;
        UiHarness.Pump();
        Assert.True(bars.SupportsMultipleSegments);
        Assert.True(segmentInput.IsEnabled);
        Assert.Equal(GoveeRazer.MaxColors, segmentInput.Maximum);
        Assert.Equal(12, bars.Model.SegmentCount);

        // LAN PtRealSegments caps at GoveeBle.MaxMaskSegments (32) and clamps edits to that limit.
        bars.LanMode = Choices.Find(Choices.LanModes, LanStreamMode.PtRealSegments);
        UiHarness.Pump();
        Assert.True(bars.SupportsMultipleSegments);
        Assert.True(segmentInput.IsEnabled);
        Assert.Equal(GoveeBle.MaxMaskSegments, segmentInput.Maximum);
        bars.SegmentCount = 50;
        Assert.Equal(GoveeBle.MaxMaskSegments, bars.Model.SegmentCount);

        // BLE Segments also caps at 32; a pre-existing higher SegmentCount reports the protocol cap in ChannelSummary.
        raised.Clear();
        bars.Transport = Choices.Find(Choices.Transports, TransportKind.Ble);
        bars.BleMode = Choices.Find(Choices.BleModes, BleStreamMode.Segments);
        UiHarness.Pump();
        Assert.Contains(nameof(DeviceViewModel.MaxSegmentCount), raised);
        Assert.True(segmentInput.IsEnabled);
        Assert.Equal(GoveeBle.MaxMaskSegments, segmentInput.Maximum);

        var cappedConfig = new DeviceConfig
        {
            Name = "Capped strip",
            Transport = TransportKind.Ble,
            BleMode = BleStreamMode.Segments,
            SegmentCount = 132,
        };
        var cappedVm = new DeviceViewModel(cappedConfig, _ => { });
        Assert.Equal(GoveeBle.MaxMaskSegments, cappedVm.MaxSegmentCount);
        Assert.Contains($"{GoveeBle.MaxMaskSegments} segments", cappedVm.ChannelSummary, StringComparison.Ordinal);

        // Switching BLE to single-colour disables the input and retains the saved count across toggling back.
        bars.SegmentCount = 15;
        UiHarness.Pump();
        bars.BleMode = Choices.Find(Choices.BleModes, BleStreamMode.SingleColor);
        UiHarness.Pump();
        Assert.False(bars.SupportsMultipleSegments);
        Assert.False(segmentInput.IsEnabled);
        Assert.Equal(GoveeRazer.MaxColors, segmentInput.Maximum);
        Assert.Equal(15, bars.Model.SegmentCount);
        Assert.Contains("1 segment", bars.ChannelSummary, StringComparison.Ordinal);

        bars.BleMode = Choices.Find(Choices.BleModes, BleStreamMode.Segments);
        UiHarness.Pump();
        Assert.True(segmentInput.IsEnabled);
        Assert.Equal(15, bars.Model.SegmentCount);

        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Empty_state_card_has_inline_actions_hides_during_discovery_and_scopes_select_prompt()
    {
        await using var ui = UiHarness.Create(new AppConfig());
        var page = ui.Main.LightsPage;
        ui.ShowPage(AppPage.Lights);

        Assert.True(page.HasNoDevices);
        Assert.True(page.ShowEmptyState);
        Assert.False(page.ShowSelectPrompt);

        var texts = ui.VisibleTexts().ToList();
        Assert.Contains("Add your first light", texts);
        Assert.DoesNotContain("Select a light", texts);
        Assert.DoesNotContain(texts, t => t.StartsWith("No lights yet. Use Find lights", StringComparison.Ordinal));

        // The centered empty-state card exposes working Find lights and Add by address buttons.
        var emptyCard = ui.Window.GetVisualDescendants().OfType<Border>()
            .Single(b => b.Classes.Contains("card") && b.IsEffectivelyVisible
                && b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Add your first light"));
        var findButton = emptyCard.GetVisualDescendants().OfType<Button>()
            .Single(b => b.Command == page.FindLightsCommand);
        var addButton = emptyCard.GetVisualDescendants().OfType<Button>()
            .Single(b => b.Command == page.AddManuallyCommand);
        Assert.True(findButton.IsEffectivelyVisible);
        Assert.True(addButton.IsEffectivelyVisible);

        // Opening discovery hides the empty-state card so the discovery card stays focused.
        var search = page.FindLightsCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.True(page.ShowDiscovery);
        Assert.False(page.ShowEmptyState);
        Assert.False(emptyCard.IsEffectivelyVisible);
        Assert.DoesNotContain("Add your first light", ui.VisibleTexts());
        Assert.DoesNotContain("Select a light", ui.VisibleTexts());

        page.CloseDiscoveryCommand.Execute(null);
        await search;
        UiHarness.Pump();
        Assert.True(page.ShowEmptyState);
        Assert.True(emptyCard.IsEffectivelyVisible);

        // Clicking Add by address from the empty-state card adds a light and exits the empty state.
        addButton.Command!.Execute(null);
        UiHarness.Pump();
        Assert.True(page.HasDevices);
        Assert.False(page.ShowEmptyState);
        Assert.False(page.ShowSelectPrompt);
        Assert.NotNull(page.SelectedDevice);
        Assert.DoesNotContain("Add your first light", ui.VisibleTexts());

        // When lights exist but none is selected, the right pane shows "Select a light".
        page.SelectedDevice = null;
        UiHarness.Pump();
        Assert.True(page.ShowSelectPrompt);
        Assert.Contains("Select a light", ui.VisibleTexts());
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Overview_layout_links_show_arrow_cues_and_test_buttons_track_active_pattern()
    {
        var config = UiTests.DemoConfig();
        config.Devices[0].RazerStartDelayMs = 0;
        await using var ui = UiHarness.Create(config);
        var page = ui.Main.LightsPage;
        var bars = ui.Main.Devices[0];
        var tv = ui.Main.Devices[1];
        page.SelectedDevice = bars;
        page.SelectedDetailTab = DevicesPageViewModel.OverviewTab;
        ui.ShowPage(AppPage.Lights);

        // Both Layout navigation actions use the link style with an arrow icon cue.
        var mapButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Command == page.EditLayoutCommand);
        var calibrateButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Command == page.CalibrateSegmentsCommand);
        Assert.Contains("link", mapButton.Classes);
        Assert.Contains("link", calibrateButton.Classes);
        Assert.Single(mapButton.GetVisualDescendants().OfType<PathIcon>());
        Assert.Single(calibrateButton.GetVisualDescendants().OfType<PathIcon>());

        var redButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.CommandParameter, "Red"));
        var greenButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.CommandParameter, "Green"));
        var blueButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.CommandParameter, "Blue"));
        var whiteButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.CommandParameter, "White"));
        var rainbowButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.CommandParameter, "Rainbow"));
        var walkButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.CommandParameter, "SegmentWalk"));
        var stopButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.CommandParameter, "Off"));
        var blinkButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Command == page.IdentifyCommand);

        // Idle: nothing highlighted and Stop test is disabled.
        Assert.False(page.IsSelectedDeviceTesting);
        Assert.False(stopButton.IsEnabled);
        Assert.DoesNotContain("selected", redButton.Classes);
        Assert.DoesNotContain("selected", rainbowButton.Classes);
        Assert.DoesNotContain("selected", walkButton.Classes);
        Assert.DoesNotContain("selected", blinkButton.Classes);

        // Running each swatch/pattern highlights only that button and enables Stop test.
        foreach (var (param, active) in new (string, Button)[]
        {
            ("Red", redButton),
            ("Green", greenButton),
            ("Blue", blueButton),
            ("White", whiteButton),
            ("Rainbow", rainbowButton),
            ("SegmentWalk", walkButton),
        })
        {
            await page.TestCommand.ExecuteAsync(param);
            UiHarness.Pump();
            Assert.True(page.IsSelectedDeviceTesting);
            Assert.True(stopButton.IsEnabled);
            Assert.Contains("selected", active.Classes);
            foreach (var other in new[] { redButton, greenButton, blueButton, whiteButton, rainbowButton, walkButton, blinkButton }.Where(b => b != active))
            {
                Assert.DoesNotContain("selected", other.Classes);
            }
        }

        // Switching to a non-testing light clears the highlight and disables Stop test.
        page.SelectedDevice = tv;
        UiHarness.Pump();
        var tvStopButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.CommandParameter, "Off"));
        var tvWalkButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.CommandParameter, "SegmentWalk"));
        Assert.False(page.IsSelectedDeviceTesting);
        Assert.False(tvStopButton.IsEnabled);
        Assert.DoesNotContain("selected", tvWalkButton.Classes);

        // Switching back restores the highlight and Stop test, and clicking Stop test clears both.
        page.SelectedDevice = bars;
        UiHarness.Pump();
        var barsStopButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.CommandParameter, "Off"));
        var barsWalkButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.CommandParameter, "SegmentWalk"));
        Assert.True(page.IsSelectedDeviceTesting);
        Assert.True(barsStopButton.IsEnabled);
        Assert.Contains("selected", barsWalkButton.Classes);

        await page.TestCommand.ExecuteAsync("Off");
        UiHarness.Pump();
        Assert.False(page.IsSelectedDeviceTesting);
        Assert.False(barsStopButton.IsEnabled);
        Assert.DoesNotContain("selected", barsWalkButton.Classes);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Remove_light_requires_inline_confirmation_and_cancels_on_cancel_device_or_tab_switch()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var page = ui.Main.LightsPage;
        ui.ShowPage(AppPage.Lights);
        var bars = ui.Main.Devices[0];
        page.SelectedDevice = bars;
        page.SelectedDetailTab = DevicesPageViewModel.ConnectionTab;
        UiHarness.Pump();

        Assert.False(page.IsConfirmingRemove);
        Assert.False(ui.Main.IsSavePending);
        var initialCount = ui.Main.Devices.Count;

        // First click opens inline confirmation without deleting or triggering ConfigChanged.
        var removeButton = ui.Window.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && b.Command == page.RequestRemoveSelectedCommand);
        removeButton.Command!.Execute(null);
        UiHarness.Pump();

        Assert.True(page.IsConfirmingRemove);
        Assert.Equal(initialCount, ui.Main.Devices.Count);
        Assert.False(ui.Main.IsSavePending);
        Assert.False(removeButton.IsEffectivelyVisible);

        var confirmButton = ui.Window.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && b.Command == page.ConfirmRemoveSelectedCommand);
        var cancelButton = ui.Window.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && b.Command == page.CancelRemoveSelectedCommand);
        Assert.Contains("danger", confirmButton.Classes);
        Assert.Contains(bars.Title, page.RemoveConfirmMessage);
        Assert.Contains(page.RemoveConfirmMessage, ui.VisibleTexts());
        ScrollDetailToEnd(ui);
        ui.Screenshot("lights-remove-confirm");

        // Cancel closes the inline confirmation with no changes.
        cancelButton.Command!.Execute(null);
        UiHarness.Pump();
        Assert.False(page.IsConfirmingRemove);
        Assert.Equal(initialCount, ui.Main.Devices.Count);
        Assert.False(ui.Main.IsSavePending);
        Assert.True(removeButton.IsEffectivelyVisible);

        // Switching to another light cancels an open confirmation.
        page.RequestRemoveSelectedCommand.Execute(null);
        Assert.True(page.IsConfirmingRemove);
        page.SelectedDevice = ui.Main.Devices[1];
        UiHarness.Pump();
        Assert.False(page.IsConfirmingRemove);

        // Switching to another detail tab cancels an open confirmation.
        page.RequestRemoveSelectedCommand.Execute(null);
        Assert.True(page.IsConfirmingRemove);
        page.SelectedDetailTab = DevicesPageViewModel.OverviewTab;
        UiHarness.Pump();
        Assert.False(page.IsConfirmingRemove);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Confirmed_remove_shows_undo_banner_and_restores_index_layout_and_colour_calibration()
    {
        var config = UiTests.DemoConfig();
        var tvConfig = config.Devices[1];
        tvConfig.SegmentCount = 6;
        tvConfig.Runs =
        [
            new Core.Layout.SegmentRun { Edge = Core.Layout.EdgePreset.Left, Count = 2, Depth = 0.2 },
            new Core.Layout.SegmentRun { Edge = Core.Layout.EdgePreset.Top, Count = 4, Depth = 0.25, Reverse = true },
        ];
        tvConfig.Groups = [new Core.Layout.SegmentGroup { Start = 0, Count = 2, Members = [0, 3] }];
        tvConfig.Calibration = new Core.Layout.SegmentCalibration
        {
            Orientation = Core.Layout.DeviceOrientation.Rotated90,
            FlipHorizontal = true,
            Reversed = true,
        };
        tvConfig.SegmentRegions =
        [
            new Core.Layout.SegmentRegionMapping
            {
                SegmentIndex = 0,
                Area = new Core.Layout.RectN(0.1, 0.2, 0.3, 0.4),
            },
        ];
        tvConfig.Brightness = 0.72;
        tvConfig.RedGain = 0.91;
        tvConfig.GreenGain = 0.85;
        tvConfig.BlueGain = 0.79;
        tvConfig.ColorTemperatureK = 5200;
        tvConfig.Gamma = 1.35f;
        tvConfig.RelativeBrightness = 0.45f;
        var expectedColorAdjust = tvConfig.ColorAdjust;

        await using var ui = UiHarness.Create(config);
        var page = ui.Main.LightsPage;
        ui.ShowPage(AppPage.Lights);
        page.SelectedDevice = ui.Main.Devices[1];
        page.SelectedDetailTab = DevicesPageViewModel.ConnectionTab;
        UiHarness.Pump();

        // Confirm removal of the middle device (index 1).
        page.RequestRemoveSelectedCommand.Execute(null);
        await page.ConfirmRemoveSelectedCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.Equal(2, ui.Main.Devices.Count);
        Assert.True(page.HasRemovedDeviceUndo);
        Assert.Contains(tvConfig.Name, page.RemovedDeviceBannerText);
        Assert.Contains(page.RemovedDeviceBannerText, ui.VisibleTexts());
        var undoButton = ui.Window.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && b.Command == page.UndoRemoveCommand);
        var dismissButton = ui.Window.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && b.Command == page.DismissUndoCommand);
        Assert.True(undoButton.IsEffectivelyVisible);
        Assert.True(dismissButton.IsEffectivelyVisible);
        ui.Screenshot("lights-remove-undo");

        // Click Undo: restores light at index 1 with identical Runs, calibration, and ColorAdjust, and queues save.
        undoButton.Command!.Execute(null);
        UiHarness.Pump();

        Assert.False(page.HasRemovedDeviceUndo);
        Assert.Equal(3, ui.Main.Devices.Count);
        Assert.Equal(3, ui.Host.Config.Devices.Count);
        Assert.Same(ui.Main.Devices[1], page.SelectedDevice);
        var restored = ui.Host.Config.Devices[1];
        Assert.Equal(tvConfig.Id, restored.Id);
        Assert.Equal(tvConfig.Name, restored.Name);
        Assert.Equal(tvConfig.SegmentCount, restored.SegmentCount);
        Assert.Equal(2, restored.Runs.Count);
        Assert.Equal(Core.Layout.EdgePreset.Left, restored.Runs[0].Edge);
        Assert.Equal(2, restored.Runs[0].Count);
        Assert.Equal(Core.Layout.EdgePreset.Top, restored.Runs[1].Edge);
        Assert.True(restored.Runs[1].Reverse);
        Assert.Single(restored.Groups);
        Assert.Equal([0, 3], restored.Groups[0].Members);
        Assert.Equal(Core.Layout.DeviceOrientation.Rotated90, restored.Calibration.Orientation);
        Assert.True(restored.Calibration.FlipHorizontal);
        Assert.True(restored.Calibration.Reversed);
        Assert.Single(restored.SegmentRegions);
        Assert.Equal(0.1, restored.SegmentRegions[0].Area.X);
        Assert.Equal(expectedColorAdjust, restored.ColorAdjust);
        Assert.True(ui.Main.IsSavePending);

        // Removing the last remaining light keeps the undo banner visible in HasNoDevices state, and Undo restores it.
        while (ui.Main.Devices.Count > 1)
        {
            page.SelectedDevice = ui.Main.Devices[0];
            await page.ConfirmRemoveSelectedCommand.ExecuteAsync(null);
        }

        var lastTitle = ui.Main.Devices[0].Title;
        page.SelectedDevice = ui.Main.Devices[0];
        await page.ConfirmRemoveSelectedCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.True(page.HasNoDevices);
        Assert.True(page.HasRemovedDeviceUndo);
        Assert.Contains(lastTitle, page.RemovedDeviceBannerText);
        Assert.Contains(page.RemovedDeviceBannerText, ui.VisibleTexts());
        ui.Screenshot("lights-remove-undo-empty");

        page.UndoRemoveCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(page.HasNoDevices);
        Assert.Single(ui.Main.Devices);
        Assert.Equal(lastTitle, ui.Main.Devices[0].Title);

        // Manual Dismiss hides the banner immediately.
        await page.ConfirmRemoveSelectedCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.True(page.HasRemovedDeviceUndo);
        page.DismissUndoCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(page.HasRemovedDeviceUndo);

        // Auto-dismiss timer hides the banner automatically.
        page.AddManuallyCommand.Execute(null);
        page.SetUndoTimeoutForTesting(TimeSpan.FromMilliseconds(80));
        await page.ConfirmRemoveSelectedCommand.ExecuteAsync(null);
        Assert.True(page.HasRemovedDeviceUndo);
        Assert.True(await UiHarness.WaitUntilAsync(() => !page.HasRemovedDeviceUndo, Timeout),
            "Undo banner should auto-dismiss when its timer expires.");
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Connection_tab_collapses_bluetooth_options_and_uses_plain_language_copy()
    {
        // Choices.BleModes has no raw protocol opcodes and preserves all enum values.
        Assert.All(Choices.BleModes, c =>
        {
            Assert.DoesNotContain("command 0D", c.Label, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("command 02", c.Label, StringComparison.OrdinalIgnoreCase);
        });
        Assert.Equal(
            Enum.GetValues<BleStreamMode>().OrderBy(v => v),
            Choices.BleModes.Select(c => c.Value).OrderBy(v => v));

        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var page = ui.Main.LightsPage;
        ui.ShowPage(AppPage.Lights);
        page.SelectedDetailTab = DevicesPageViewModel.ConnectionTab;

        // Wi-Fi light: no packet/firmware/interpolate jargon; Start delay (ms) has helper text.
        page.SelectedDevice = ui.Main.Devices[0];
        UiHarness.Pump();
        var wifiTexts = ui.VisibleTexts().ToList();
        Assert.DoesNotContain(wifiTexts, t => t.Contains("packet", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(wifiTexts, t => t.Contains("firmware", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(wifiTexts, t => t.Contains("interpolate", StringComparison.OrdinalIgnoreCase));

        var blendCheck = ui.Window.GetVisualDescendants().OfType<CheckBox>()
            .Single(c => c.IsEffectivelyVisible && Equals(c.Content, "Blend smoothly between segments"));
        var blendTip = Assert.IsType<string>(ToolTip.GetTip(blendCheck));
        Assert.DoesNotContain("firmware", blendTip, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("interpolate", blendTip, StringComparison.OrdinalIgnoreCase);

        var moreWifi = ui.Window.GetVisualDescendants().OfType<Expander>()
            .Single(e => Equals(e.Header, "More Wi-Fi options"));
        Assert.False(moreWifi.IsExpanded);
        moreWifi.IsExpanded = true;
        UiHarness.Pump();
        var expandedWifiTexts = ui.VisibleTexts().ToList();
        Assert.Contains("Start delay (ms)", expandedWifiTexts);
        Assert.Contains(expandedWifiTexts, t => t.Contains("Wait time after starting streaming", StringComparison.Ordinal));
        Assert.Contains(expandedWifiTexts, t => t.Contains("Maximum colour frames per second", StringComparison.Ordinal));
        ScrollDetailToEnd(ui);
        ui.Screenshot("lights-connection-wifi-expanded");

        // Bluetooth light: Encryption and Bluetooth messages per second are collapsed inside More Bluetooth options.
        page.SelectedDevice = ui.Main.Devices[1];
        UiHarness.Pump();
        var moreBle = ui.Window.GetVisualDescendants().OfType<Expander>()
            .Single(e => Equals(e.Header, "More Bluetooth options"));
        Assert.False(moreBle.IsExpanded);

        var collapsedBleTexts = ui.VisibleTexts().ToList();
        Assert.Contains("Bluetooth mode", collapsedBleTexts);
        Assert.Contains("More Bluetooth options", collapsedBleTexts);
        Assert.DoesNotContain("Encryption", collapsedBleTexts);
        Assert.DoesNotContain("Bluetooth messages per second", collapsedBleTexts);
        ui.Screenshot("lights-connection-ble-collapsed");

        moreBle.IsExpanded = true;
        UiHarness.Pump();
        var expandedBleTexts = ui.VisibleTexts().ToList();
        Assert.Contains("Encryption", expandedBleTexts);
        Assert.Contains("Bluetooth messages per second", expandedBleTexts);
        Assert.Contains(expandedBleTexts, t => t.Contains("individual Bluetooth messages", StringComparison.Ordinal));
        Assert.Contains(expandedBleTexts, t => t.Contains("Maximum colour frames per second", StringComparison.Ordinal));
        ScrollDetailToEnd(ui);
        ui.Screenshot("lights-connection-ble-expanded");
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Lights_page_power_off_button_and_room_power_off_send_hardware_power_off_without_changing_TurnOffCommand()
    {
        var config = UiTests.DemoConfig();
        config.Devices[0].Room = "Desk";
        config.Devices[1].Room = "Desk";
        await using var ui = UiHarness.Create(config);
        ui.ShowPage(AppPage.Lights);
        UiHarness.Pump();

        var lanDevice = ui.Main.Devices[0];
        ui.Main.LightsPage.SelectedDevice = lanDevice;
        UiHarness.Pump();

        // Detail header exposes a distinct "Power off" button bound to DeviceViewModel.PowerOffCommand.
        var powerOffButton = ui.Window.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Power off");
        Assert.Same(lanDevice.PowerOffCommand, powerOffButton.Command);
        Assert.Equal($"Power off {lanDevice.Title}", ToolTip.GetTip(powerOffButton));

        // Start sync, then stop via MainViewModel.TurnOffCommand -> must NOT send hardware power-off.
        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && !ui.Light.RazerFrames.IsEmpty, Timeout));

        await ui.Main.TurnOffCommand.ExecuteAsync(null);
        Assert.False(ui.Main.IsSyncing);
        Assert.DoesNotContain(false, ui.Light.TurnValues);

        // Start sync again and invoke room power-off -> disables Desk lights and sends LAN + BLE hardware power-off.
        var framesBefore = ui.Light.RazerFrames.Count;
        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && ui.Light.RazerFrames.Count > framesBefore, Timeout));

        var deskGroup = ui.Main.RoomGroups.Single(g => g.Name == "Desk");
        await deskGroup.PowerOffRoomCommand.ExecuteAsync(null);
        // Session power-off marks Desk lights powered off for this session without mutating persisted Enabled.
        Assert.True(ui.Main.Devices[0].Enabled);
        Assert.True(ui.Main.Devices[1].Enabled);
        Assert.True(ui.Main.Devices[0].IsSessionPoweredOff);
        Assert.True(ui.Main.Devices[1].IsSessionPoweredOff);
        Assert.True(ui.Main.Devices[2].Enabled);
        Assert.False(ui.Main.Devices[2].IsSessionPoweredOff);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.TurnValues.Contains(false), Timeout));
        Assert.True(await UiHarness.WaitUntilAsync(
            () => ui.Bluetooth.Frames.Any(f => f.SequenceEqual(GoveeBle.Power(false))),
            Timeout));
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Power_off_light_stops_active_tests_and_calibrations_on_target_and_preserves_unrelated_test()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var lanDevice = ui.Main.Devices[0];
        var bleDevice = ui.Main.Devices[1];

        int LanPowerOffCount() => ui.Light.TurnValues.Count(v => !v);
        int BlePowerOffCount() => ui.Bluetooth.Frames.Count(f => f.SequenceEqual(GoveeBle.Power(false)));

        // Start standalone LAN test pattern; powering off an unrelated BLE light leaves the LAN test running.
        await ui.Main.RunTestAsync(lanDevice, TestPattern.Rainbow);
        Assert.True(await UiHarness.WaitUntilAsync(() => !ui.Light.RazerFrames.IsEmpty, Timeout));
        Assert.Equal(lanDevice.Id, ui.Host.Tests.DeviceId);

        var bleOffBefore = BlePowerOffCount();
        await ui.Main.PowerOffLightAsync(bleDevice);
        Assert.Same(lanDevice, ui.Main.TestingDevice);
        Assert.Equal(lanDevice.Id, ui.Host.Tests.DeviceId);
        Assert.NotNull(ui.Host.Tests.Output);
        Assert.True(await UiHarness.WaitUntilAsync(() => BlePowerOffCount() > bleOffBefore, Timeout));

        // Powering off the LAN light tears down its standalone test before sending LAN power-off.
        var lanOffBefore = LanPowerOffCount();
        await ui.Main.PowerOffLightAsync(lanDevice);
        Assert.Null(ui.Main.TestingDevice);
        Assert.Null(ui.Host.Tests.Output);
        Assert.True(await UiHarness.WaitUntilAsync(() => LanPowerOffCount() > lanOffBefore, Timeout));

        // Standalone BLE test pattern is torn down before BLE power-off.
        var bleWritesBefore = ui.Bluetooth.Writes;
        await ui.Main.RunTestAsync(bleDevice, TestPattern.Red);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Bluetooth.Writes > bleWritesBefore, Timeout));
        Assert.Equal(bleDevice.Id, ui.Host.Tests.DeviceId);

        bleOffBefore = BlePowerOffCount();
        await ui.Main.PowerOffLightAsync(bleDevice);
        Assert.Null(ui.Main.TestingDevice);
        Assert.Null(ui.Host.Tests.Output);
        Assert.True(await UiHarness.WaitUntilAsync(() => BlePowerOffCount() > bleOffBefore, Timeout));

        // Segment finder on LAN light is closed and stopped before LAN power-off.
        ui.ShowPage(AppPage.Lights);
        ui.Main.LightsPage.SelectedDevice = lanDevice;
        UiHarness.Pump();
        await ui.Main.LightsPage.FindSegmentCountCommand.ExecuteAsync(null);
        Assert.NotNull(ui.Main.LightsPage.SegmentFinder);
        Assert.Equal(lanDevice.Id, ui.Host.Tests.DeviceId);

        lanOffBefore = LanPowerOffCount();
        await ui.Main.PowerOffLightAsync(lanDevice);
        Assert.Null(ui.Main.LightsPage.SegmentFinder);
        Assert.Null(ui.Main.TestingDevice);
        Assert.Null(ui.Host.Tests.Output);
        Assert.True(await UiHarness.WaitUntilAsync(() => LanPowerOffCount() > lanOffBefore, Timeout));

        // Segment calibration on LAN light is cancelled and stopped before LAN power-off.
        ui.ShowPage(AppPage.Layout);
        ui.Main.LayoutPage.SelectedDevice = lanDevice;
        UiHarness.Pump();
        await ui.Main.LayoutPage.StartSegmentCalibrationCommand.ExecuteAsync(null);
        Assert.NotNull(ui.Main.LayoutPage.SegmentCalibration);
        Assert.Equal(lanDevice.Id, ui.Host.Tests.DeviceId);

        lanOffBefore = LanPowerOffCount();
        await ui.Main.PowerOffLightAsync(lanDevice);
        Assert.Null(ui.Main.LayoutPage.SegmentCalibration);
        Assert.Null(ui.Main.TestingDevice);
        Assert.Null(ui.Host.Tests.Output);
        Assert.True(await UiHarness.WaitUntilAsync(() => LanPowerOffCount() > lanOffBefore, Timeout));

        // Guided calibration on BLE light is closed and disposed before BLE power-off.
        ui.ShowPage(AppPage.Lights);
        ui.Main.LightsPage.SelectedDevice = bleDevice;
        UiHarness.Pump();
        bleWritesBefore = ui.Bluetooth.Writes;
        await ui.Main.LightsPage.StartCalibrationCommand.ExecuteAsync(null);
        Assert.NotNull(ui.Main.LightsPage.Calibration);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Bluetooth.Writes > bleWritesBefore, Timeout));

        bleOffBefore = BlePowerOffCount();
        await ui.Main.PowerOffLightAsync(bleDevice);
        Assert.Null(ui.Main.LightsPage.Calibration);
        Assert.Null(ui.Host.Tests.Output);
        Assert.True(await UiHarness.WaitUntilAsync(() => BlePowerOffCount() > bleOffBefore, Timeout));
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Power_off_room_stops_active_tests_and_calibrations_in_room_and_preserves_other_room_test()
    {
        var config = UiTests.DemoConfig();
        config.Devices[0].Room = "Desk";
        config.Devices[1].Room = "Desk";
        config.Devices[2].Room = "Bedroom";

        await using var ui = UiHarness.Create(config);
        var deskLan = ui.Main.Devices[0];
        var deskBle = ui.Main.Devices[1];

        int LanPowerOffCount() => ui.Light.TurnValues.Count(v => !v);
        int BlePowerOffCount() => ui.Bluetooth.Frames.Count(f => f.SequenceEqual(GoveeBle.Power(false)));

        // Active test on a Desk light stays running when Bedroom is powered off.
        await ui.Main.RunTestAsync(deskLan, TestPattern.Rainbow);
        Assert.True(await UiHarness.WaitUntilAsync(() => !ui.Light.RazerFrames.IsEmpty, Timeout));
        Assert.Equal(deskLan.Id, ui.Host.Tests.DeviceId);

        var bleOffBefore = BlePowerOffCount();
        await ui.Main.PowerOffRoomAsync("Bedroom");
        Assert.Same(deskLan, ui.Main.TestingDevice);
        Assert.Equal(deskLan.Id, ui.Host.Tests.DeviceId);
        Assert.True(await UiHarness.WaitUntilAsync(() => BlePowerOffCount() > bleOffBefore, Timeout));

        // Powering off Desk stops the Desk test and sends hardware power-off to Desk LAN and BLE lights.
        var lanOffBefore = LanPowerOffCount();
        bleOffBefore = BlePowerOffCount();
        await ui.Main.PowerOffRoomAsync("Desk");
        Assert.Null(ui.Main.TestingDevice);
        Assert.Null(ui.Host.Tests.Output);
        Assert.True(await UiHarness.WaitUntilAsync(() => LanPowerOffCount() > lanOffBefore, Timeout));
        Assert.True(await UiHarness.WaitUntilAsync(() => BlePowerOffCount() > bleOffBefore, Timeout));

        // Guided calibration on a Desk BLE light is torn down when Desk is powered off.
        ui.ShowPage(AppPage.Lights);
        ui.Main.LightsPage.SelectedDevice = deskBle;
        UiHarness.Pump();
        var bleWritesBefore = ui.Bluetooth.Writes;
        await ui.Main.LightsPage.StartCalibrationCommand.ExecuteAsync(null);
        Assert.NotNull(ui.Main.LightsPage.Calibration);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Bluetooth.Writes > bleWritesBefore, Timeout));

        lanOffBefore = LanPowerOffCount();
        bleOffBefore = BlePowerOffCount();
        await ui.Main.PowerOffRoomAsync("Desk");
        Assert.Null(ui.Main.LightsPage.Calibration);
        Assert.Null(ui.Host.Tests.Output);
        Assert.True(await UiHarness.WaitUntilAsync(() => LanPowerOffCount() > lanOffBefore, Timeout));
        Assert.True(await UiHarness.WaitUntilAsync(() => BlePowerOffCount() > bleOffBefore, Timeout));
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task AddManually_and_AddDiscovered_clear_non_matching_filter_and_show_dismissible_notice()
    {
        var config = UiTests.DemoConfig();
        config.Devices[0].Room = "Desk";
        config.Devices[1].Room = "Desk";
        config.Devices[2].Room = "Bedroom";

        await using var ui = UiHarness.Create(config);
        var page = ui.Main.LightsPage;
        ui.ShowPage(AppPage.Lights);

        // 1. AddManually while a non-matching filter is active (room-grouped list).
        page.SearchQuery = "Bedroom";
        UiHarness.Pump();
        Assert.True(page.HasSearchQuery);
        Assert.False(page.HasFilterClearedNotice);

        page.AddManuallyCommand.Execute(null);
        UiHarness.Pump();

        Assert.False(page.HasSearchQuery);
        Assert.Equal(string.Empty, page.SearchQuery);
        Assert.True(page.HasFilterClearedNotice);
        Assert.Contains("Bedroom", page.FilterClearedNoticeText, StringComparison.Ordinal);
        Assert.NotNull(page.SelectedDevice);
        var manualLight = page.SelectedDevice!;
        Assert.Equal("Light 4", manualLight.Name);
        Assert.Equal(DevicesPageViewModel.ConnectionTab, page.SelectedDetailTab);
        Assert.Contains(page.FilteredRoomGroups.SelectMany(g => g.Devices), d => ReferenceEquals(d, manualLight));

        // Another projection refresh keeps the newly added light visible and selected.
        page.RefreshProjection();
        UiHarness.Pump();
        Assert.Same(manualLight, page.SelectedDevice);
        Assert.Contains(page.FilteredRoomGroups.SelectMany(g => g.Devices), d => ReferenceEquals(d, manualLight));

        ui.Screenshot("lights-filter-cleared-notice");

        // Dismiss button clears the notice.
        page.DismissFilterClearedNoticeCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(page.HasFilterClearedNotice);

        // 2. AddDiscovered while a non-matching filter is active (flat list after clearing rooms).
        foreach (var d in ui.Main.Devices)
        {
            d.Room = string.Empty;
        }

        page.SearchQuery = "Bedroom";
        UiHarness.Pump();

        var found = new DiscoveredDeviceViewModel(
            TransportKind.Lan,
            "192.168.1.99",
            d => page.AddDiscoveredCommand.Execute(d))
        {
            DeviceId = "dev-lan-99",
            Sku = "H6056",
            Name = "Desk Bars New",
        };
        page.AddDiscoveredCommand.Execute(found);
        UiHarness.Pump();

        Assert.False(page.HasSearchQuery);
        Assert.True(page.HasFilterClearedNotice);
        Assert.Contains("Bedroom", page.FilterClearedNoticeText, StringComparison.Ordinal);
        Assert.NotNull(page.SelectedDevice);
        var discoveredLight = page.SelectedDevice!;
        Assert.Equal("192.168.1.99", discoveredLight.Address);
        Assert.Equal("192.168.1.99", discoveredLight.Model.LanAddress);
        Assert.Contains(page.FilteredDevices, d => ReferenceEquals(d, discoveredLight));

        page.RefreshProjection();
        UiHarness.Pump();
        Assert.Same(discoveredLight, page.SelectedDevice);

        // Entering a new search query automatically clears the notice.
        page.SearchQuery = "Light";
        UiHarness.Pump();
        Assert.False(page.HasFilterClearedNotice);

        // 3. Adding a light that already matches SearchQuery keeps SearchQuery intact and shows no notice.
        page.AddManuallyCommand.Execute(null);
        UiHarness.Pump();
        Assert.Equal("Light", page.SearchQuery);
        Assert.True(page.HasSearchQuery);
        Assert.False(page.HasFilterClearedNotice);
        Assert.NotNull(page.SelectedDevice);
        Assert.Contains(page.FilteredDevices, d => ReferenceEquals(d, page.SelectedDevice));

        var matchingDiscovered = new DiscoveredDeviceViewModel(
            TransportKind.Ble,
            "A4:C1:38:00:11:22",
            d => page.AddDiscoveredCommand.Execute(d))
        {
            Sku = "H6008",
            GoveeName = "Light Strip Matching",
            Rssi = -55,
        };
        page.AddDiscoveredCommand.Execute(matchingDiscovered);
        UiHarness.Pump();
        Assert.Equal("Light", page.SearchQuery);
        Assert.False(page.HasFilterClearedNotice);
        Assert.Equal("A4:C1:38:00:11:22", page.SelectedDevice!.Model.BleAddress);
        Assert.Contains(page.FilteredDevices, d => ReferenceEquals(d, page.SelectedDevice));
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task OpenLight_clears_conflicting_filter_with_notice_and_keeps_matching_filter()
    {
        var config = UiTests.DemoConfig();
        config.Devices[0].Room = "Desk";
        config.Devices[1].Room = "Desk";
        config.Devices[2].Room = "Bedroom";

        await using var ui = UiHarness.Create(config);
        var page = ui.Main.LightsPage;
        var deskBars = ui.Main.Devices[0];
        var deskStrip = ui.Main.Devices[1];
        ui.ShowPage(AppPage.Lights);

        // 1. Active filter hides Desk Bars (room-grouped mode).
        page.SearchQuery = "Bedroom";
        UiHarness.Pump();
        Assert.True(page.HasSearchQuery);
        Assert.False(page.HasFilterClearedNotice);

        ui.ShowPage(AppPage.Sync);
        ui.Main.OpenLightCommand.Execute(deskBars);
        UiHarness.Pump();

        Assert.Equal(AppPage.Lights, ui.Main.CurrentPage);
        Assert.False(page.HasSearchQuery);
        Assert.Equal(string.Empty, page.SearchQuery);
        Assert.True(page.HasFilterClearedNotice);
        Assert.Equal($"Cleared filter \"Bedroom\" to show {deskBars.Title}.", page.FilterClearedNoticeText);
        Assert.Same(deskBars, page.SelectedDevice);
        Assert.True(page.ShowEditor);
        Assert.False(page.ShowNoMatches);
        Assert.False(page.ShowSelectPrompt);
        Assert.Contains(page.FilteredRoomGroups.SelectMany(g => g.Devices), d => ReferenceEquals(d, deskBars));
        var banner = ui.Window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "FilterClearedNoticeBanner");
        Assert.True(banner.IsEffectivelyVisible);
        Assert.DoesNotContain("No matching lights", ui.VisibleTexts());
        ui.Screenshot("lights-open-light-filter-cleared");

        // 2. Active unmatched filter (ShowNoMatches == true) in flat-list mode.
        foreach (var d in ui.Main.Devices)
        {
            d.Room = string.Empty;
        }

        page.SearchQuery = "DoesNotExist";
        UiHarness.Pump();
        Assert.True(page.ShowNoMatches);
        Assert.False(page.ShowEditor);
        Assert.False(page.ShowSelectPrompt);
        Assert.Contains("No matching lights", ui.VisibleTexts());

        ui.ShowPage(AppPage.Ambient);
        ui.Main.OpenLightCommand.Execute(deskBars);
        UiHarness.Pump();

        Assert.Equal(AppPage.Lights, ui.Main.CurrentPage);
        Assert.False(page.HasSearchQuery);
        Assert.True(page.HasFilterClearedNotice);
        Assert.Contains("DoesNotExist", page.FilterClearedNoticeText, StringComparison.Ordinal);
        Assert.Same(deskBars, page.SelectedDevice);
        Assert.True(page.ShowEditor);
        Assert.False(page.ShowNoMatches);
        Assert.False(page.ShowSelectPrompt);
        Assert.Contains(page.FilteredDevices, d => ReferenceEquals(d, deskBars));
        Assert.DoesNotContain("No matching lights", ui.VisibleTexts());

        // 3. Active filter that already matches the opened light stays intact with no notice.
        page.SearchQuery = deskStrip.Title;
        UiHarness.Pump();
        Assert.False(page.HasFilterClearedNotice);

        ui.ShowPage(AppPage.Sync);
        ui.Main.OpenLightCommand.Execute(deskStrip);
        UiHarness.Pump();

        Assert.Equal(AppPage.Lights, ui.Main.CurrentPage);
        Assert.Equal(deskStrip.Title, page.SearchQuery);
        Assert.True(page.HasSearchQuery);
        Assert.False(page.HasFilterClearedNotice);
        Assert.Same(deskStrip, page.SelectedDevice);
        Assert.True(page.ShowEditor);
        Assert.False(page.ShowNoMatches);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task UndoRemove_clears_unmatched_filter_and_restores_selection_cleanly()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var page = ui.Main.LightsPage;
        ui.ShowPage(AppPage.Lights);

        var target = ui.Main.Devices[0];
        var targetId = target.Id;
        var targetTitle = target.Title;
        page.SelectedDevice = target;
        await page.ConfirmRemoveSelectedCommand.ExecuteAsync(null);
        UiHarness.Pump();

        page.SearchQuery = "NoMatchQuery";
        UiHarness.Pump();
        Assert.True(page.ShowNoMatches);
        Assert.False(page.ShowEditor);
        Assert.False(page.ShowSelectPrompt);

        page.UndoRemoveCommand.Execute(null);
        UiHarness.Pump();

        Assert.False(page.HasSearchQuery);
        Assert.Equal(string.Empty, page.SearchQuery);
        Assert.True(page.HasFilterClearedNotice);
        Assert.Equal($"Cleared filter \"NoMatchQuery\" to show {targetTitle}.", page.FilterClearedNoticeText);
        Assert.NotNull(page.SelectedDevice);
        Assert.Equal(targetId, page.SelectedDevice.Id);
        Assert.True(page.ShowEditor);
        Assert.False(page.ShowNoMatches);
        Assert.False(page.ShowSelectPrompt);
        Assert.Contains(page.FilteredDevices, d => d.Id == targetId);
        Assert.DoesNotContain("No matching lights", ui.VisibleTexts());
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task ReloadFromConfig_clears_stale_filter_and_notice_and_keeps_detail_pane_exclusive()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var page = ui.Main.LightsPage;
        ui.ShowPage(AppPage.Lights);

        var editorHost = ui.Window.GetVisualDescendants().OfType<ContentControl>()
            .Single(c => c.Content is DeviceEditorViewModel);
        var noMatchesPanel = ui.Window.GetVisualDescendants().OfType<StackPanel>()
            .Single(s => s.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "No matching lights"));

        // Enter an unmatched query so ShowNoMatches becomes active.
        page.SearchQuery = "NoMatchBeforeReload";
        UiHarness.Pump();
        Assert.True(page.ShowNoMatches);
        Assert.False(page.ShowEditor);
        Assert.False(page.ShowSelectPrompt);
        Assert.False(editorHost.IsEffectivelyVisible);
        Assert.True(noMatchesPanel.IsEffectivelyVisible);

        // Even if SelectedDevice is assigned while ShowNoMatches is active, editor and no-matches never overlap.
        page.SelectedDevice = ui.Main.Devices[0];
        UiHarness.Pump();
        Assert.True(page.ShowNoMatches);
        Assert.False(page.ShowEditor);
        Assert.False(page.ShowSelectPrompt);
        Assert.False(editorHost.IsEffectivelyVisible);
        Assert.True(noMatchesPanel.IsEffectivelyVisible);

        // ReloadFromConfig clears the stale filter, refreshes projection, and selects the first light.
        page.ReloadFromConfig();
        UiHarness.Pump();

        Assert.False(page.HasSearchQuery);
        Assert.Equal(string.Empty, page.SearchQuery);
        Assert.False(page.HasFilterClearedNotice);
        Assert.Equal(string.Empty, page.FilterClearedNoticeText);
        Assert.Same(ui.Main.Devices[0], page.SelectedDevice);
        Assert.True(page.ShowEditor);
        Assert.False(page.ShowNoMatches);
        Assert.False(page.ShowSelectPrompt);
        Assert.True(editorHost.IsEffectivelyVisible);
        Assert.False(noMatchesPanel.IsEffectivelyVisible);
        Assert.Contains(page.FilteredDevices, d => ReferenceEquals(d, ui.Main.Devices[0]));
        Assert.DoesNotContain("No matching lights", ui.VisibleTexts());

        // ReloadFromConfig also clears a lingering FilterClearedNoticeBanner even when SearchQuery is already empty.
        page.SearchQuery = "NoMatchBeforeOpen";
        UiHarness.Pump();
        ui.Main.OpenLightCommand.Execute(ui.Main.Devices[0]);
        UiHarness.Pump();
        Assert.True(page.HasFilterClearedNotice);

        page.ReloadFromConfig();
        UiHarness.Pump();
        Assert.False(page.HasFilterClearedNotice);
        Assert.Equal(string.Empty, page.FilterClearedNoticeText);
        Assert.True(page.ShowEditor);
        Assert.False(page.ShowNoMatches);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Transport_switching_preserves_separate_addresses_and_validates_inline()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var page = ui.Main.LightsPage;
        var bars = ui.Main.Devices[0];
        page.SelectedDevice = bars;
        page.SelectedDetailTab = DevicesPageViewModel.ConnectionTab;
        ui.ShowPage(AppPage.Lights);

        // Initial Wi-Fi light has its legacy Address seeded into LanAddress and no validation error.
        Assert.True(bars.UseWifi);
        Assert.Equal("127.0.0.1", bars.Address);
        Assert.Equal("127.0.0.1", bars.Model.LanAddress);
        Assert.Equal(string.Empty, bars.Model.BleAddress);
        Assert.False(bars.HasAddressValidationError);

        // Switching to Bluetooth replaces the Wi-Fi IP with an empty field (no BLE address stored yet) and shows inline guidance.
        bars.UseBluetooth = true;
        UiHarness.Pump();
        Assert.True(bars.UseBluetooth);
        Assert.Equal(string.Empty, bars.Address);
        Assert.Equal(string.Empty, bars.Model.Address);
        Assert.Equal("127.0.0.1", bars.Model.LanAddress);
        Assert.True(bars.IsAddressEmpty);
        Assert.True(bars.HasAddressValidationError);
        Assert.Contains("Bluetooth address", bars.AddressValidationError, StringComparison.Ordinal);

        // Typing an invalid Bluetooth address preserves in-progress text, shows error, and does not persist it.
        bars.Address = "not-a-mac";
        UiHarness.Pump();
        Assert.Equal("not-a-mac", bars.Address);
        Assert.Equal(string.Empty, bars.Model.Address);
        Assert.Equal(string.Empty, bars.Model.BleAddress);
        Assert.True(bars.IsAddressInvalid);
        Assert.True(bars.HasAddressValidationError);
        Assert.Contains("valid Bluetooth address", bars.AddressValidationError, StringComparison.Ordinal);
        Assert.Contains(bars.AddressValidationError, ui.VisibleTexts());

        ui.Screenshot("lights-connection-ble-invalid-address");

        // Typing a valid Bluetooth address persists it and clears the inline error.
        bars.Address = "A4:C1:38:12:34:56";
        UiHarness.Pump();
        Assert.Equal("A4:C1:38:12:34:56", bars.Model.BleAddress);
        Assert.Equal("A4:C1:38:12:34:56", bars.Model.Address);
        Assert.False(bars.HasAddressValidationError);

        // Switching back to Wi-Fi restores the previously saved Wi-Fi IP without retyping.
        bars.UseWifi = true;
        UiHarness.Pump();
        Assert.Equal("127.0.0.1", bars.Address);
        Assert.Equal("127.0.0.1", bars.Model.Address);
        Assert.Equal("A4:C1:38:12:34:56", bars.Model.BleAddress);
        Assert.False(bars.HasAddressValidationError);

        // Typing an invalid Wi-Fi IP preserves in-progress text, shows error, and keeps the persisted valid IP intact.
        bars.Address = "192.168.1.";
        UiHarness.Pump();
        Assert.Equal("192.168.1.", bars.Address);
        Assert.Equal("127.0.0.1", bars.Model.Address);
        Assert.Equal("127.0.0.1", bars.Model.LanAddress);
        Assert.True(bars.IsAddressInvalid);
        Assert.True(bars.HasAddressValidationError);
        Assert.Contains("valid Wi-Fi IP address", bars.AddressValidationError, StringComparison.Ordinal);
        Assert.Contains(bars.AddressValidationError, ui.VisibleTexts());

        ui.Screenshot("lights-connection-wifi-invalid-address");

        // Inline validation never blocks switching tabs or removing the light.
        page.SelectedDetailTab = DevicesPageViewModel.OverviewTab;
        UiHarness.Pump();
        Assert.Equal(DevicesPageViewModel.OverviewTab, page.SelectedDetailTab);

        page.SelectedDetailTab = DevicesPageViewModel.ConnectionTab;
        UiHarness.Pump();
        Assert.Equal("192.168.1.", bars.Address);

        // Clearing the field updates the persisted slot to empty and shows empty guidance.
        bars.Address = string.Empty;
        UiHarness.Pump();
        Assert.Equal(string.Empty, bars.Model.Address);
        Assert.Equal(string.Empty, bars.Model.LanAddress);
        Assert.True(bars.IsAddressEmpty);
        Assert.True(bars.HasAddressValidationError);

        await page.ConfirmRemoveSelectedCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.DoesNotContain(bars, ui.Main.Devices);
        AssertNoBindingErrors(ui);
    }

    private static void ScrollDetailToEnd(UiHarness ui)
    {
        var scroller = ui.Window.GetVisualDescendants().OfType<ScrollViewer>()
            .FirstOrDefault(s => s.IsEffectivelyVisible && s.Extent.Height > s.Viewport.Height);
        if (scroller is not null)
        {
            scroller.ScrollToEnd();
            UiHarness.Pump();
        }
    }

}
