using System.Net;
using Avalonia;
using Avalonia.Controls;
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
        Assert.Contains("Select a light", ui.VisibleTexts());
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
        foreach (var expected in new[] { "Overview", "Connection", "Colour", "Test this light", "Segments", "Map to screen", "Identify & calibrate", "About this light", "Identify", "Used when syncing", "Segment 1 is outlined in white" })
        {
            Assert.Contains(expected, texts);
        }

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
            System.Net.IPAddress.Parse("192.168.1.50"), "AA:BB:CC:DD:EE:01", "H6022", "1.0", "1.0", "1.0", "1.0"));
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
            System.Net.IPAddress.Parse("192.168.1.3"), "11:22:33:44:55:66", "H6048", "1.0", "1.0", "1.0", "1.0"));
        UiHarness.Pump();

        var h6048 = Assert.Single(page.Discovered);
        Assert.False(h6048.IsAdded);
        Assert.True(h6048.CanAdd);

        // Even if Rope had no LanDeviceId yet, mismatched SKU (H61D5 vs H6048) must not mark H6048 as Added or steal its id.
        ui.Main.Devices[0].Model.LanDeviceId = string.Empty;
        ui.Main.OnLanDeviceSeen(new Sparkie.Core.Protocol.LanDeviceInfo(
            System.Net.IPAddress.Parse("192.168.1.3"), "11:22:33:44:55:66", "H6048", "1.0", "1.0", "1.0", "1.0"));
        page.OnLanDevice(new Sparkie.Core.Protocol.LanDeviceInfo(
            System.Net.IPAddress.Parse("192.168.1.3"), "11:22:33:44:55:66", "H6048", "1.0", "1.0", "1.0", "1.0"));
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
        Assert.True(readNamesButton.IsEnabled);

        page.ApiKey = "enter-test-key";
        apiKeyBox.Focus();
        UiHarness.Pump();
        ui.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Assert.True(await UiHarness.WaitUntilAsync(() => page.IsFetchingNames, Timeout), "Pressing Enter should start GetNamesCommand.");
        UiHarness.Pump();
        Assert.False(readNamesButton.IsEnabled);
        Assert.False(page.HasNamesBanner);

        // Fail with 401: flyout stays open, Read names re-enables, inline error is shown, no top banner.
        gate.SetResult((HttpStatusCode.Unauthorized, ""));
        Assert.True(await UiHarness.WaitUntilAsync(() => !page.IsFetchingNames, Timeout));
        UiHarness.Pump();
        Assert.True(flyout.IsOpen);
        Assert.True(page.ShowNameImport);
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

    private static IEnumerable<string> ButtonTexts(UiHarness ui) =>
        ui.Window.GetVisualDescendants().OfType<Button>()
            .Where(b => b.IsEffectivelyVisible && b.Content is string)
            .Select(b => (string)b.Content!);

    private static void AssertNoBindingErrors(UiHarness ui) =>
        Assert.True(ui.BindingErrors.Count == 0, "Binding errors:\n" + string.Join("\n", ui.BindingErrors.Distinct()));
}
