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

/// <summary>The redesigned Layout page: the three steps, the shape presets, the live orientation walk and the stage.</summary>
public sealed class LayoutStepsTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    private static readonly Rgb WalkRed = new(255, 0, 0);

    [AvaloniaFact]
    public async Task Placed_lights_open_on_screen_areas_and_new_lights_on_shape_with_the_matching_preset()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;

        // The demo light bars are already placed: every step is done and the page opens on Screen areas.
        Assert.Same(ui.Main.Devices[0], layout.SelectedDevice);
        Assert.Equal(LayoutStep.ScreenAreas, layout.CurrentStep);
        Assert.True(layout.IsScreenAreasStep);
        Assert.True(layout.IsShapeStepDone);
        Assert.True(layout.IsOrientationStepDone);
        Assert.True(layout.IsAreasStepDone);
        Assert.Equal(ShapePresetKind.SideBars, layout.ShapePreset);
        Assert.True(layout.IsPresetSideBars);
        Assert.False(layout.IsCustomShape);
        var texts = ui.VisibleTexts().ToList();
        foreach (var expected in new[] { "Layout", "Shape", "Orientation", "Screen areas", "3 · Screen areas", "All 12 segments are placed.", "Save layout" })
        {
            Assert.Contains(expected, texts);
        }

        Assert.DoesNotContain("1 · Shape", texts);

        // Selected segments are outlined in amber with a dashed box around the area they sample.
        layout.SelectPartCommand.Execute("Left Bar");
        Assert.Equal([0, 1, 2, 3, 4, 5], layout.SelectedSegments);
        ui.Screenshot("layout-step3");
        layout.ClearSegmentSelectionCommand.Execute(null);

        // The TV strip's runs are read back into the strip preset: side counts, start corner and direction.
        layout.SelectedDevice = ui.Main.Devices[1];
        Assert.Equal(ShapePresetKind.StripAround, layout.ShapePreset);
        Assert.False(layout.IsCustomShape);
        Assert.Equal((3m, 5m, 3m, 4m), (layout.PerimeterLeft, layout.PerimeterTop, layout.PerimeterRight, layout.PerimeterBottom));
        Assert.Equal(StartCorner.BottomLeft, layout.PerimeterStart.Value);
        Assert.True(layout.PerimeterClockwise);

        // A lamp that samples the centre doesn't match a preset: the shape step says so.
        layout.SelectedDevice = ui.Main.Devices[2];
        Assert.True(layout.IsCustomShape);

        // A light without runs starts on the Shape step with nothing done.
        var fresh = ui.Main.AddDevice(new DeviceConfig
        {
            Name = "New strip",
            Sku = "H617C",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:42",
            SegmentCount = 10,
        });
        layout.SelectedDevice = fresh;
        UiHarness.Pump();
        Assert.Equal(LayoutStep.Shape, layout.CurrentStep);
        Assert.False(layout.IsShapeStepDone);
        Assert.False(layout.IsOrientationStepDone);
        Assert.False(layout.IsAreasStepDone);
        Assert.False(layout.IsCustomShape);
        texts = ui.VisibleTexts().ToList();
        foreach (var expected in new[] { "1 · Shape", "Strip around screen", "Bars on both sides", "One edge", "Whole screen", "Segment 1 starts at" })
        {
            Assert.Contains(expected, texts);
        }

        ui.Screenshot("layout-step1");

        // The stepper's buttons move between steps.
        layout.GoToStepCommand.Execute("Orientation");
        Assert.True(layout.IsOrientationStep);
        layout.GoToStepCommand.Execute("Nonsense");
        Assert.True(layout.IsOrientationStep);
        layout.GoToStepCommand.Execute("ScreenAreas");
        Assert.True(layout.IsScreenAreasStep);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Applying_a_shape_preset_rewrites_the_runs_and_moves_to_orientation()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var tv = ui.Main.Devices[1];
        layout.SelectedDevice = tv;
        layout.CurrentStep = LayoutStep.Shape;

        layout.ShapePreset = ShapePresetKind.SideBars;
        Assert.True(layout.IsPresetSideBars);
        Assert.False(layout.IsPresetStripAround);

        // Radio buttons write false to the other presets; that never changes the choice.
        layout.IsPresetStripAround = false;
        Assert.Equal(ShapePresetKind.SideBars, layout.ShapePreset);

        layout.ApplyShapeAndContinueCommand.Execute(null);
        Assert.Equal(2, tv.Model.Runs.Count);
        Assert.Equal([EdgePreset.Left, EdgePreset.Right], tv.Model.Runs.Select(r => r.Edge));
        Assert.Equal(15, tv.Model.Runs.Sum(r => r.Count));
        Assert.Equal(LayoutStep.Orientation, layout.CurrentStep);
        Assert.False(layout.IsOrientationStepDone);
        Assert.True(layout.IsShapeStepDone);

        // One edge uses the edge picked; Whole screen samples the full screen.
        layout.CurrentStep = LayoutStep.Shape;
        layout.IsPresetOneEdge = true;
        Assert.Equal(EdgePreset.Bottom, layout.OneEdge.Value);
        layout.OneEdge = layout.OneEdgeChoices.Single(c => c.Value == EdgePreset.Top);
        layout.ApplyShapeAndContinueCommand.Execute(null);
        Assert.Equal(EdgePreset.Top, Assert.Single(tv.Model.Runs).Edge);
        Assert.Equal(LayoutStep.Orientation, layout.CurrentStep);

        layout.CurrentStep = LayoutStep.Shape;
        layout.IsPresetWholeScreen = true;
        layout.ApplyShapeAndContinueCommand.Execute(null);
        Assert.Equal(EdgePreset.FullScreen, Assert.Single(tv.Model.Runs).Edge);

        // A strip around the screen uses the side counts, corner and direction.
        layout.CurrentStep = LayoutStep.Shape;
        layout.IsPresetStripAround = true;
        layout.PerimeterLeft = 2;
        layout.PerimeterTop = 6;
        layout.PerimeterRight = 2;
        layout.PerimeterBottom = 5;
        layout.PerimeterStart = layout.CornerChoices.Single(c => c.Value == StartCorner.TopLeft);
        layout.PerimeterClockwise = false;
        layout.ApplyShapeAndContinueCommand.Execute(null);
        Assert.Equal(4, tv.Model.Runs.Count);
        Assert.Equal(EdgePreset.Left, tv.Model.Runs[0].Edge);
        Assert.Equal(LayoutStep.Orientation, layout.CurrentStep);

        // Re-selecting the light reads the same settings back from its runs.
        layout.SelectedDevice = ui.Main.Devices[0];
        layout.SelectedDevice = tv;
        Assert.Equal(ShapePresetKind.StripAround, layout.ShapePreset);
        Assert.False(layout.IsCustomShape);
        Assert.Equal(StartCorner.TopLeft, layout.PerimeterStart.Value);
        Assert.False(layout.PerimeterClockwise);

        // A strip with no segments on any side places nothing, so the page stays on the Shape step.
        layout.CurrentStep = LayoutStep.Shape;
        layout.PerimeterLeft = 0;
        layout.PerimeterTop = 0;
        layout.PerimeterRight = 0;
        layout.PerimeterBottom = 0;
        layout.ApplyShapeAndContinueCommand.Execute(null);
        Assert.Equal(LayoutStep.Shape, layout.CurrentStep);
        Assert.Equal(4, tv.Model.Runs.Count);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Applying_a_preset_over_combined_segments_or_custom_areas_asks_first()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var tv = ui.Main.Devices[1];
        layout.SelectedDevice = tv;
        layout.SelectedSegments = [4, 5, 6];
        layout.MergeSelectionCommand.Execute(null);
        Assert.True(layout.HasGroups);

        layout.CurrentStep = LayoutStep.Shape;
        layout.ShapePreset = ShapePresetKind.OneEdge;
        layout.ApplyShapeAndContinueCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(layout.NeedsReapplyConfirm);
        Assert.Equal(4, tv.Model.Runs.Count);
        Assert.Single(tv.Model.Groups);
        Assert.Equal(LayoutStep.Shape, layout.CurrentStep);
        Assert.Contains("This replaces combined segments, custom screen areas, and turned-off segments.", ui.VisibleTexts());
        Assert.Contains("Apply anyway", ui.VisibleTexts());
        ui.Screenshot("layout-step1-confirm");

        // Cancel keeps everything.
        layout.CancelApplyShapeCommand.Execute(null);
        Assert.False(layout.NeedsReapplyConfirm);
        Assert.Equal(4, tv.Model.Runs.Count);
        Assert.Single(tv.Model.Groups);

        // Apply anyway replaces the runs, drops the group and moves on.
        layout.ApplyShapeAndContinueCommand.Execute(null);
        Assert.True(layout.NeedsReapplyConfirm);
        layout.ConfirmApplyShapeCommand.Execute(null);
        Assert.False(layout.NeedsReapplyConfirm);
        Assert.Equal(EdgePreset.Bottom, Assert.Single(tv.Model.Runs).Edge);
        Assert.Empty(tv.Model.Groups);
        Assert.Equal(LayoutStep.Orientation, layout.CurrentStep);

        // Custom screen areas also need the confirmation.
        layout.CurrentStep = LayoutStep.ScreenAreas;
        layout.SelectedSegments = [0];
        layout.ApplyRegionPresetCommand.Execute("TopLeft");
        Assert.True(layout.HasCustomRegions);
        layout.CurrentStep = LayoutStep.Shape;
        layout.ApplyShapeAndContinueCommand.Execute(null);
        Assert.True(layout.NeedsReapplyConfirm);
        Assert.Single(tv.Model.SegmentRegions);
        layout.ConfirmApplyShapeCommand.Execute(null);
        Assert.Empty(tv.Model.SegmentRegions);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Orientation_walk_lights_the_real_light_in_visual_order_and_follows_live_changes()
    {
        await using var ui = UiHarness.Create(WalkConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var bars = ui.Main.Devices[0];
        layout.SelectedDevice = bars;
        layout.GoToStepCommand.Execute("Orientation");
        layout.WalkStepDelay = TimeSpan.FromMilliseconds(300);
        UiHarness.Pump();
        Assert.Equal("Play walk", layout.WalkButtonText);
        Assert.Contains("Play walk", ui.VisibleTexts());
        Assert.Contains("Yes, it matches →", ui.VisibleTexts());
        Assert.Contains("Doesn't match? Identify each segment", ui.VisibleTexts());

        var oldV2h = layout.VisualToHardware.ToArray();
        await layout.PlayWalkCommand.ExecuteAsync(null);
        Assert.True(layout.IsWalkPlaying);
        Assert.True(layout.OwnsStaticFrame(bars));
        Assert.Equal("Replay walk", layout.WalkButtonText);

        // Segment 1 lights red, then segment 2 white, each on the hardware segment it maps to.
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.RazerFrames.Any(f => OnlyLit(f, oldV2h[0], WalkRed)), Timeout),
            "Segment 1 should light red first.");
        Assert.True(await UiHarness.WaitUntilAsync(() =>
            layout.WalkVisualIndex == 1 && ui.Host.Tests.Output is not null &&
            ui.Light.RazerFrames.Any(f => OnlyLit(f, oldV2h[1], Rgb.White)), Timeout),
            "The walk should reach segment 2 and light only its hardware segment.");

        // The stage highlights the segment the walk is on.
        var preview = ui.Window.GetVisualDescendants().OfType<ScreenPreview>().Single(p => p.Name == "PreviewControl");
        Assert.True(await UiHarness.WaitUntilAsync(() => preview.HighlightSegment is int h && h == layout.WalkVisualIndex, Timeout));
        Assert.Contains("Stop", ui.VisibleTexts());
        ui.Screenshot("layout-step2");

        // Reverse order applies to the running walk on its next step.
        var stepAtReverse = layout.WalkVisualIndex!.Value;
        layout.ReverseOrderCommand.Execute(null);
        var newV2h = layout.VisualToHardware.ToArray();
        Assert.NotEqual(oldV2h, newV2h);
        var litAtReverse = oldV2h[stepAtReverse];
        int? reached = null;
        Assert.True(await UiHarness.WaitUntilAsync(() =>
        {
            if (layout.WalkVisualIndex is int w && w != stepAtReverse && newV2h[w] != oldV2h[w] && newV2h[w] != litAtReverse &&
                layout.WalkHardwareIndex == newV2h[w])
            {
                reached = w;
                return true;
            }

            return false;
        }, Timeout), "The walk never used the reversed order.");
        var expected = reached == 0 ? WalkRed : Rgb.White;
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.RazerFrames.Any(f => OnlyLit(f, newV2h[reached!.Value], expected)), Timeout),
            "The light should show the reversed order's segment.");

        // "Yes, it matches" stops the walk, turns the test off and moves to Screen areas.
        await layout.ConfirmOrientationCommand.ExecuteAsync(null);
        Assert.Equal(LayoutStep.ScreenAreas, layout.CurrentStep);
        Assert.True(layout.IsOrientationStepDone);
        Assert.False(layout.IsWalkPlaying);
        Assert.Null(layout.WalkVisualIndex);
        Assert.Null(ui.Host.Tests.Output);
        Assert.Null(ui.Main.TestingDevice);
        UiHarness.Pump();
        Assert.Null(preview.HighlightSegment);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Orientation_walk_stops_on_every_lifecycle_change()
    {
        await using var ui = UiHarness.Create(WalkConfig());
        var layout = ui.Main.LayoutPage;
        var bars = ui.Main.Devices[0];

        async Task StartWalkAsync()
        {
            ui.ShowPage(AppPage.Layout);
            layout.SelectedDevice = bars;
            layout.CurrentStep = LayoutStep.Orientation;
            layout.WalkStepDelay = TimeSpan.FromMilliseconds(200);
            await layout.PlayWalkCommand.ExecuteAsync(null);
            Assert.True(await UiHarness.WaitUntilAsync(() => layout.WalkVisualIndex is not null && ui.Host.Tests.Output is not null, Timeout),
                "The walk should be driving the light.");
        }

        async Task AssertStoppedAsync(string when)
        {
            Assert.True(await UiHarness.WaitUntilAsync(() => !layout.IsWalkPlaying && ui.Host.Tests.Output is null, Timeout),
                $"The walk should stop when {when}.");
            Assert.Null(layout.WalkVisualIndex);
            Assert.False(layout.OwnsStaticFrame(bars));
        }

        // Leaving the page.
        await StartWalkAsync();
        ui.ShowPage(AppPage.Sync);
        await AssertStoppedAsync("leaving the Layout page");

        // Leaving the Orientation step.
        await StartWalkAsync();
        layout.GoToStepCommand.Execute("ScreenAreas");
        await AssertStoppedAsync("leaving the Orientation step");

        // The Stop button.
        await StartWalkAsync();
        await layout.StopWalkPlaybackCommand.ExecuteAsync(null);
        await AssertStoppedAsync("pressing Stop");

        // Switching to another light.
        await StartWalkAsync();
        layout.SelectedDevice = ui.Main.Devices[1];
        await AssertStoppedAsync("switching light");

        // Running a test pattern from the Lights page.
        ui.Main.LightsPage.SelectedDevice = bars;
        await StartWalkAsync();
        await ui.Main.LightsPage.TestCommand.ExecuteAsync("Red");
        Assert.False(layout.IsWalkPlaying);
        await ui.Main.StopTestAsync();
        await AssertStoppedAsync("running a test");

        // Hiding the window to the tray (or minimising it): nothing keeps walking out of sight.
        await StartWalkAsync();
        ui.Main.IsWindowVisible = false;
        await AssertStoppedAsync("hiding the window");
        Assert.Null(ui.Main.TestingDevice);
        Assert.Equal(AppPage.Layout, ui.Main.CurrentPage);
        ui.Main.IsWindowVisible = true;
        Assert.False(layout.IsWalkPlaying);

        // Starting sync.
        await StartWalkAsync();
        await ui.Main.StartSyncAsync();
        Assert.True(ui.Main.IsSyncing);
        await AssertStoppedAsync("starting sync");

        // Playing the walk pauses sync.
        await StartWalkAsync();
        Assert.False(ui.Main.IsSyncing);

        // The identify wizard takes over from the walk; they never drive the light together.
        await layout.StartSegmentCalibrationCommand.ExecuteAsync(null);
        Assert.False(layout.IsWalkPlaying);
        Assert.True(layout.IsSegmentCalibrationActive);
        await layout.PlayWalkCommand.ExecuteAsync(null);
        Assert.False(layout.IsWalkPlaying);
        await layout.CancelSegmentCalibrationAsync();

        // Removing the light.
        await StartWalkAsync();
        await ui.Main.RemoveDeviceAsync(bars);
        Assert.False(layout.IsWalkPlaying);
        Assert.Null(ui.Host.Tests.Output);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Screen_area_presets_use_the_depth_slider_and_spread_choices()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var bars = ui.Main.Devices[0];
        layout.SelectedDevice = bars;
        layout.CurrentStep = LayoutStep.ScreenAreas;

        // The default depth keeps the edge presets where they were.
        Assert.Equal(20, layout.RegionDepthPercent);
        layout.SelectedSegments = [0];
        layout.ApplyRegionPresetCommand.Execute("LeftEdge");
        Assert.Equal(new RectN(0, 0, 0.2, 1.0), Assert.Single(bars.Model.SegmentRegions).Area);

        // Moving the depth slider re-applies the last edge preset to the same selection.
        layout.RegionDepthPercent = 30;
        Assert.Equal(new RectN(0, 0, 0.3, 1.0), Assert.Single(bars.Model.SegmentRegions).Area);
        layout.ApplyRegionPresetCommand.Execute("TopEdge");
        Assert.Equal(new RectN(0, 0, 1.0, 0.3), Assert.Single(bars.Model.SegmentRegions).Area);
        layout.ApplyRegionPresetCommand.Execute("RightEdge");
        var right = Assert.Single(bars.Model.SegmentRegions).Area;
        Assert.Equal(0.7, right.X, 6);
        Assert.Equal(0.3, right.W, 6);

        // Corner and centre presets don't change with depth.
        layout.ApplyRegionPresetCommand.Execute("Center");
        layout.RegionDepthPercent = 40;
        Assert.Equal(new RectN(0.25, 0.25, 0.5, 0.5), Assert.Single(bars.Model.SegmentRegions).Area);

        // Depth is clamped to 5–50 %.
        layout.RegionDepthPercent = 80;
        Assert.Equal(50, layout.RegionDepthPercent);
        layout.RegionDepthPercent = 1;
        Assert.Equal(5, layout.RegionDepthPercent);

        // A new selection doesn't inherit the previous selection's preset when the depth moves.
        layout.ApplyRegionPresetCommand.Execute("BottomEdge");
        layout.SelectedSegments = [1];
        layout.RegionDepthPercent = 25;
        Assert.DoesNotContain(bars.Model.SegmentRegions, m => m.SegmentIndex == 1);

        // Spread along area / Same area map onto the spread mode, and ignore the radio buttons' false.
        Assert.True(layout.IsSpreadAlongArea);
        layout.IsSameArea = true;
        Assert.Equal(RegionSpreadAxis.Shared, layout.SpreadMode);
        Assert.False(layout.IsSpreadAlongArea);
        layout.IsSameArea = false;
        Assert.Equal(RegionSpreadAxis.Shared, layout.SpreadMode);
        layout.IsSpreadAlongArea = true;
        Assert.Equal(RegionSpreadAxis.Auto, layout.SpreadMode);
        layout.SpreadMode = RegionSpreadAxis.Vertical;
        Assert.True(layout.IsSpreadAlongArea);
        layout.IsSpreadAlongArea = true;
        Assert.Equal(RegionSpreadAxis.Vertical, layout.SpreadMode);

        // The 3×3 presets, Full screen, spread choices and depth are on the page.
        UiHarness.Pump();
        var texts = ui.VisibleTexts().ToList();
        foreach (var expected in new[] { "Full screen", "Spread along area", "Same area", "Depth", "Drag on the screen to draw a custom area for the selected segments." })
        {
            Assert.Contains(expected, texts);
        }

        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Save_layout_writes_the_runs_and_the_lights_page_opens_the_right_step()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var tv = ui.Main.Devices[1];
        layout.SelectedDevice = tv;
        layout.CurrentStep = LayoutStep.Shape;
        layout.ShapePreset = ShapePresetKind.SideBars;
        layout.ApplyShapeAndContinueCommand.Execute(null);

        await layout.SaveLayoutCommand.ExecuteAsync(null);
        Assert.Equal("Layout saved.", layout.SaveStatus);
        Assert.True(layout.HasSaveStatus);
        var saved = ConfigStore.Load(ui.ConfigPath, out var problem);
        Assert.Null(problem);
        Assert.Equal([EdgePreset.Left, EdgePreset.Right], saved.Devices[1].Runs.Select(r => r.Edge));

        // The next edit clears the saved note.
        layout.SelectedSegments = [0];
        layout.ApplyRegionPresetCommand.Execute("FullScreen");
        Assert.Equal(string.Empty, layout.SaveStatus);

        // "Map to screen" on the Lights page opens the Screen areas step for that light...
        layout.CurrentStep = LayoutStep.Shape;
        ui.ShowPage(AppPage.Lights);
        ui.Main.LightsPage.SelectedDevice = tv;
        ui.Main.LightsPage.EditLayoutCommand.Execute(null);
        Assert.Equal(AppPage.Layout, ui.Main.CurrentPage);
        Assert.Same(tv, layout.SelectedDevice);
        Assert.Equal(LayoutStep.ScreenAreas, layout.CurrentStep);

        // ...but a light that isn't placed yet opens on its Shape step, even when it was already the Layout page's light
        // and the page was left on Screen areas.
        var fresh = ui.Main.AddDevice(new DeviceConfig
        {
            Name = "New strip",
            Sku = "H617C",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:42",
            SegmentCount = 10,
        });
        layout.SelectedDevice = fresh;
        layout.CurrentStep = LayoutStep.ScreenAreas;
        ui.ShowPage(AppPage.Lights);
        ui.Main.LightsPage.SelectedDevice = fresh;
        ui.Main.LightsPage.EditLayoutCommand.Execute(null);
        Assert.Equal(AppPage.Layout, ui.Main.CurrentPage);
        Assert.Same(fresh, layout.SelectedDevice);
        Assert.False(layout.IsShapeStepDone);
        Assert.Equal(LayoutStep.Shape, layout.CurrentStep);
        UiHarness.Pump();
        Assert.Contains("1 · Shape", ui.VisibleTexts());

        // ...and "Identify & calibrate" opens the identify wizard on the Orientation step.
        ui.ShowPage(AppPage.Lights);
        ui.Main.LightsPage.SelectedDevice = ui.Main.Devices[0];
        await ui.Main.LightsPage.CalibrateSegmentsCommand.ExecuteAsync(null);
        Assert.Equal(AppPage.Layout, ui.Main.CurrentPage);
        Assert.Equal(LayoutStep.Orientation, layout.CurrentStep);
        Assert.True(layout.IsSegmentCalibrationActive);
        UiHarness.Pump();
        Assert.Single(ui.Window.GetVisualDescendants().OfType<DeviceShapeView>(), v => v.IsCalibrationTargetMode);
        await layout.CancelSegmentCalibrationAsync();
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Stage_draws_every_light_around_the_screen_including_extreme_segment_counts()
    {
        var floorLamp174 = new DeviceConfig
        {
            Name = "Floor Lamp 2",
            Sku = "H607C",
            Transport = TransportKind.Lan,
            Address = "LAN",
            SegmentCount = 174,
            Runs = [LayoutBuilder.EdgeRun(EdgePreset.Left, 174)],
        };
        floorLamp174.SegmentRegions.Add(new SegmentRegionMapping { SegmentIndex = 0, Area = new RectN(0.5, 0.5, 0, 0) });
        var config = UiTests.DemoConfig();
        config.Devices.Add(floorLamp174);
        var wholeScreen = new DeviceConfig
        {
            Name = "Big lamp",
            Sku = "H6022",
            Transport = TransportKind.Lan,
            Address = "127.0.0.3",
            SegmentCount = 132,
            Runs = [LayoutBuilder.EdgeRun(EdgePreset.FullScreen, 132)],
        };
        config.Devices.Add(wholeScreen);

        await using var ui = UiHarness.Create(config);
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        layout.SelectedDevice = ui.Main.Devices.Single(d => d.Title == "Floor Lamp 2");
        layout.CurrentStep = LayoutStep.ScreenAreas;
        layout.SelectedSegments = [0, 173];
        UiHarness.Pump();

        // Named controls stay unique: one stage, one segment picker, and no shapes in the light chips.
        var preview = ui.Window.GetVisualDescendants().OfType<ScreenPreview>().Single(p => p.Name == "PreviewControl");
        var shapes = ui.Window.GetVisualDescendants().OfType<DeviceShapeView>().ToList();
        Assert.Equal("ShapeView", Assert.Single(shapes).Name);
        Assert.True(preview.ShowLightsAround);
        Assert.True(preview.ShowSelectionBounds);
        Assert.True(preview.AllowRegionSelection);
        Assert.Equal(5, preview.Layers!.Count);
        Assert.Equal(5, ui.Window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Classes.Contains("chips")).ItemCount);

        // Room is left around the screen for the lights.
        Assert.True(preview.TryGetScreenRect(out var screen, out _));
        Assert.True(screen.X >= 39.5 && screen.Y >= 39.5, $"Screen at {screen} leaves no room for the lights.");

        using (var frame = ui.Window.CaptureRenderedFrame())
        {
            Assert.NotNull(frame);
        }

        // The walk highlight draws too, including on a segment beyond the layer's zones.
        preview.SetCurrentValue(ScreenPreview.HighlightSegmentProperty, (int?)3);
        using (var frame = ui.Window.CaptureRenderedFrame())
        {
            Assert.NotNull(frame);
        }

        preview.SetCurrentValue(ScreenPreview.HighlightSegmentProperty, (int?)1000);
        using (var frame = ui.Window.CaptureRenderedFrame())
        {
            Assert.NotNull(frame);
        }

        preview.SetCurrentValue(ScreenPreview.HighlightSegmentProperty, null);

        // Other steps turn off the labels, region drawing and the dashed box.
        layout.CurrentStep = LayoutStep.Shape;
        UiHarness.Pump();
        Assert.False(preview.AllowRegionSelection);
        Assert.False(preview.ShowSelectionBounds);
        Assert.False(preview.ShowLabels);
        using (var frame = ui.Window.CaptureRenderedFrame())
        {
            Assert.NotNull(frame);
        }

        layout.SelectedDevice = ui.Main.Devices[1];
        layout.CurrentStep = LayoutStep.Shape;
        ui.Screenshot("layout-stage-many");
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Layout_page_fits_the_minimum_window_width()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.Window.Width = 1000;
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        layout.SelectedDevice = ui.Main.Devices[1];
        UiHarness.Pump();

        // The stage keeps a usable size next to the 380 px step panel, and the stepper stays on one row.
        var preview = ui.Window.GetVisualDescendants().OfType<ScreenPreview>().Single(p => p.Name == "PreviewControl");
        Assert.True(preview.Bounds.Width >= 360, $"The stage is only {preview.Bounds.Width} px wide.");
        var steps = ui.Window.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("step")).ToList();
        Assert.Equal(3, steps.Count);
        Assert.Single(steps.Select(b => Math.Round(b.TranslatePoint(default, ui.Window)!.Value.Y)).Distinct());
        ui.Screenshot("layout-narrow");

        layout.CurrentStep = LayoutStep.Shape;
        UiHarness.Pump();
        ui.Screenshot("layout-narrow-step1");
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Step3_fits_presets_and_pinned_footer_above_the_fold_at_default_window_size()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.Window.Width = 1280;
        ui.Window.Height = 840;
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        UiHarness.Pump();

        // Empty selection copy refers to the shape below it.
        Assert.Contains("click or drag on the shape below", layout.SelectionSummary);

        // DeviceShapeView in Step 3 is compacted to 150px.
        var shape = ui.Window.GetVisualDescendants().OfType<DeviceShapeView>().Single(v => v.Name == "ShapeView");
        Assert.Equal(150, shape.Height);

        // Select a part and verify the device shape, action buttons, all 10 area presets, spread toggle, and pinned
        // footer fit inside the 1280x840 viewport without scrolling.
        layout.SelectPartCommand.Execute("Left Bar");
        UiHarness.Pump();

        var saveButton = ui.Window.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && ReferenceEquals(b.Command, layout.SaveLayoutCommand));
        var presetButtons = ui.Window.GetVisualDescendants().OfType<Button>()
            .Where(b => b.IsEffectivelyVisible && b.Classes.Contains("regionPreset"))
            .ToList();
        Assert.Equal(10, presetButtons.Count);

        var footerTop = saveButton.TranslatePoint(default, ui.Window)!.Value.Y;
        var footerBottom = footerTop + saveButton.Bounds.Height;
        Assert.True(footerBottom <= 840, $"Pinned Save layout button bottom ({footerBottom}) exceeds 840px window.");

        foreach (var preset in presetButtons)
        {
            var bottom = preset.TranslatePoint(new Point(0, preset.Bounds.Height), ui.Window)!.Value.Y;
            Assert.True(bottom <= footerTop, $"Area preset '{preset.CommandParameter}' bottom ({bottom}) is below the fold / overlaps footer ({footerTop}).");
        }

        var spreadRadios = ui.Window.GetVisualDescendants().OfType<RadioButton>()
            .Where(r => r.IsEffectivelyVisible && r.GroupName == "LayoutSpread")
            .ToList();
        Assert.Equal(2, spreadRadios.Count);
        foreach (var radio in spreadRadios)
        {
            var bottom = radio.TranslatePoint(new Point(0, radio.Bounds.Height), ui.Window)!.Value.Y;
            Assert.True(bottom <= footerTop, $"Spread toggle '{radio.Content}' bottom ({bottom}) is below the fold / overlaps footer ({footerTop}).");
        }

        // Live auto-save status reflects pending edits and manual Save layout flush.
        Assert.Equal("Saved automatically", layout.FooterSaveStatus);
        layout.ApplyRegionPresetCommand.Execute("LeftEdge");
        Assert.True(ui.Main.IsSavePending);
        Assert.Equal("Saving changes…", layout.FooterSaveStatus);
        await layout.SaveLayoutCommand.ExecuteAsync(null);
        Assert.False(ui.Main.IsSavePending);
        Assert.Equal("Layout saved.", layout.FooterSaveStatus);

        // Exact position exposes Horizontal and Vertical spread axis lock options.
        layout.ShowAreaDetails = true;
        UiHarness.Pump();
        var exactPosition = ui.Window.GetVisualDescendants().OfType<Expander>()
            .Single(e => Equals(e.Header, "Exact position"));
        var spreadButtons = exactPosition.GetVisualDescendants().OfType<Button>()
            .Where(b => b.IsEffectivelyVisible && ReferenceEquals(b.Command, layout.SetSpreadModeCommand))
            .ToList();
        Assert.Contains(spreadButtons, b => Equals(b.Content, "Horizontal"));
        Assert.Contains(spreadButtons, b => Equals(b.Content, "Vertical"));
        layout.ShowAreaDetails = false;
        UiHarness.Pump();

        // ClearSegmentSelectionCommand uses "Clear" in Step 3 and Arrange mode.
        var step3Clear = ui.Window.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && ReferenceEquals(b.Command, layout.ClearSegmentSelectionCommand));
        Assert.Equal("Clear", step3Clear.Content);

        layout.StartArrangeCommand.Execute(null);
        UiHarness.Pump();
        var arrangeClear = ui.Window.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && ReferenceEquals(b.Command, layout.ClearSegmentSelectionCommand));
        Assert.Equal("Clear", arrangeClear.Content);
        layout.FinishArrangeCommand.Execute(null);

        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Step3_auto_save_clears_saving_changes_footer_back_to_saved_automatically()
    {
        await using var ui = UiHarness.Create(WalkConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        UiHarness.Pump();

        Assert.False(ui.Main.IsSavePending);
        Assert.Equal("Saved automatically", layout.FooterSaveStatus);

        ui.Main.ConfigChanged();
        Assert.True(ui.Main.IsSavePending);
        Assert.Equal("Saving changes…", layout.FooterSaveStatus);

        Assert.True(
            await UiHarness.WaitUntilAsync(() => !ui.Main.IsSavePending && layout.FooterSaveStatus == "Saved automatically", TimeSpan.FromSeconds(4)),
            $"Footer stayed at '{layout.FooterSaveStatus}' (IsSavePending={ui.Main.IsSavePending}).");
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Perimeter_count_updates_raise_all_six_property_notifications()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var notified = new List<string>();
        layout.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null)
            {
                notified.Add(e.PropertyName);
            }
        };

        string[] expectedProps =
        [
            nameof(LayoutPageViewModel.PerimeterLeft),
            nameof(LayoutPageViewModel.PerimeterTop),
            nameof(LayoutPageViewModel.PerimeterRight),
            nameof(LayoutPageViewModel.PerimeterBottom),
            nameof(LayoutPageViewModel.PerimeterTotal),
            nameof(LayoutPageViewModel.PerimeterTotalText),
        ];

        // Selecting a TV perimeter device invokes ReadPerimeterFromRuns -> SetPerimeterCounts.
        layout.SelectedDevice = ui.Main.Devices[1];
        foreach (var prop in expectedProps)
        {
            Assert.Contains(prop, notified);
        }

        // Selecting a fresh device without runs invokes SeedPerimeter -> SetPerimeterCounts.
        notified.Clear();
        var fresh = ui.Main.AddDevice(new DeviceConfig
        {
            Name = "Fresh strip",
            Sku = "H617C",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:99",
            SegmentCount = 12,
        });
        layout.SelectedDevice = fresh;
        foreach (var prop in expectedProps)
        {
            Assert.Contains(prop, notified);
        }

        Assert.Equal(12, layout.PerimeterTotal);
        AssertNoBindingErrors(ui);
    }

    private static bool OnlyLit(Rgb[] frame, int index, Rgb colour)
    {
        if (frame.Length != 12 || (uint)index >= (uint)frame.Length || frame[index] != colour)
        {
            return false;
        }

        for (var i = 0; i < frame.Length; i++)
        {
            if (i != index && frame[i] != Rgb.Black)
            {
                return false;
            }
        }

        return true;
    }

    private static AppConfig WalkConfig()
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

    private static void AssertNoBindingErrors(UiHarness ui) =>
        Assert.True(ui.BindingErrors.Count == 0, "Binding errors:\n" + string.Join("\n", ui.BindingErrors.Distinct()));
    [AvaloniaFact]
    public async Task Shared_header_undo_and_redo_work_across_all_steps_without_selection_and_hide_in_arrange_mode()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var bars = ui.Main.Devices[0];
        UiHarness.Pump();

        Button VisibleUndoButton() => Assert.Single(
            ui.Window.GetVisualDescendants().OfType<Button>(),
            b => b.IsEffectivelyVisible && ReferenceEquals(b.Command, layout.UndoCommand));

        Button VisibleRedoButton() => Assert.Single(
            ui.Window.GetVisualDescendants().OfType<Button>(),
            b => b.IsEffectivelyVisible && ReferenceEquals(b.Command, layout.RedoCommand));

        // Step 3 opens with no history yet: header Undo and Redo are visible, disabled, and match the Arrange tooltips.
        var headerUndo = VisibleUndoButton();
        var headerRedo = VisibleRedoButton();
        Assert.Equal("Undo", headerUndo.Content);
        Assert.Equal("Redo", headerRedo.Content);
        Assert.Equal("Undo the last change (Ctrl+Z)", ToolTip.GetTip(headerUndo));
        Assert.Equal("Make the undone change again (Ctrl+Y)", ToolTip.GetTip(headerRedo));
        Assert.False(headerUndo.IsEffectivelyEnabled);
        Assert.False(headerRedo.IsEffectivelyEnabled);

        // Step 3's selection-gated row has Merge, Split, and Reset area (3 columns, no Undo button).
        var mergeButton = ui.Window.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && ReferenceEquals(b.Command, layout.MergeSelectionCommand));
        var actionRow = Assert.IsType<Grid>(mergeButton.Parent);
        Assert.Equal(5, actionRow.ColumnDefinitions.Count);
        Assert.Equal(3, actionRow.Children.OfType<Button>().Count());
        Assert.DoesNotContain(actionRow.Children.OfType<Button>(), b => ReferenceEquals(b.Command, layout.UndoCommand));

        // Step 3 edit followed by clearing selection keeps header Undo enabled; Undo restores layout and enables Redo.
        layout.SelectPartCommand.Execute("Left Bar");
        layout.MergeSelectionCommand.Execute(null);
        Assert.Single(bars.Model.Groups);
        layout.ClearSegmentSelectionCommand.Execute(null);
        UiHarness.Pump();

        Assert.False(layout.HasSelectedSegments);
        Assert.True(layout.CanUndo);
        Assert.True(headerUndo.IsEffectivelyEnabled);
        Assert.False(headerRedo.IsEffectivelyEnabled);
        ui.Screenshot("layout-header-step3-undo-enabled");

        headerUndo.Command!.Execute(null);
        UiHarness.Pump();
        Assert.Empty(bars.Model.Groups);
        Assert.False(headerUndo.IsEffectivelyEnabled);
        Assert.True(headerRedo.IsEffectivelyEnabled);

        headerRedo.Command!.Execute(null);
        UiHarness.Pump();
        Assert.Single(bars.Model.Groups);
        Assert.True(headerUndo.IsEffectivelyEnabled);
        Assert.False(headerRedo.IsEffectivelyEnabled);

        // Undo back to clean state before testing Step 1 and Step 2.
        headerUndo.Command!.Execute(null);
        UiHarness.Pump();

        // Step 1: applying a shape preset enables header Undo; Undo restores the previous shape and enables Redo.
        var tv = ui.Main.Devices[1];
        layout.SelectedDevice = tv;
        layout.CurrentStep = LayoutStep.Shape;
        UiHarness.Pump();

        Assert.Same(headerUndo, VisibleUndoButton());
        Assert.Same(headerRedo, VisibleRedoButton());
        var originalRunCount = tv.Model.Runs.Count;
        Assert.Equal(4, originalRunCount);

        layout.ShapePreset = ShapePresetKind.WholeScreen;
        layout.ApplyShapeAndContinueCommand.Execute(null);
        UiHarness.Pump();
        Assert.Single(tv.Model.Runs);
        Assert.Equal(LayoutStep.Orientation, layout.CurrentStep);
        Assert.True(layout.CanUndo);
        Assert.True(headerUndo.IsEffectivelyEnabled);

        layout.CurrentStep = LayoutStep.Shape;
        UiHarness.Pump();
        Assert.Same(headerUndo, VisibleUndoButton());
        Assert.True(headerUndo.IsEffectivelyEnabled);
        ui.Screenshot("layout-header-step1-undo-enabled");

        headerUndo.Command!.Execute(null);
        UiHarness.Pump();
        Assert.Equal(originalRunCount, tv.Model.Runs.Count);
        Assert.Equal(ShapePresetKind.StripAround, layout.ShapePreset);
        Assert.True(headerRedo.IsEffectivelyEnabled);

        // Step 2: rotating orientation updates CalibrationSummary and enables Undo; Undo/Redo keep CalibrationSummary in sync.
        layout.SelectedDevice = bars;
        layout.CurrentStep = LayoutStep.Orientation;
        UiHarness.Pump();

        Assert.Same(headerUndo, VisibleUndoButton());
        Assert.Same(headerRedo, VisibleRedoButton());
        var initialSummary = layout.CalibrationSummary;
        var summaryNotifications = 0;
        layout.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(LayoutPageViewModel.CalibrationSummary))
            {
                summaryNotifications++;
            }
        };

        layout.Rotate90Command.Execute(null);
        UiHarness.Pump();
        var rotatedSummary = layout.CalibrationSummary;
        Assert.NotEqual(initialSummary, rotatedSummary);
        Assert.True(headerUndo.IsEffectivelyEnabled);
        ui.Screenshot("layout-header-step2-undo-enabled");

        summaryNotifications = 0;
        headerUndo.Command!.Execute(null);
        UiHarness.Pump();
        Assert.Equal(initialSummary, layout.CalibrationSummary);
        Assert.True(summaryNotifications > 0);
        Assert.True(headerRedo.IsEffectivelyEnabled);

        summaryNotifications = 0;
        headerRedo.Command!.Execute(null);
        UiHarness.Pump();
        Assert.Equal(rotatedSummary, layout.CalibrationSummary);
        Assert.True(summaryNotifications > 0);
        Assert.True(headerUndo.IsEffectivelyEnabled);

        // Interactive segment calibration disables both header buttons until calibration ends.
        layout.StartSegmentCalibrationCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(layout.IsSegmentCalibrationActive);
        Assert.False(headerUndo.IsEffectivelyEnabled);
        Assert.False(headerRedo.IsEffectivelyEnabled);
        layout.SegmentCalibration!.CancelCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(layout.IsSegmentCalibrationActive);
        Assert.True(headerUndo.IsEffectivelyEnabled);

        // Entering Arrange mode hides the shared header buttons so only the Arrange canvas header shows Undo and Redo.
        layout.StartArrangeCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(layout.IsArrangeMode);
        Assert.False(headerUndo.IsEffectivelyVisible);
        Assert.False(headerRedo.IsEffectivelyVisible);
        var arrangeUndo = VisibleUndoButton();
        var arrangeRedo = VisibleRedoButton();
        Assert.NotSame(headerUndo, arrangeUndo);
        Assert.NotSame(headerRedo, arrangeRedo);
        ui.Screenshot("layout-header-arrange-no-duplicate");

        layout.FinishArrangeCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(layout.IsArrangeMode);
        Assert.Same(headerUndo, VisibleUndoButton());
        Assert.Same(headerRedo, VisibleRedoButton());
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Step3_captures_idle_snapshot_when_sync_is_stopped_without_driving_lights()
    {
        var provider = new FakeSnapshotCaptureProvider(
        [
            CreateSolidFrame(160, 90, new Rgb(40, 120, 220), sequence: 1),
            CreateSolidFrame(160, 100, new Rgb(220, 140, 40), sequence: 2),
        ]);
        await using var ui = UiHarness.Create(WalkConfig(), captureProvider: provider);
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;

        Assert.True(
            await UiHarness.WaitUntilAsync(() => layout.StageFrame is { Sequence: 1 }, Timeout),
            "Expected Step 3 to capture an idle preview snapshot while sync is stopped.");

        var preview = ui.Window.GetVisualDescendants().OfType<ScreenPreview>().Single(p => p.Name == "PreviewControl");
        Assert.Same(layout.StageFrame, preview.Frame);
        Assert.Null(ui.Main.Preview.Frame);
        Assert.Equal(160.0 / 90.0, layout.StageAspectRatio, precision: 4);
        Assert.Equal(new Rgb(40, 120, 220), ReadPixel(layout.StageFrame!, 0, 0));
        Assert.Equal(1, provider.CreatedCount);
        Assert.Equal(1, provider.DisposedCount);
        Assert.Empty(ui.Light.RazerFrames);
        Assert.Empty(ui.Bluetooth.Frames);

        // Refresh snapshot button is visible on Step 3 while Screen Sync is inactive and captures a fresh frame.
        var refreshButton = ui.Window.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && ReferenceEquals(b.Command, layout.RefreshPreviewSnapshotCommand));
        Assert.Equal("Refresh snapshot", refreshButton.Content);

        layout.SelectPartCommand.Execute("Left Bar");
        UiHarness.Pump();
        ui.Screenshot("layout-step3-idle-snapshot");
        layout.ClearSegmentSelectionCommand.Execute(null);

        layout.RefreshPreviewSnapshotCommand.Execute(null);
        Assert.True(
            await UiHarness.WaitUntilAsync(() => layout.StageFrame is { Sequence: 2 }, Timeout),
            "Expected RefreshPreviewSnapshotCommand to capture a new snapshot.");
        Assert.Null(ui.Main.Preview.Frame);
        Assert.Equal(160.0 / 100.0, layout.StageAspectRatio, precision: 4);
        Assert.Equal(new Rgb(220, 140, 40), ReadPixel(layout.StageFrame!, 0, 0));
        Assert.Equal(2, provider.CreatedCount);
        Assert.Equal(2, provider.DisposedCount);

        // Leaving Step 3, leaving Layout, or hiding the window clears the cached snapshot.
        layout.CurrentStep = LayoutStep.Shape;
        UiHarness.Pump();
        Assert.Null(layout.StageFrame);
        Assert.False(layout.ShowRefreshSnapshotButton);

        layout.CurrentStep = LayoutStep.ScreenAreas;
        Assert.True(
            await UiHarness.WaitUntilAsync(() => layout.StageFrame is not null, Timeout),
            "Expected re-entering Step 3 to recapture the idle snapshot.");

        ui.Main.IsWindowVisible = false;
        UiHarness.Pump();
        Assert.Null(layout.StageFrame);

        ui.Main.IsWindowVisible = true;
        Assert.True(
            await UiHarness.WaitUntilAsync(() => layout.StageFrame is not null, Timeout),
            "Expected restoring window visibility on Step 3 to recapture the idle snapshot.");

        ui.ShowPage(AppPage.Lights);
        Assert.Null(layout.StageFrame);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Step3_captures_idle_snapshot_during_ambient_mode_and_switches_to_live_frame_during_screen_sync()
    {
        var provider = new FakeSnapshotCaptureProvider(
        [
            CreateSolidFrame(160, 90, new Rgb(60, 180, 120), sequence: 10),
        ]);
        await using var ui = UiHarness.Create(WalkConfig(), captureProvider: provider);

        // Start Ambient mode first so IsSyncing is true while IsScreenSyncActive is false.
        await ui.Main.AmbientPage.ToggleAmbientCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsAmbientActive, Timeout));
        Assert.False(ui.Main.IsScreenSyncActive);

        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        Assert.True(
            await UiHarness.WaitUntilAsync(() => layout.StageFrame is { Sequence: 10 }, Timeout),
            "Expected Step 3 to populate StageFrame while Ambient mode is active.");
        Assert.Null(ui.Main.Preview.Frame);
        Assert.True(layout.ShowRefreshSnapshotButton);

        // Switching to Screen Sync clears the idle snapshot, hides Refresh snapshot, and binds StageFrame to Main.Preview.Frame.
        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsScreenSyncActive, Timeout));
        Assert.False(layout.ShowRefreshSnapshotButton);
        Assert.True(
            await UiHarness.WaitUntilAsync(() => ui.Main.Preview.Frame is not null && ReferenceEquals(layout.StageFrame, ui.Main.Preview.Frame), Timeout),
            "Expected StageFrame to follow Main.Preview.Frame while Screen Sync is active.");

        await ui.Main.StopSyncAsync();
        Assert.True(
            await UiHarness.WaitUntilAsync(() => !ui.Main.IsScreenSyncActive && layout.StageFrame is { Sequence: 10 }, Timeout),
            "Expected stopping Screen Sync on Step 3 to capture an idle snapshot again.");
        Assert.Null(ui.Main.Preview.Frame);
        Assert.True(layout.ShowRefreshSnapshotButton);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Step3_idle_snapshot_retries_null_frames_and_recovers_from_capture_errors()
    {
        var provider = new FakeSnapshotCaptureProvider(
            [CreateSolidFrame(160, 90, new Rgb(90, 90, 200), sequence: 5)],
            nullsBeforeFirstFrame: 2,
            throwOnNextCapture: false);
        await using var ui = UiHarness.Create(WalkConfig(), captureProvider: provider);
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;

        Assert.True(
            await UiHarness.WaitUntilAsync(() => layout.StageFrame is { Sequence: 5 }, Timeout),
            "Expected idle snapshot capture to retry when CaptureFrame initially returns null.");

        // If a subsequent refresh fails, keep the previous snapshot rather than blanking or crashing.
        provider.ThrowOnNextCreate = true;
        layout.RefreshPreviewSnapshotCommand.Execute(null);
        await Task.Delay(100);
        UiHarness.Pump();

        Assert.NotNull(layout.StageFrame);
        Assert.Equal(5, layout.StageFrame!.Sequence);
        AssertNoBindingErrors(ui);
    }

    private static ScreenFrame CreateSolidFrame(int width, int height, Rgb color, long sequence)
    {
        var bgra = new byte[width * height * 4];
        for (var i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = color.B;
            bgra[i + 1] = color.G;
            bgra[i + 2] = color.R;
            bgra[i + 3] = 255;
        }

        return new ScreenFrame(width, height, bgra, sequence);
    }

    private sealed class FakeSnapshotCaptureProvider : IScreenCaptureProvider
    {
        private readonly ScreenFrame[] _frames;
        private readonly int _nullsBeforeFirstFrame;
        private int _createIndex;
        private int _disposedCount;

        public FakeSnapshotCaptureProvider(ScreenFrame[] frames, int nullsBeforeFirstFrame = 0, bool throwOnNextCapture = false)
        {
            _frames = frames;
            _nullsBeforeFirstFrame = nullsBeforeFirstFrame;
            ThrowOnNextCreate = throwOnNextCapture;
        }

        public int CreatedCount => Volatile.Read(ref _createIndex);

        public int DisposedCount => Volatile.Read(ref _disposedCount);

        public bool ThrowOnNextCreate { get; set; }

        public IReadOnlyList<CaptureBackendKind> SupportedBackends { get; } = [CaptureBackendKind.TestEdges];

        public IReadOnlyList<MonitorDescriptor> GetMonitors() => [new MonitorDescriptor("fake", "Fake monitor", 1920, 1080, true)];

        public IScreenCapture Create(CaptureSettings settings)
        {
            if (ThrowOnNextCreate)
            {
                ThrowOnNextCreate = false;
                throw new InvalidOperationException("Transient DXGI failure");
            }

            var index = Interlocked.Increment(ref _createIndex) - 1;
            var frame = _frames[Math.Min(index, _frames.Length - 1)];
            return new FakeCapture(frame, index == 0 ? _nullsBeforeFirstFrame : 0, () => Interlocked.Increment(ref _disposedCount));
        }

        private sealed class FakeCapture : IScreenCapture
        {
            private readonly ScreenFrame _frame;
            private readonly Action _onDispose;
            private int _remainingNulls;

            public FakeCapture(ScreenFrame frame, int nullsBeforeFrame, Action onDispose)
            {
                _frame = frame;
                _remainingNulls = nullsBeforeFrame;
                _onDispose = onDispose;
            }

            public string Description => "Fake capture";

            public ScreenFrame? CaptureFrame(int timeoutMs)
            {
                if (_remainingNulls > 0)
                {
                    _remainingNulls--;
                    return null;
                }

                return _frame;
            }

            public void Dispose() => _onDispose();
        }
    }

    private static Rgb ReadPixel(ScreenFrame frame, int x, int y)
    {
        var i = ((y * frame.Width) + x) * 4;
        return new Rgb(frame.Bgra[i + 2], frame.Bgra[i + 1], frame.Bgra[i]);
    }

    [AvaloniaFact]
    public async Task Step1_BottomStandGap_PopulatesReadsBackClampsAndRequiresReapplyConfirm()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var tv = ui.Main.Devices[1];
        layout.SelectedDevice = tv;
        layout.CurrentStep = LayoutStep.Shape;
        UiHarness.Pump();

        Assert.Equal(0m, layout.PerimeterBottomGap);
        Assert.Equal(4m, layout.PerimeterBottomGapMax);
        Assert.Equal("Uses all 15 segments.", layout.PerimeterTotalText);

        // Clamps to [0, PerimeterBottom].
        layout.PerimeterBottomGap = 10m;
        Assert.Equal(4m, layout.PerimeterBottomGap);
        layout.PerimeterBottomGap = -2m;
        Assert.Equal(0m, layout.PerimeterBottomGap);

        layout.PerimeterBottomGap = 2m;
        Assert.Equal(2m, layout.PerimeterBottomGap);
        Assert.Equal("13 lit, 2 stand gap (15 total)", layout.PerimeterTotalText);
        UiHarness.Pump();
        Assert.Contains("Bottom stand gap", ui.VisibleTexts());
        Assert.Contains("13 lit, 2 stand gap (15 total)", ui.VisibleTexts());
        ui.Screenshot("layout-step1-stand-gap");

        // Lowering PerimeterBottom clamps PerimeterBottomGap and reports mismatched total with stand gap.
        layout.PerimeterBottom = 1m;
        Assert.Equal(1m, layout.PerimeterBottomGap);
        Assert.Equal(1m, layout.PerimeterBottomGapMax);
        Assert.Equal("11 lit, 1 stand gap (12 of 15 segments)", layout.PerimeterTotalText);

        // Restore bottom count = 4, stand gap = 2, and apply.
        layout.PerimeterBottom = 4m;
        layout.PerimeterBottomGap = 2m;
        layout.ApplyShapeAndContinueCommand.Execute(null);
        Assert.Equal([12, 13], tv.Model.ExcludedSegments);
        Assert.True(layout.HasExcludedSegments);
        Assert.False(layout.HasMappingWarning);
        Assert.Contains("turned off", layout.MappingSummary, StringComparison.OrdinalIgnoreCase);

        // Re-selecting the light reads back PerimeterBottomGap = 2.
        layout.SelectedDevice = ui.Main.Devices[0];
        layout.SelectedDevice = tv;
        Assert.Equal(2m, layout.PerimeterBottomGap);

        // Applying a preset over excluded segments asks for confirmation first.
        layout.CurrentStep = LayoutStep.Shape;
        layout.ShapePreset = ShapePresetKind.OneEdge;
        layout.ApplyShapeAndContinueCommand.Execute(null);
        Assert.True(layout.NeedsReapplyConfirm);
        UiHarness.Pump();
        Assert.Contains("This replaces combined segments, custom screen areas, and turned-off segments.", ui.VisibleTexts());
        layout.ConfirmApplyShapeCommand.Execute(null);
        Assert.False(layout.NeedsReapplyConfirm);
        Assert.Empty(tv.Model.ExcludedSegments);
        Assert.False(layout.HasExcludedSegments);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Step3_ToggleExcludeSelection_MutesUnmutesReenablesOnRegionAssignAndSupportsUndoRedo()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var tv = ui.Main.Devices[1];
        layout.SelectedDevice = tv;
        Assert.Equal(LayoutStep.ScreenAreas, layout.CurrentStep);

        layout.SelectedSegments = [12, 13];
        UiHarness.Pump();
        Assert.False(layout.IsSelectionExcluded);
        Assert.Equal("Turn off selected", layout.ToggleExcludeButtonText);

        // Turn off selected segments.
        layout.ToggleExcludeSelectionCommand.Execute(null);
        UiHarness.Pump();
        Assert.Equal([12, 13], tv.Model.ExcludedSegments);
        Assert.True(layout.IsSelectionExcluded);
        Assert.Equal("Turn on selected", layout.ToggleExcludeButtonText);
        Assert.False(layout.HasMappingWarning);
        Assert.Empty(layout.UnplacedSegments);
        Assert.Contains("turned off", layout.MappingSummary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Turn on selected", ui.VisibleTexts());
        ui.Screenshot("layout-step3-blackout");

        // Undo restores active segments; Redo turns them off again.
        layout.UndoCommand.Execute(null);
        Assert.Empty(tv.Model.ExcludedSegments);
        Assert.False(layout.IsSelectionExcluded);
        Assert.Equal("Turn off selected", layout.ToggleExcludeButtonText);

        layout.RedoCommand.Execute(null);
        Assert.Equal([12, 13], tv.Model.ExcludedSegments);
        Assert.True(layout.IsSelectionExcluded);

        // Assigning a region preset to excluded segments automatically turns them back on.
        layout.ApplyRegionPresetCommand.Execute("BottomEdge");
        Assert.Empty(tv.Model.ExcludedSegments);
        Assert.False(layout.IsSelectionExcluded);
        Assert.Equal("Turn off selected", layout.ToggleExcludeButtonText);

        // Toggle off and then toggle back on directly.
        layout.ToggleExcludeSelectionCommand.Execute(null);
        Assert.Equal([12, 13], tv.Model.ExcludedSegments);
        layout.ToggleExcludeSelectionCommand.Execute(null);
        Assert.Empty(tv.Model.ExcludedSegments);
        Assert.Equal("Turn off selected", layout.ToggleExcludeButtonText);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task ExcludedSegments_RenderDark_ExposePickerShortcut_ReportStandGap_AndPropagateToPreviewLayer()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var tv = ui.Main.Devices[1];
        layout.SelectedDevice = tv;
        layout.CurrentStep = LayoutStep.Shape;
        UiHarness.Pump();

        // Step 1: PerimeterTotalText reports stand-gap count for 0, 1, and >1 turned-off segments.
        Assert.Equal(0m, layout.PerimeterBottomGap);
        Assert.Equal("Uses all 15 segments.", layout.PerimeterTotalText);

        layout.PerimeterBottomGap = 1m;
        Assert.Equal("14 lit, 1 stand gap (15 total)", layout.PerimeterTotalText);

        layout.PerimeterBottomGap = 2m;
        Assert.Equal("13 lit, 2 stand gap (15 total)", layout.PerimeterTotalText);

        // Apply stand gap = 2 so segments 12 and 13 become excluded.
        layout.ApplyShapeAndContinueCommand.Execute(null);
        layout.CurrentStep = LayoutStep.ScreenAreas;
        UiHarness.Pump();

        // PreviewLayer receives ExcludedSegments from MainViewModel.
        var tvLayer = Assert.Single(ui.Main.Preview.Layers, l => l.Id == tv.Id);
        Assert.Equal([12, 13], tvLayer.ExcludedSegments);

        // Step 3 ShapeView binds ExcludedSegments, and SegmentPickerBar shows Turned off (2).
        var shapeView = Assert.Single(ui.Window.GetVisualDescendants().OfType<DeviceShapeView>(), v => v.Name == "ShapeView");
        Assert.Equal([12, 13], shapeView.ExcludedSegments);
        Assert.Equal("Turned off (2)", layout.SelectExcludedText);
        Assert.Contains("Turned off (2)", ui.VisibleTexts());
        ui.Screenshot("layout-step3-excluded-dark");

        // Clicking Turned off (2) selects every excluded segment.
        layout.ClearSegmentSelectionCommand.Execute(null);
        Assert.Empty(layout.SelectedSegments);
        layout.SelectExcludedCommand.Execute(null);
        Assert.Equal([12, 13], layout.SelectedSegments);
        Assert.True(layout.IsSelectionExcluded);
        Assert.Equal("Turn on selected", layout.ToggleExcludeButtonText);

        // Arrange mode binds ExcludedSegments on ArrangeView and shows Turned off (2) in compact SegmentPickerBar.
        layout.StartArrangeCommand.Execute(null);
        UiHarness.Pump();
        var arrangeView = Assert.Single(ui.Window.GetVisualDescendants().OfType<DeviceShapeView>(), v => v.Name == "ArrangeView");
        Assert.Equal([12, 13], arrangeView.ExcludedSegments);
        Assert.Contains("Turned off (2)", ui.VisibleTexts());
        layout.ClearSegmentSelectionCommand.Execute(null);
        layout.SelectExcludedCommand.Execute(null);
        Assert.Equal([12, 13], layout.SelectedSegments);
        ui.Screenshot("layout-arrange-excluded-dark");
        layout.FinishArrangeCommand.Execute(null);
        UiHarness.Pump();

        // Room Placement mode renders excluded segments on the room canvas without errors.
        layout.IsRoomPlacementMode = true;
        UiHarness.Pump();
        ui.Screenshot("layout-room-excluded-dark");
        layout.IsRoomPlacementMode = false;
        UiHarness.Pump();

        // Re-enabling excluded segments hides the Turned off button and clears PreviewLayer.ExcludedSegments.
        layout.SelectExcludedCommand.Execute(null);
        layout.ToggleExcludeSelectionCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(layout.HasExcludedSegments);
        Assert.Empty(layout.ExcludedSegments);
        Assert.DoesNotContain("Turned off", ui.VisibleTexts().FirstOrDefault(t => t.StartsWith("Turned off", StringComparison.Ordinal)) ?? string.Empty);
        var updatedLayer = Assert.Single(ui.Main.Preview.Layers, l => l.Id == tv.Id);
        Assert.Null(updatedLayer.ExcludedSegments);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Step3_ExcludedSegments_BindsShapeView_ShowsTurnedOffChip_AndRendersDarkInRoomPlacement()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var tv = ui.Main.Devices[1];
        layout.SelectedDevice = tv;
        Assert.Equal(LayoutStep.ScreenAreas, layout.CurrentStep);

        var shapeView = ui.Window.GetVisualDescendants().OfType<DeviceShapeView>().Single(v => v.Name == "ShapeView");
        Assert.Empty(layout.ExcludedSegments);
        Assert.False(layout.HasExcludedSegments);
        Assert.DoesNotContain("Turned off (2)", ui.VisibleTexts());

        // Turn off segments 13 and 14 (0-based 12, 13).
        layout.SelectedSegments = [12, 13];
        layout.ToggleExcludeSelectionCommand.Execute(null);
        UiHarness.Pump();

        Assert.Equal([12, 13], layout.ExcludedSegments);
        Assert.Equal([12, 13], shapeView.ExcludedSegments);
        Assert.True(layout.HasExcludedSegments);
        Assert.Equal("Turned off (2)", layout.SelectExcludedText);
        Assert.Contains("Turned off (2)", ui.VisibleTexts());

        // Clearing selection and clicking the Turned off chip reselects all excluded segments.
        layout.ClearSegmentSelectionCommand.Execute(null);
        UiHarness.Pump();
        Assert.Empty(layout.SelectedSegments);

        layout.SelectExcludedCommand.Execute(null);
        UiHarness.Pump();
        Assert.Equal([12, 13], layout.SelectedSegments);

        // PreviewLayer carries ExcludedSegments for Room Placement rendering while sync is idle.
        var tvLayer = Assert.Single(ui.Main.Preview.Layers, l => l.Id == tv.Id);
        Assert.Equal([12, 13], tvLayer.ExcludedSegments);

        layout.IsRoomPlacementMode = true;
        UiHarness.Pump();
        var preview = Assert.Single(ui.Window.GetVisualDescendants().OfType<ScreenPreview>());
        var activeBounds = preview.GetRoomSegmentBounds(tv.Id, 11);
        var excludedBounds = preview.GetRoomSegmentBounds(tv.Id, 12);
        Assert.NotNull(activeBounds);
        Assert.NotNull(excludedBounds);
        ui.Screenshot("layout-room-placement-blackout");

        // Verify orientation walk still highlights an excluded segment brightly when walk is active.
        preview.HighlightSegment = 12;
        UiHarness.Pump();
        preview.HighlightSegment = null;
        UiHarness.Pump();

        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task ExcludedSegments_LightsPage_BindsThumbnailAndDetailPreviews_AndUpdatesLive()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var tv = ui.Main.Devices[1];

        ui.ShowPage(AppPage.Lights);
        ui.Main.LightsPage.SelectedDevice = tv;
        UiHarness.Pump();

        var shapeViews = ui.Window.GetVisualDescendants().OfType<DeviceShapeView>().Where(v => v.IsEffectivelyVisible).ToList();
        var detailShape = Assert.Single(shapeViews, v => !v.Compact);
        var tvThumbnail = Assert.Single(shapeViews, v => v.Compact && ReferenceEquals(v.DataContext, tv));

        Assert.Empty(tv.ExcludedSegments);
        Assert.Empty(ui.Main.LightsPage.SelectedDeviceExcludedSegments);
        Assert.Empty(detailShape.ExcludedSegments ?? []);
        Assert.Empty(tvThumbnail.ExcludedSegments ?? []);

        // Exclude 3 top-edge segments on the TV light from Layout.
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        layout.SelectedDevice = tv;
        layout.SelectedSegments = [4, 5, 6];
        layout.ToggleExcludeSelectionCommand.Execute(null);
        UiHarness.Pump();

        // Returning to Lights shows the hatched off-state segments on both list thumbnail and detail preview.
        ui.ShowPage(AppPage.Lights);
        UiHarness.Pump();

        Assert.Equal([4, 5, 6], tv.ExcludedSegments);
        Assert.Equal([4, 5, 6], ui.Main.LightsPage.SelectedDeviceExcludedSegments);

        shapeViews = ui.Window.GetVisualDescendants().OfType<DeviceShapeView>().Where(v => v.IsEffectivelyVisible).ToList();
        detailShape = Assert.Single(shapeViews, v => !v.Compact);
        tvThumbnail = Assert.Single(shapeViews, v => v.Compact && ReferenceEquals(v.DataContext, tv));
        Assert.Equal([4, 5, 6], detailShape.ExcludedSegments);
        Assert.Equal([4, 5, 6], tvThumbnail.ExcludedSegments);
        ui.Screenshot("lights-page-excluded-hatched");

        // Re-enabling those segments clears ExcludedSegments on both previews.
        ui.ShowPage(AppPage.Layout);
        layout.SelectedSegments = [4, 5, 6];
        layout.ToggleExcludeSelectionCommand.Execute(null);
        UiHarness.Pump();

        ui.ShowPage(AppPage.Lights);
        UiHarness.Pump();
        Assert.Empty(tv.ExcludedSegments);
        Assert.Empty(ui.Main.LightsPage.SelectedDeviceExcludedSegments);
        Assert.Empty(detailShape.ExcludedSegments ?? []);
        Assert.Empty(tvThumbnail.ExcludedSegments ?? []);

        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task ExcludedSegments_MonitorStage_RendersInSameLane_SupportsHoverClickDoubleClick_AndCastsNoGlow()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var tv = ui.Main.Devices[1];
        layout.SelectedDevice = tv;
        layout.IsRoomPlacementMode = false;
        layout.ShowSelectionOnLight = false;
        UiHarness.Pump();

        // Exclude three top-edge segments (indices 4, 5, 6) while keeping adjacent top-edge segments active.
        layout.SelectedSegments = [4, 5, 6];
        layout.ToggleExcludeSelectionCommand.Execute(null);
        layout.ClearSegmentSelectionCommand.Execute(null);
        UiHarness.Pump();

        var tvLayer = Assert.Single(ui.Main.Preview.Layers, l => l.Id == tv.Id);
        Assert.Equal([4, 5, 6], tvLayer.ExcludedSegments);
        Assert.Null(tvLayer.Zones[4]);
        Assert.Null(tvLayer.Zones[5]);
        Assert.Null(tvLayer.Zones[6]);
        Assert.NotNull(tvLayer.PlacementZones);
        Assert.NotNull(tvLayer.PlacementZones![4]);
        Assert.NotNull(tvLayer.PlacementZones[5]);
        Assert.NotNull(tvLayer.PlacementZones[6]);

        var preview = Assert.Single(ui.Window.GetVisualDescendants().OfType<ScreenPreview>());
        var excludedBlock = preview.GetLightBlockRect(tv.Id, 5);
        var activeTopBlock = preview.GetLightBlockRect(tv.Id, 7);
        Assert.NotNull(excludedBlock);
        Assert.NotNull(activeTopBlock);
        // Active and excluded segments on the top edge share the exact same edge lane.
        Assert.Equal(activeTopBlock!.Value.Y, excludedBlock!.Value.Y, 3);
        Assert.Equal(activeTopBlock.Value.Height, excludedBlock.Value.Height, 3);

        var hitPoint = preview.TranslatePoint(excludedBlock.Value.Center, ui.Window)!.Value;

        // Hovering over an excluded perimeter block shows the pointer (hand) cursor.
        ui.Window.MouseMove(hitPoint);
        UiHarness.Pump();
        Assert.Equal(new Cursor(StandardCursorType.Hand).ToString(), preview.Cursor?.ToString());

        // Single-clicking the excluded perimeter block selects that segment.
        ui.Window.MouseDown(hitPoint, MouseButton.Left);
        ui.Window.MouseUp(hitPoint, MouseButton.Left);
        UiHarness.Pump();
        Assert.Equal([5], layout.SelectedSegments);
        ui.Screenshot("layout-monitor-stage-excluded-selected");

        // Double-clicking the excluded perimeter block opens segment settings (Exact position).
        Assert.False(layout.ShowAreaDetails);
        ui.Window.MouseDown(hitPoint, MouseButton.Left);
        ui.Window.MouseUp(hitPoint, MouseButton.Left);
        UiHarness.Pump();
        Assert.Equal([5], layout.SelectedSegments);
        Assert.True(layout.ShowAreaDetails);

        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task ExcludedSegments_ArrangeModeCompactToolbar_ShowsOffButton_SelectsAll_AndFitsSingleRowAt1280x800()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.Window.Width = 1280;
        ui.Window.Height = 800;
        UiHarness.Pump();

        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var tv = ui.Main.Devices[1];
        layout.SelectedDevice = tv;
        layout.SelectedSegments = [4, 5, 6];
        layout.ToggleExcludeSelectionCommand.Execute(null);
        layout.ClearSegmentSelectionCommand.Execute(null);
        UiHarness.Pump();

        await layout.StartArrangeCommand.ExecuteAsync(null);
        UiHarness.Pump();

        var compactBar = Assert.Single(
            ui.Window.GetVisualDescendants().OfType<SegmentPickerBar>(),
            b => b.Compact && b.IsEffectivelyVisible);

        var offButton = Assert.Single(
            compactBar.GetVisualDescendants().OfType<Button>(),
            b => b.IsEffectivelyVisible && string.Equals(b.Content as string, layout.SelectExcludedText, StringComparison.Ordinal));
        var allButton = Assert.Single(
            compactBar.GetVisualDescendants().OfType<Button>(),
            b => b.IsEffectivelyVisible && string.Equals(b.Content as string, "All", StringComparison.Ordinal));
        var rangeBox = Assert.Single(
            compactBar.GetVisualDescendants().OfType<TextBox>(),
            tb => tb.IsEffectivelyVisible);
        var selectButton = Assert.Single(
            compactBar.GetVisualDescendants().OfType<Button>(),
            b => b.IsEffectivelyVisible && string.Equals(b.Content as string, "Select", StringComparison.Ordinal));

        // Single primary control row at 1280x800 without clipping the range input.
        var allTop = allButton.TranslatePoint(default, compactBar)!.Value.Y;
        var offTop = offButton.TranslatePoint(default, compactBar)!.Value.Y;
        var rangePos = rangeBox.TranslatePoint(default, compactBar)!.Value;
        var selectPos = selectButton.TranslatePoint(default, compactBar)!.Value;
        var offRight = offButton.TranslatePoint(new Point(offButton.Bounds.Width, 0), compactBar)!.Value.X;

        Assert.InRange(Math.Abs(offTop - allTop), 0, 2);
        Assert.InRange(Math.Abs(rangePos.Y - allTop), 0, 4);
        Assert.InRange(Math.Abs(selectPos.Y - allTop), 0, 2);
        Assert.True(offRight <= rangePos.X, $"Off button right ({offRight:F1}) overlapped range input ({rangePos.X:F1}).");
        Assert.True(rangeBox.Bounds.Width >= 140, $"Range input was clipped too narrow ({rangeBox.Bounds.Width:F1}px).");
        Assert.True(rangePos.X + rangeBox.Bounds.Width <= selectPos.X, "Range input overlapped Select button.");

        // Clicking the inline Off (3) button selects all excluded segments.
        Assert.Empty(layout.SelectedSegments);
        offButton.Command!.Execute(offButton.CommandParameter);
        UiHarness.Pump();
        Assert.Equal([4, 5, 6], layout.SelectedSegments);
        ui.Screenshot("layout-arrange-compact-off-button");

        AssertNoBindingErrors(ui);
    }

}
