using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Sparkie.App.Controls;
using Sparkie.App.ViewModels;
using Sparkie.Core.Capture;
using Sparkie.Core.Color;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Layout;
using Xunit;

namespace Sparkie.App.Tests;

/// <summary>
/// The hands-on layout tools: the selection lit on the real light, arranging segments freely, editing screen areas
/// on the stage, merging segments, and the segment counter on the Lights page.
/// </summary>
public sealed class ArrangeAndSegmentToolsTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    // ---- Selection lit on the real light -----------------------------------------------------------------------

    [AvaloniaFact]
    public async Task Selected_segments_light_white_on_the_real_light_and_the_light_is_given_back()
    {
        await using var ui = UiHarness.Create(BarsConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var bars = ui.Main.Devices[0];
        layout.SelectedDevice = bars;
        layout.CurrentStep = LayoutStep.ScreenAreas;
        Assert.True(layout.ShowSelectionOnLight);

        // Picking segments lights exactly those (in hardware order) white and the rest of the light dark.
        layout.SelectedSegments = [0, 2];
        var v2h = layout.VisualToHardware;
        Assert.True(await WaitForFrameAsync(ui, f => OnlyWhite(f, 12, v2h[0], v2h[2])), "The selection wasn't shown on the light.");
        Assert.True(layout.IsSelectionLit);
        Assert.Same(bars, ui.Main.TestingDevice);

        // The highlight follows the selection and the light's wiring as they change.
        layout.SelectedSegments = [5];
        Assert.True(await WaitForFrameAsync(ui, f => OnlyWhite(f, 12, v2h[5])));
        layout.ReverseOrderCommand.Execute(null);
        var reversed = layout.VisualToHardware;
        Assert.NotEqual(v2h[5], reversed[5]);
        Assert.True(await WaitForFrameAsync(ui, f => OnlyWhite(f, 12, reversed[5])), "Reverse order didn't move the lit segment.");

        // Clearing the selection gives the light back.
        layout.SelectedSegments = [];
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Host.Tests.Output is null && !layout.IsSelectionLit, Timeout));

        // So do turning the option off, leaving step 3 and leaving the page.
        async Task LitAgainAsync()
        {
            layout.CurrentStep = LayoutStep.ScreenAreas;
            layout.SelectedSegments = [1];
            Assert.True(await UiHarness.WaitUntilAsync(() => layout.IsSelectionLit && ui.Host.Tests.Output is not null, Timeout));
        }

        async Task AssertGivenBackAsync(string why) =>
            Assert.True(await UiHarness.WaitUntilAsync(() => !layout.IsSelectionLit && ui.Host.Tests.Output is null, Timeout),
                $"The light wasn't given back after {why}.");

        await LitAgainAsync();
        layout.ShowSelectionOnLight = false;
        await AssertGivenBackAsync("turning the option off");
        layout.ShowSelectionOnLight = true;
        Assert.True(await UiHarness.WaitUntilAsync(() => layout.IsSelectionLit, Timeout));

        layout.GoToStepCommand.Execute("Shape");
        await AssertGivenBackAsync("leaving step 3");

        await LitAgainAsync();
        ui.ShowPage(AppPage.Sync);
        await AssertGivenBackAsync("leaving the page");

        ui.ShowPage(AppPage.Layout);
        await LitAgainAsync();
        ui.Main.IsWindowVisible = false;
        await AssertGivenBackAsync("hiding the window");
        ui.Main.IsWindowVisible = true;
        Assert.True(await UiHarness.WaitUntilAsync(() => layout.IsSelectionLit, Timeout));

        // The walk takes the light over, and the selection comes back once it stops.
        layout.CurrentStep = LayoutStep.Orientation;
        await AssertGivenBackAsync("going to step 2");
        layout.WalkStepDelay = TimeSpan.FromMilliseconds(200);
        await layout.PlayWalkCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => layout.WalkVisualIndex is not null, Timeout));
        Assert.False(layout.IsSelectionLit);
        await layout.StopWalkPlaybackCommand.ExecuteAsync(null);
        Assert.False(layout.IsWalkPlaying);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Host.Tests.Output is null, Timeout));

        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task While_syncing_the_selection_is_shown_through_sync_without_stopping_it()
    {
        await using var ui = UiHarness.Create(BarsConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var bars = ui.Main.Devices[0];
        layout.SelectedDevice = bars;
        layout.CurrentStep = LayoutStep.ScreenAreas;

        await ui.Main.StartSyncAsync();
        Assert.True(ui.Main.IsSyncing);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Host.Engine.HasOutputFor(bars.Id) && ui.Light.RazerFrames.Count > 0, Timeout));

        layout.SelectedSegments = [3];
        var v2h = layout.VisualToHardware;
        Assert.True(await WaitForFrameAsync(ui, f => OnlyWhite(f, 12, v2h[3])), "The selection wasn't shown through sync.");
        Assert.True(ui.Main.IsSyncing);
        Assert.Null(ui.Host.Tests.Output);
        Assert.True(layout.IsSelectionLit);

        // The live preview shows what the light shows.
        Assert.True(await UiHarness.WaitUntilAsync(() =>
            layout.SelectedDeviceVisualColors is { Count: 12 } colors && colors[3] == Rgb.White && colors.Count(c => c == Rgb.White) == 1, Timeout));

        // Clearing the selection gives the light back to the screen, still syncing.
        ui.Light.RazerFrames.Clear();
        layout.SelectedSegments = [];
        Assert.True(await WaitForFrameAsync(ui, f => f.Length == 12 && !OnlyWhite(f, 12, v2h[3])));
        Assert.True(ui.Main.IsSyncing);
        Assert.False(layout.IsSelectionLit);

        // Stopping sync while a selection is shown moves the highlight to a test output.
        layout.SelectedSegments = [4];
        Assert.True(await WaitForFrameAsync(ui, f => OnlyWhite(f, 12, v2h[4])));
        await ui.Main.StopSyncAsync();
        Assert.True(await UiHarness.WaitUntilAsync(() => layout.IsSelectionLit && ui.Host.Tests.Output is not null, Timeout));
        Assert.True(await WaitForFrameAsync(ui, f => OnlyWhite(f, 12, v2h[4])));

        AssertNoBindingErrors(ui);
    }

    // ---- Arranging segments ------------------------------------------------------------------------------------

    [AvaloniaFact]
    public async Task Segments_can_be_arranged_freely_without_rewiring_the_light()
    {
        var config = BarsConfig();
        config.Devices[0].Calibration = new SegmentCalibration { FlipHorizontal = true };
        await using var ui = UiHarness.Create(config);
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var bars = ui.Main.Devices[0];
        layout.SelectedDevice = bars;
        var wiring = layout.VisualToHardware.ToArray();
        var preset = layout.DeviceLayout!;
        Assert.Null(ArrangeView(ui));

        await layout.StartArrangeCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.True(layout.IsArrangeMode);
        Assert.Equal(LayoutStep.Orientation, layout.CurrentStep);
        Assert.True(layout.HasCustomArrangement);
        Assert.Equal(DeviceShapeKind.Custom, layout.DeviceLayout!.Shape);
        Assert.Equal(CustomSegmentLayout.FromLayout(preset).Nodes.Select(n => n.Bounds), layout.DeviceLayout.Nodes.Select(n => n.Bounds));

        // The order Flip L↔R worked out from the preset's drawing is written down, so moving tiles never rewires it.
        Assert.Equal(wiring, bars.Model.Calibration.VisualToHardware);
        Assert.Equal(wiring, layout.VisualToHardware);
        Assert.False(Preview(ui).IsVisible);
        var view = Assert.IsType<DeviceShapeView>(ArrangeView(ui));
        Assert.True(view.AllowNodeDragging);
        Assert.Contains("Arrange segments", ui.VisibleTexts());
        Assert.Contains("Done arranging", ui.VisibleTexts());

        // Grabbing a tile selects it and lights that segment on the real light; dragging it moves it.
        var tile = view.GetNodeRenderRect(4)!.Value;
        var before = bars.Model.CustomLayout!.Nodes[4].Bounds;
        DragAcross(ui.Window, view, tile.Center, tile.Center + new Point(40, 25));
        Assert.Equal([4], layout.SelectedSegments);
        var after = bars.Model.CustomLayout.Nodes[4].Bounds;
        Assert.True(after.X > before.X + 0.02 && after.Y > before.Y + 0.02, $"The tile didn't move: {before} -> {after}.");
        Assert.Equal(before.W, after.W, 6);
        Assert.Equal(wiring, layout.VisualToHardware);
        Assert.True(await WaitForFrameAsync(ui, f => OnlyWhite(f, 12, wiring[4])), "The grabbed tile wasn't lit on the light.");
        ui.Screenshot("layout-arrange");

        // A plain click on another tile selects it; a drag on the empty canvas draws a selection box.
        var other = view.GetNodeRenderRect(9)!.Value;
        Click(ui.Window, view, other.Center);
        Assert.Equal([9], layout.SelectedSegments);
        Assert.True(await WaitForFrameAsync(ui, f => OnlyWhite(f, 12, wiring[9])));

        // Line up, name the part, and use the part button on step 3.
        layout.SelectedSegments = [0, 1, 2];
        layout.LineUpRowCommand.Execute(null);
        var row = new[] { 0, 1, 2 }.Select(i => bars.Model.CustomLayout.Nodes[i].Bounds).ToList();
        Assert.All(row, b => Assert.Equal(row[0].Y, b.Y, 6));
        layout.PartName = "Back of left bar";
        layout.NamePartCommand.Execute(null);
        Assert.Contains("Back of left bar", layout.PartHeaders);
        Assert.Equal(string.Empty, layout.PartName);

        // Merge in arrange mode: the merged segments act as one.
        layout.SelectedSegments = [3, 10];
        Assert.True(layout.CanMergeSelection);
        layout.MergeSelectionCommand.Execute(null);
        var merged = Assert.Single(bars.Model.Groups);
        Assert.Equal(new[] { 3, 10 }, merged.Members!);
        Assert.True(layout.CanSplitSelection);
        Assert.Equal("Segments 4, 11 now act as one.", layout.GroupStatus);

        // Done: back to the screen, keeping the arrangement; the step 3 picker uses it.
        layout.FinishArrangeCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(layout.IsArrangeMode);
        Assert.Null(ArrangeView(ui));
        Assert.True(Preview(ui).IsVisible);
        layout.CurrentStep = LayoutStep.ScreenAreas;
        layout.SelectPartCommand.Execute("Back of left bar");
        Assert.Equal([0, 1, 2], layout.SelectedSegments);
        Assert.Equal(DeviceShapeKind.Custom, layout.DeviceLayout!.Shape);

        // The arrangement is saved with the light.
        layout.SaveLayoutCommand.Execute(null);
        var saved = ConfigStore.Load(ui.ConfigPath, out _).Devices[0];
        Assert.Equal(bars.Model.CustomLayout.Nodes.Select(n => n.Bounds), saved.CustomLayout!.Nodes.Select(n => n.Bounds));
        Assert.Equal(new[] { 3, 10 }, saved.Groups.Single().Members!);

        // Leaving step 2 ends arrange mode; "Back to the model's shape" drops the arrangement but keeps the wiring.
        await layout.StartArrangeCommand.ExecuteAsync(null);
        Assert.True(layout.IsArrangeMode);
        layout.GoToStepCommand.Execute("ScreenAreas");
        Assert.False(layout.IsArrangeMode);
        layout.ResetArrangementCommand.Execute(null);
        Assert.False(layout.HasCustomArrangement);
        Assert.Equal(DeviceShapeKind.DualLightBars, layout.DeviceLayout!.Shape);
        Assert.Equal(wiring, layout.VisualToHardware);

        AssertNoBindingErrors(ui);
    }

    // ---- Editing screen areas on the stage ---------------------------------------------------------------------

    [AvaloniaFact]
    public async Task Stage_clicks_select_segments_and_the_handles_move_and_resize_their_areas()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var bars = ui.Main.Devices[0];
        layout.SelectedDevice = bars;
        layout.CurrentStep = LayoutStep.ScreenAreas;
        layout.ShowSelectionOnLight = false;
        UiHarness.Pump();

        var preview = Preview(ui);
        Assert.True(preview.TryGetScreenRect(out _, out var content));
        Point At(RectN zone) => new(content.X + ((zone.X + (zone.W / 2)) * content.Width), content.Y + ((zone.Y + (zone.H / 2)) * content.Height));
        var zones = LayoutBuilder.ResolveVisualZones(bars.Model);

        // Click a segment's area to select it, Ctrl+click to add another, Shift+click for a range.
        Click(ui.Window, preview, At(zones[2]!.Value));
        Assert.Equal([2], layout.SelectedSegments);
        Click(ui.Window, preview, At(zones[4]!.Value), RawInputModifiers.Control);
        Assert.Equal([2, 4], layout.SelectedSegments);
        Click(ui.Window, preview, At(zones[4]!.Value), RawInputModifiers.Control);
        Assert.Equal([2], layout.SelectedSegments);
        Click(ui.Window, preview, At(zones[5]!.Value), RawInputModifiers.Shift);
        Assert.Equal([2, 3, 4, 5], layout.SelectedSegments);

        // A click on empty screen keeps the selection (so the next drag draws for it).
        Click(ui.Window, preview, content.Center);
        Assert.Equal([2, 3, 4, 5], layout.SelectedSegments);
        Assert.Empty(bars.Model.SegmentRegions);

        // The grip in the middle of the selection moves every selected area together.
        layout.SelectedSegments = [2, 3];
        UiHarness.Pump();
        ui.Screenshot("layout-step3-handles");
        var union = Union(zones[2]!.Value, zones[3]!.Value);
        var grip = At(union);
        DragAcross(ui.Window, preview, grip, grip + new Point(content.Width * 0.30, 0));
        Assert.Equal(2, bars.Model.SegmentRegions.Count);
        var moved2 = bars.Model.SegmentRegions.Single(r => r.SegmentIndex == 2).Area;
        var moved3 = bars.Model.SegmentRegions.Single(r => r.SegmentIndex == 3).Area;
        Assert.Equal(zones[2]!.Value.X + 0.30, moved2.X, 2);
        Assert.Equal(zones[2]!.Value.Y, moved2.Y, 4);
        Assert.Equal(zones[2]!.Value.W, moved2.W, 4);
        Assert.Equal(zones[3]!.Value.H, moved3.H, 4);

        // A corner handle (just outside the box) resizes them, scaling each area within the box.
        UiHarness.Pump();
        var box = Union(moved2, moved3);
        var bottomRight = new Point(content.X + (box.Right * content.Width) + 9, content.Y + (box.Bottom * content.Height) + 9);
        DragAcross(ui.Window, preview, bottomRight, bottomRight + new Point(content.Width * box.W, 0));
        var resized2 = bars.Model.SegmentRegions.Single(r => r.SegmentIndex == 2).Area;
        Assert.Equal(moved2.X, resized2.X, 2);
        Assert.Equal(moved2.W * 2, resized2.W, 2);
        Assert.Equal(moved2.H, resized2.H, 2);

        // Reset area puts the selection back on its run.
        layout.ResetSelectedAreasCommand.Execute(null);
        Assert.Empty(bars.Model.SegmentRegions);

        // Double-clicking a segment opens its exact position.
        Assert.False(layout.ShowAreaDetails);
        var target = At(zones[7]!.Value);
        Click(ui.Window, preview, target);
        Click(ui.Window, preview, target);
        Assert.Equal([7], layout.SelectedSegments);
        Assert.True(layout.ShowAreaDetails);
        UiHarness.Pump();
        Assert.Contains("Exact position", ui.VisibleTexts());
        ui.Screenshot("layout-step3-exact-position");

        // Clicking another light around the screen switches to it with that segment selected.
        var tv = ui.Main.Devices[1];
        UiHarness.Pump();
        var block = preview.GetLightBlockRect(tv.Id, 6);
        Assert.NotNull(block);
        Click(ui.Window, preview, block!.Value.Center);
        Assert.Same(tv, layout.SelectedDevice);
        Assert.Equal([6], layout.SelectedSegments);
        Assert.Equal(LayoutStep.ScreenAreas, layout.CurrentStep);

        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Spreading_follows_where_segments_sit_on_the_light()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var tv = ui.Main.Devices[1];
        layout.SelectedDevice = tv;
        layout.CurrentStep = LayoutStep.ScreenAreas;
        layout.ShowSelectionOnLight = false;

        // The TV backlight's left side is counted bottom to top (segments 1–3): spread down the left edge, segment 1
        // (the lowest) takes the lowest slice.
        layout.SelectedSegments = [0, 1, 2];
        layout.ApplyRegionPresetCommand.Execute("LeftEdge");
        var areas = tv.Model.SegmentRegions.ToDictionary(r => r.SegmentIndex, r => r.Area);
        Assert.True(areas[0].Y > areas[1].Y && areas[1].Y > areas[2].Y, "Segment 1 should take the bottom of the left edge.");

        // Merge and split from step 3.
        layout.SelectedSegments = [0, 7];
        layout.MergeSelectionCommand.Execute(null);
        Assert.Equal(new[] { 0, 7 }, Assert.Single(tv.Model.Groups).Members!);
        Assert.Contains(layout.Groups, g => g.Description == "Segments 1, 8");
        layout.SelectedSegments = [7];
        Assert.True(layout.CanSplitSelection);
        layout.SplitSelectionCommand.Execute(null);
        Assert.Empty(tv.Model.Groups);
        Assert.False(layout.CanSplitSelection);

        AssertNoBindingErrors(ui);
    }

    // ---- Segment counter ---------------------------------------------------------------------------------------

    [AvaloniaFact]
    public async Task Segment_counter_finds_the_real_count_in_a_few_questions_and_applies_it()
    {
        const int realCount = 12;
        var config = BarsConfig();
        config.Devices[0].SegmentCount = 5;
        config.Devices[0].Runs = [LayoutBuilder.EdgeRun(EdgePreset.Bottom, 5)];
        await using var ui = UiHarness.Create(config);
        ui.ShowPage(AppPage.Lights);
        var lights = ui.Main.LightsPage;
        var bars = ui.Main.Devices[0];
        lights.SelectedDevice = bars;
        UiHarness.Pump();
        Assert.True(lights.CanFindSegments);
        Assert.Contains("Not sure how many? Find out for me", ui.VisibleTexts());

        await lights.FindSegmentCountCommand.ExecuteAsync(null);
        var finder = Assert.IsType<SegmentCountFinderViewModel>(lights.SegmentFinder);
        Assert.Same(bars, ui.Main.TestingDevice);
        UiHarness.Pump();
        Assert.Contains("Find the number of segments", ui.VisibleTexts());
        ui.Screenshot("lights-segment-counter");

        // Answer as the user would: is the lit segment there on a light with 12 segments?
        var questions = 0;
        while (finder.LitSegmentNumber is int number)
        {
            var index = number - 1;
            Assert.True(await WaitForFrameAsync(ui, f => f.Length == 255 && f[index] == Rgb.White && f.Count(c => c == Rgb.White) == 1),
                $"Segment {number} wasn't lit for the question.");
            questions++;
            if (index < realCount)
            {
                await finder.AnswerLitCommand.ExecuteAsync(null);
            }
            else
            {
                await finder.AnswerDarkCommand.ExecuteAsync(null);
            }
        }

        // The model's known count (12 for the H6054) is checked first, so two questions settle it.
        Assert.Equal(2, questions);
        Assert.Equal(realCount, finder.Result);
        Assert.Equal("Use 12 segments", finder.ApplyText);
        UiHarness.Pump();
        ui.Screenshot("lights-segment-counter-result");
        Assert.True(await WaitForFrameAsync(ui, f => f.Length == 255 && f[0] == new Rgb(255, 0, 0) && f[realCount - 1] == new Rgb(0, 255, 0)));

        // Back and Start over work after the end too.
        await finder.UndoCommand.ExecuteAsync(null);
        Assert.False(finder.IsComplete);
        await finder.AnswerDarkCommand.ExecuteAsync(null);
        Assert.True(finder.IsComplete);

        await finder.ApplyCommand.ExecuteAsync(null);
        Assert.Equal(realCount, bars.Model.SegmentCount);
        Assert.Equal(realCount, bars.Model.Runs.Single().Count);
        Assert.Null(lights.SegmentFinder);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Host.Tests.Output is null && ui.Main.TestingDevice is null, Timeout));

        // Leaving the page, starting sync and running a test all close it.
        await lights.FindSegmentCountCommand.ExecuteAsync(null);
        Assert.NotNull(lights.SegmentFinder);
        ui.ShowPage(AppPage.Sync);
        Assert.True(await UiHarness.WaitUntilAsync(() => lights.SegmentFinder is null && ui.Host.Tests.Output is null, Timeout));

        ui.ShowPage(AppPage.Lights);
        await lights.FindSegmentCountCommand.ExecuteAsync(null);
        await ui.Main.StartSyncAsync();
        Assert.Null(lights.SegmentFinder);
        await ui.Main.StopSyncAsync();

        await lights.FindSegmentCountCommand.ExecuteAsync(null);
        await ui.Main.RunTestAsync(bars, TestPattern.Red);
        Assert.Null(lights.SegmentFinder);
        Assert.Equal(TestPattern.Red, ui.Main.ActiveTestPattern);
        await ui.Main.StopTestAsync();

        // Single-colour lights have nothing to count.
        lights.SelectedDevice = ui.Main.Devices[1];
        Assert.False(lights.CanFindSegments);

        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Segment_counter_starts_from_the_count_a_Bluetooth_light_reports()
    {
        var config = BarsConfig();
        config.Devices[0].Transport = TransportKind.Ble;
        config.Devices[0].Address = "CD:39:38:37:20:82";
        config.Devices[0].BleMode = BleStreamMode.Segments;
        config.Devices[0].Sku = "H9999";
        config.Devices[0].SegmentCount = 30;
        await using var ui = UiHarness.Create(config);
        ui.Bluetooth.SegmentReadbackCount = 12;
        ui.ShowPage(AppPage.Lights);
        var lights = ui.Main.LightsPage;
        var bars = ui.Main.Devices[0];
        lights.SelectedDevice = bars;

        // An unknown model set to 30: the light's own answer (12) replaces that as the first guess.
        await lights.FindSegmentCountCommand.ExecuteAsync(null);
        var finder = Assert.IsType<SegmentCountFinderViewModel>(lights.SegmentFinder);
        Assert.Equal(12, finder.ReportedCount);
        Assert.Equal("The light says it has 12 segments. Two quick questions confirm it.", finder.ReportedText);
        Assert.False(finder.IsReading);
        Assert.Equal(12, finder.LitSegmentNumber);
        UiHarness.Pump();
        Assert.Contains(finder.ReportedText, ui.VisibleTexts());

        // The asked-about segment is lit white on the wire (segment colour frame with only that mask bit).
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Bluetooth.Frames.Any(f =>
            f[2] == 0x15 && f[4] == 255 && f[5] == 255 && f[6] == 255 && BitConverter.ToUInt32(f, 12) == 1u << 11), Timeout));

        await finder.AnswerLitCommand.ExecuteAsync(null);
        await finder.AnswerDarkCommand.ExecuteAsync(null);
        Assert.Equal(12, finder.Result);
        await finder.ApplyCommand.ExecuteAsync(null);
        Assert.Equal(12, bars.Model.SegmentCount);

        // A light that doesn't answer the readback just starts from the usual guess.
        ui.Bluetooth.SegmentReadbackCount = null;
        await lights.FindSegmentCountCommand.ExecuteAsync(null);
        Assert.Null(lights.SegmentFinder!.ReportedCount);
        Assert.False(lights.SegmentFinder.HasReportedText);
        Assert.Equal(12, lights.SegmentFinder.LitSegmentNumber);
        await lights.CloseSegmentFinderAsync();

        AssertNoBindingErrors(ui);
    }

    // ---- Helpers -----------------------------------------------------------------------------------------------

    private static AppConfig BarsConfig()
    {
        var bars = new DeviceConfig
        {
            Name = "Flow Pro",
            Sku = "H6054",
            Transport = TransportKind.Lan,
            Address = "LAN",
            SegmentCount = 12,
            RazerStartDelayMs = 0,
            Runs =
            [
                new SegmentRun { Start = 0, Count = 6, Edge = EdgePreset.Left, Reverse = true },
                new SegmentRun { Start = 6, Count = 6, Edge = EdgePreset.Right, Reverse = true },
            ],
        };
        var bulb = new DeviceConfig
        {
            Name = "Bulb",
            Sku = "H6008",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:01",
            SegmentCount = 1,
            BleMode = BleStreamMode.SingleColorAlt,
            Runs = [LayoutBuilder.EdgeRun(EdgePreset.Center, 1)],
        };
        return new AppConfig
        {
            Capture = { Backend = CaptureBackendKind.TestEdges },
            Devices = [bars, bulb],
        };
    }

    private static bool OnlyWhite(Rgb[] frame, int length, params int[] lit) =>
        frame.Length == length &&
        frame.Select((c, i) => lit.Contains(i) ? c == Rgb.White : c == Rgb.Black).All(ok => ok);

    private static Task<bool> WaitForFrameAsync(UiHarness ui, Func<Rgb[], bool> predicate) =>
        UiHarness.WaitUntilAsync(() => ui.Light.RazerFrames.Any(predicate), Timeout);

    private static ScreenPreview Preview(UiHarness ui) =>
        ui.Window.GetVisualDescendants().OfType<ScreenPreview>().Single(p => p.Name == "PreviewControl");

    private static DeviceShapeView? ArrangeView(UiHarness ui) =>
        ui.Window.GetVisualDescendants().OfType<DeviceShapeView>().SingleOrDefault(v => v.Name == "ArrangeView");

    private static RectN Union(RectN a, RectN b)
    {
        var x0 = Math.Min(a.X, b.X);
        var y0 = Math.Min(a.Y, b.Y);
        return new RectN(x0, y0, Math.Max(a.Right, b.Right) - x0, Math.Max(a.Bottom, b.Bottom) - y0);
    }

    private static void Click(Window window, Control control, Point local, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        control.BringIntoView();
        UiHarness.Pump();
        var p = control.TranslatePoint(local, window) ?? throw new InvalidOperationException("Failed to translate point.");
        window.MouseDown(p, MouseButton.Left, modifiers);
        UiHarness.Pump();
        window.MouseUp(p, MouseButton.Left, modifiers);
        UiHarness.Pump();
    }

    private static void DragAcross(Window window, Control control, Point localStart, Point localEnd)
    {
        control.BringIntoView();
        UiHarness.Pump();
        var p1 = control.TranslatePoint(localStart, window) ?? throw new InvalidOperationException("Failed to translate start point.");
        var p2 = control.TranslatePoint(localEnd, window) ?? throw new InvalidOperationException("Failed to translate end point.");
        window.MouseDown(p1, MouseButton.Left);
        UiHarness.Pump();
        window.MouseMove(p2);
        UiHarness.Pump();
        window.MouseUp(p2, MouseButton.Left);
        UiHarness.Pump();
    }

    private static void AssertNoBindingErrors(UiHarness ui) =>
        Assert.True(ui.BindingErrors.Count == 0, "Binding errors:\n" + string.Join("\n", ui.BindingErrors.Distinct()));
}

/// <summary>The Smooth blend choice on Live sync and Settings.</summary>
public sealed class TransitionStyleUiTests
{
    [AvaloniaFact]
    public async Task Smooth_blend_is_picked_on_live_sync_and_greys_out_the_responsive_only_settings()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Sync);
        var settings = ui.Main.SettingsPage;
        Assert.True(settings.IsResponsiveTransition);
        var blend = ui.Window.GetVisualDescendants().OfType<ToggleSwitch>()
            .Single(t => t.IsEffectivelyVisible && (t.OnContent as string)?.StartsWith("Smooth blend", StringComparison.Ordinal) == true);
        Assert.False(blend.IsChecked);
        blend.IsChecked = true;
        UiHarness.Pump();
        Assert.True(settings.IsBlendTransition);
        Assert.False(settings.IsResponsiveTransition);
        Assert.Equal(Sparkie.Core.Color.TransitionStyle.Blend, ui.Host.Config.Color.Transition);

        // "Ignore small changes" shows with Smooth blend and maps quadratically onto the perceptual deadband.
        UiHarness.Pump();
        Assert.Contains("Ignore small changes", ui.VisibleTexts());
        Assert.Equal(36.5, settings.IgnoreSmallChanges, 1);
        Assert.Equal("Low", settings.IgnoreSmallChangesText);
        settings.IgnoreSmallChanges = 100;
        Assert.Equal(Sparkie.Core.Color.ColorSettings.MaxBlendDeadband, ui.Host.Config.Color.BlendDeadband);
        Assert.Equal("Strong", settings.IgnoreSmallChangesText);
        settings.IgnoreSmallChanges = 0;
        Assert.Equal(0f, ui.Host.Config.Color.BlendDeadband);
        Assert.Equal("Off", settings.IgnoreSmallChangesText);
        settings.IgnoreSmallChanges = 50;
        Assert.Equal("Medium", settings.IgnoreSmallChangesText);
        ui.Screenshot("sync-smooth-blend");

        // On Settings, snap and adaptive smoothing only apply to Responsive.
        ui.ShowPage(AppPage.Settings);
        var toggle = ui.Window.GetVisualDescendants().OfType<ToggleSwitch>().Single(t => (t.OnContent as string)?.StartsWith("Adaptive smoothing") == true);
        Assert.False(toggle.IsEnabled);
        Assert.Contains(ui.VisibleTexts(), t => t.StartsWith("Smooth blend fades every change", StringComparison.Ordinal));

        settings.IsBlendTransition = false;
        UiHarness.Pump();
        Assert.True(toggle.IsEnabled);
        Assert.Equal(Sparkie.Core.Color.TransitionStyle.Responsive, ui.Host.Config.Color.Transition);
        Assert.DoesNotContain("Ignore small changes", ui.VisibleTexts());
        Assert.True(ui.BindingErrors.Count == 0, string.Join("\n", ui.BindingErrors));
    }
}
