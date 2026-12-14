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

    [AvaloniaFact]
    public async Task Arrange_tools_lay_segments_out_on_the_grid_and_every_step_can_be_undone()
    {
        await using var ui = UiHarness.Create(BarsConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var bars = ui.Main.Devices[0];
        layout.SelectedDevice = bars;
        layout.ShowSelectionOnLight = false;
        Assert.False(layout.CanUndo);

        await layout.StartArrangeCommand.ExecuteAsync(null);
        UiHarness.Pump();
        var grid = bars.Model.CustomLayout!.Grid;
        var view = Assert.IsType<DeviceShapeView>(ArrangeView(ui));
        Assert.Equal((grid.Columns, grid.Rows), (layout.ArrangeGridColumns, layout.ArrangeGridRows));
        Assert.Equal((grid.Columns, grid.Rows), (view.GridColumns, view.GridRows));
        Assert.Equal($"{grid.Columns} × {grid.Rows}", layout.GridSizeText);
        Assert.True(view.SnapToGrid);
        Assert.True(layout.CanUndo);
        var texts = ui.VisibleTexts().ToList();
        foreach (var expected in new[] { "Place by lighting…", "Row →", "Column ↑", "Mirror ↔", "Turn 90°", "Repeat for next segments", "Snap to grid", "Tidy onto the grid", "Undo", "Redo" })
        {
            Assert.Contains(expected, texts);
        }

        ui.Screenshot("layout-arrange-tools");

        // Typed segment numbers pick segments; numbers the light doesn't have are refused, saying why.
        layout.SegmentRangeText = "1-40";
        layout.SelectRangeCommand.Execute(null);
        Assert.Equal("Segments go from 1 to 12.", layout.RangeError);
        Assert.Empty(layout.SelectedSegments);
        layout.SegmentRangeText = "6 to 1";
        Assert.False(layout.HasRangeError);
        layout.SelectRangeCommand.Execute(null);
        Assert.Equal([0, 1, 2, 3, 4, 5], layout.SelectedSegments);
        Assert.Equal("1–6", layout.SegmentRangeText);

        // In number order: a grid cell each, left to right, from where they were.
        var before = Bounds(bars);
        layout.ArrangeInLineCommand.Execute("LeftToRight");
        var row = Bounds(bars);
        for (var i = 0; i < 6; i++)
        {
            Assert.Equal(row[0].Y, row[i].Y, 6);
            Assert.Equal(row[0].X + (i * grid.CellWidth), row[i].X, 6);
            Assert.Equal(grid.CellWidth * ArrangeGrid.TileFill, row[i].W, 6);
        }

        Assert.Equal(before.Skip(6), row.Skip(6));
        Assert.StartsWith("Segments 1–6 run left to right", layout.ArrangeStatus);

        // Ctrl+Z undoes it and Ctrl+Y does it again.
        view.Focus();
        ui.Window.KeyPress(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
        UiHarness.Pump();
        Assert.Equal(before, Bounds(bars));
        Assert.True(layout.CanRedo);
        ui.Window.KeyPress(Key.Y, RawInputModifiers.Control, PhysicalKey.Y, "y");
        UiHarness.Pump();
        Assert.Equal(row, Bounds(bars));
        Assert.False(layout.CanRedo);

        // Mirror: the numbers run the other way.
        layout.MirrorSelectionCommand.Execute("Horizontal");
        var mirrored = Bounds(bars);
        for (var i = 0; i < 6; i++)
        {
            Assert.Equal(row[5 - i].X, mirrored[i].X, 6);
        }

        // Repeat: the next six take the same shape beside them, and are picked so the next press does the ones after.
        layout.RepeatShapeCommand.Execute(null);
        Assert.Equal([6, 7, 8, 9, 10, 11], layout.SelectedSegments);
        var repeated = Bounds(bars);
        var dx = repeated[6].X - mirrored[0].X;
        var dy = repeated[6].Y - mirrored[0].Y;
        Assert.True(Math.Abs(dx) > 1e-6 || Math.Abs(dy) > 1e-6);
        for (var i = 0; i < 6; i++)
        {
            Assert.Equal(mirrored[i].X + dx, repeated[i + 6].X, 6);
            Assert.Equal(mirrored[i].Y + dy, repeated[i + 6].Y, 6);
        }

        Assert.StartsWith("Segments 7–12 are laid out like 1–6 now.", layout.ArrangeStatus);
        layout.RepeatShapeCommand.Execute(null);
        Assert.Equal("There are no segments after these to lay out the same way.", layout.ArrangeStatus);
        Assert.Equal(repeated, Bounds(bars));

        // Turn: the row becomes a column.
        layout.TurnSelectionCommand.Execute(null);
        var turned = Bounds(bars);
        for (var i = 6; i < 12; i++)
        {
            Assert.Equal(turned[6].X + (turned[6].W / 2), turned[i].X + (turned[i].W / 2), 6);
        }

        Assert.Equal(6, turned.Skip(6).Select(b => Math.Round(b.Y, 6)).Distinct().Count());

        // Tidy: with nothing picked, every segment gets a grid cell of its own.
        layout.ClearSegmentSelectionCommand.Execute(null);
        layout.TidyToGridCommand.Execute(null);
        var tidy = Bounds(bars);
        Assert.Equal(12, tidy.Select(grid.CellOf).Distinct().Count());
        Assert.All(tidy, b => AssertClose(grid.Tile(grid.CellOf(b).Column, grid.CellOf(b).Row), b));

        // Finer and coarser cells are kept with the arrangement.
        layout.FinerGridCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(layout.ArrangeGridRows > grid.Rows);
        Assert.Equal(layout.ArrangeGridRows, view.GridRows);
        Assert.Equal(layout.ArrangeGridRows, bars.Model.CustomLayout!.GridRows);
        layout.CoarserGridCommand.Execute(null);
        layout.CoarserGridCommand.Execute(null);
        Assert.True(layout.ArrangeGridRows < grid.Rows);

        // Undo walks all the way back to before arranging, which ends arrange mode; Redo brings everything back.
        var undone = 0;
        while (layout.CanUndo)
        {
            layout.UndoCommand.Execute(null);
            undone++;
        }

        Assert.Equal(9, undone);
        Assert.Null(bars.Model.CustomLayout);
        Assert.False(layout.IsArrangeMode);
        Assert.Equal(DeviceShapeKind.DualLightBars, layout.DeviceLayout!.Shape);
        while (layout.CanRedo)
        {
            layout.RedoCommand.Execute(null);
        }

        Assert.Equal(tidy, Bounds(bars));
        Assert.True(bars.Model.CustomLayout!.Grid.Rows < grid.Rows);
        Assert.Equal(DeviceShapeKind.Custom, layout.DeviceLayout!.Shape);

        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Tiles_dropped_on_each_other_swap_places_and_arrow_keys_nudge_them_a_cell_at_a_time()
    {
        await using var ui = UiHarness.Create(BarsConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var bars = ui.Main.Devices[0];
        layout.SelectedDevice = bars;
        layout.ShowSelectionOnLight = false;
        await layout.StartArrangeCommand.ExecuteAsync(null);
        UiHarness.Pump();
        var view = Assert.IsType<DeviceShapeView>(ArrangeView(ui));
        var grid = bars.Model.CustomLayout!.Grid;

        // Start from all twelve in a row.
        layout.SelectAllSegmentsCommand.Execute(null);
        layout.ArrangeInLineCommand.Execute("LeftToRight");
        layout.ClearSegmentSelectionCommand.Execute(null);
        UiHarness.Pump();
        var start = Bounds(bars);
        var cell = view.GetCanvasPoint(grid.CellWidth, grid.CellHeight)!.Value - view.GetCanvasPoint(0, 0)!.Value;

        // A tile dropped on another swaps places with it.
        DragAcross(ui.Window, view, view.GetNodeRenderRect(2)!.Value.Center, view.GetNodeRenderRect(5)!.Value.Center);
        var swapped = Bounds(bars);
        Assert.Equal(start[5], swapped[2]);
        Assert.Equal(start[2], swapped[5]);
        Assert.Equal([2], layout.SelectedSegments);
        Assert.Equal("Segments 3 and 6 swapped places.", layout.ArrangeStatus);

        // Dropped on empty canvas, it lands on whole grid cells.
        var tile = view.GetNodeRenderRect(8)!.Value;
        DragAcross(ui.Window, view, tile.Center, tile.Center + new Point(cell.X * 0.3, cell.Y * 3.4));
        var snapped = bars.Model.CustomLayout!.Nodes[8].Bounds;
        Assert.Equal(start[8].X, snapped.X, 6);
        Assert.Equal(start[8].Y + (3 * grid.CellHeight), snapped.Y, 6);

        // With snapping off, it goes exactly where it is dropped.
        layout.SnapToGrid = false;
        UiHarness.Pump();
        Assert.False(view.SnapToGrid);
        tile = view.GetNodeRenderRect(9)!.Value;
        DragAcross(ui.Window, view, tile.Center, tile.Center + new Point(cell.X * 0.3, cell.Y * 2.4));
        var free = bars.Model.CustomLayout!.Nodes[9].Bounds;
        Assert.Equal(start[9].X + (grid.CellWidth * 0.3), free.X, 3);
        Assert.Equal(start[9].Y + (grid.CellHeight * 2.4), free.Y, 3);
        layout.SnapToGrid = true;

        // Arrow keys nudge the picked tiles a cell (Shift: a quarter of one); a run of nudges is one undo step.
        Click(ui.Window, view, view.GetNodeRenderRect(0)!.Value.Center);
        Assert.Equal([0], layout.SelectedSegments);
        Assert.True(view.IsFocused);
        var at = bars.Model.CustomLayout!.Nodes[0].Bounds;
        ui.Window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
        ui.Window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
        ui.Window.KeyPress(Key.Right, RawInputModifiers.Shift, PhysicalKey.ArrowRight, null);
        UiHarness.Pump();
        var nudged = bars.Model.CustomLayout!.Nodes[0].Bounds;
        Assert.Equal(at.Y + (2 * grid.CellHeight), nudged.Y, 6);
        Assert.Equal(at.X + (grid.CellWidth / 4), nudged.X, 6);
        layout.UndoCommand.Execute(null);
        Assert.Equal(at, bars.Model.CustomLayout!.Nodes[0].Bounds);
        Assert.Equal(free, bars.Model.CustomLayout.Nodes[9].Bounds);

        // Esc picks nothing; Ctrl+A picks everything.
        ui.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        Assert.Empty(layout.SelectedSegments);
        ui.Window.KeyPress(Key.A, RawInputModifiers.Control, PhysicalKey.A, "a");
        Assert.Equal(Enumerable.Range(0, 12), layout.SelectedSegments);

        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Placing_by_lighting_lights_each_segment_in_turn_and_puts_it_where_it_is_clicked()
    {
        await using var ui = UiHarness.Create(BarsConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var bars = ui.Main.Devices[0];
        layout.SelectedDevice = bars;
        await layout.StartArrangeCommand.ExecuteAsync(null);
        UiHarness.Pump();
        var view = Assert.IsType<DeviceShapeView>(ArrangeView(ui));
        var grid = bars.Model.CustomLayout!.Grid;
        var v2h = layout.VisualToHardware;
        var start = Bounds(bars);
        Point Cell(int column, int row) => view.GetCanvasPoint((column + 0.5) * grid.CellWidth, (row + 0.5) * grid.CellHeight)!.Value;
        RectN Node(int i) => bars.Model.CustomLayout!.Nodes[i].Bounds;

        // With nothing picked, placing goes through every segment from 1, lighting each white on the light.
        layout.StartPlacingCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(layout.IsPlacing);
        Assert.True(view.IsPlacing);
        Assert.True(view.IsFocused);
        Assert.False(layout.CanUndo);
        Assert.Equal([0], layout.SelectedSegments);
        Assert.Equal("Segment 1 is lit white on your light. Click where it is on the grid.", layout.PlacementPrompt);
        Assert.Equal("1 of 12", layout.PlacementProgress);
        Assert.True(await WaitForFrameAsync(ui, f => OnlyWhite(f, 12, v2h[0])), "Segment 1 wasn't lit.");
        Assert.Contains("Put it on the guess", ui.VisibleTexts());

        // A click on the grid puts it in that cell, and the next segment lights up.
        Click(ui.Window, view, Cell(2, 3));
        AssertClose(grid.Tile(2, 3), Node(0));
        Assert.Equal([1], layout.SelectedSegments);
        Assert.True(await WaitForFrameAsync(ui, f => OnlyWhite(f, 12, v2h[1])), "Segment 2 wasn't lit.");
        Assert.Null(layout.PlacementGhost);

        // After two, the next one is guessed along their line, and Enter puts it there.
        Click(ui.Window, view, Cell(3, 3));
        Assert.Equal((RectN?)grid.Tile(4, 3), layout.PlacementGhost);
        UiHarness.Pump();
        Assert.Equal((RectN?)grid.Tile(4, 3), view.PlacementGhost);
        ui.Screenshot("layout-arrange-placing");
        ui.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        UiHarness.Pump();
        AssertClose(grid.Tile(4, 3), Node(2));
        Assert.Equal([3], layout.SelectedSegments);
        Assert.Equal("4 of 12", layout.PlacementProgress);

        // Skip leaves a segment where it is; Back (or Backspace) steps back, putting the last one placed back.
        layout.SkipPlacementCommand.Execute(null);
        Assert.Equal([4], layout.SelectedSegments);
        Assert.Equal(start[3], Node(3));
        layout.PlacementBackCommand.Execute(null);
        Assert.Equal([3], layout.SelectedSegments);
        ui.Window.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null);
        UiHarness.Pump();
        Assert.Equal([2], layout.SelectedSegments);
        Assert.Equal(start[2], Node(2));

        // Clicking a cell another segment is in: that one takes this one's place (and Back undoes both).
        Click(ui.Window, view, Cell(2, 3));
        AssertClose(grid.Tile(2, 3), Node(2));
        Assert.Equal(start[2], Node(0));
        layout.PlacementBackCommand.Execute(null);
        AssertClose(grid.Tile(2, 3), Node(0));
        Assert.Equal(start[2], Node(2));

        // Esc stops: what was placed stays, and one Undo takes all of it back.
        ui.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        UiHarness.Pump();
        Assert.False(layout.IsPlacing);
        Assert.False(view.IsPlacing);
        Assert.Equal("Placed 2 segments. Undo takes them all back.", layout.ArrangeStatus);
        Assert.True(layout.CanUndo);
        layout.UndoCommand.Execute(null);
        Assert.Equal(start, Bounds(bars));
        Assert.True(layout.IsArrangeMode);

        // Leaving arrange mode stops placing too.
        layout.StartPlacingCommand.Execute(null);
        Assert.True(layout.IsPlacing);
        layout.FinishArrangeCommand.Execute(null);
        Assert.False(layout.IsPlacing);

        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Step_3_picks_segments_by_number_merged_group_or_missing_area_and_level_segments_share_a_slice()
    {
        await using var ui = UiHarness.Create(BarsConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var bars = ui.Main.Devices[0];
        layout.SelectedDevice = bars;
        layout.CurrentStep = LayoutStep.ScreenAreas;
        layout.ShowSelectionOnLight = false;
        UiHarness.Pump();
        var shape = ui.Window.GetVisualDescendants().OfType<DeviceShapeView>().Single(v => v.Name == "ShapeView");

        // Segment numbers typed in the box are picked with Enter.
        var box = ui.Window.GetVisualDescendants().OfType<TextBox>().Single(t => t.IsEffectivelyVisible && t.Classes.Contains("segmentRange"));
        box.Focus();
        box.Text = "2, 4-5";
        ui.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        UiHarness.Pump();
        Assert.Equal([1, 3, 4], layout.SelectedSegments);
        Assert.Equal("2, 4–5", box.Text);

        // Segments without an area are dashed on the shape and picked with one button.
        Assert.False(layout.HasUnplacedSegments);
        layout.RemoveRunCommand.Execute(layout.Runs[1]);
        UiHarness.Pump();
        Assert.Equal([6, 7, 8, 9, 10, 11], layout.UnplacedSegments);
        Assert.Equal(layout.UnplacedSegments, shape.UnplacedSegments);
        Assert.Contains("Unplaced (6)", ui.VisibleTexts());
        ui.Screenshot("layout-step3-unplaced");
        layout.SelectUnplacedCommand.Execute(null);
        Assert.Equal([6, 7, 8, 9, 10, 11], layout.SelectedSegments);
        layout.ApplyRegionPresetCommand.Execute("RightEdge");
        Assert.False(layout.HasUnplacedSegments);
        Assert.DoesNotContain(ui.VisibleTexts(), t => t.StartsWith("Unplaced", StringComparison.Ordinal));

        // Merged segments are marked on the shape and listed; a click on one picks the group, Ctrl+click just it.
        layout.SelectedSegments = [3, 10];
        layout.MergeSelectionCommand.Execute(null);
        UiHarness.Pump();
        Assert.Equal(new[] { -1, -1, -1, 0, -1, -1, -1, -1, -1, -1, 0, -1 }, layout.SegmentGroupIds);
        Assert.Equal(layout.SegmentGroupIds, shape.GroupIds);
        Assert.Contains("Segments 4, 11", ui.VisibleTexts());
        layout.ClearSegmentSelectionCommand.Execute(null);
        Click(ui.Window, shape, shape.GetNodeRenderRect(10)!.Value.Center);
        Assert.Equal([3, 10], layout.SelectedSegments);
        Click(ui.Window, shape, shape.GetNodeRenderRect(3)!.Value.Center, RawInputModifiers.Control);
        Assert.Equal([10], layout.SelectedSegments);
        layout.Groups.Single().SelectCommand.Execute(null);
        Assert.Equal([3, 10], layout.SelectedSegments);
        ui.Screenshot("layout-step3-picking");

        // A bar's front and back level with each other share a slice when an area is spread over them.
        await layout.StartArrangeCommand.ExecuteAsync(null);
        var custom = bars.Model.CustomLayout!;
        for (var i = 0; i < 6; i++)
        {
            custom.PlaceInCell(i, 2, 2 + i);
            custom.PlaceInCell(6 + i, 5, 2 + i);
        }

        ui.Main.NotifyDeviceChanged(bars);
        layout.FinishArrangeCommand.Execute(null);
        layout.CurrentStep = LayoutStep.ScreenAreas;
        layout.SelectAllSegmentsCommand.Execute(null);
        layout.ApplyRegionPresetCommand.Execute("LeftEdge");
        var areas = bars.Model.SegmentRegions.ToDictionary(r => r.SegmentIndex, r => r.Area);
        Assert.Equal(12, areas.Count);
        for (var i = 0; i < 6; i++)
        {
            Assert.Equal(areas[i], areas[i + 6]);
            Assert.Equal(i / 6.0, areas[i].Y, 6);
            Assert.Equal(1 / 6.0, areas[i].H, 6);
        }

        // Ctrl+Z takes the spread back; a slider dragged through several values is one undo step.
        UiHarness.Pump();
        shape.Focus();
        ui.Window.KeyPress(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
        UiHarness.Pump();
        Assert.Equal(6, bars.Model.SegmentRegions.Count);
        layout.SelectedSegments = [0];
        layout.RegionXPercent = 10;
        layout.RegionXPercent = 20;
        layout.RegionXPercent = 30;
        Assert.Equal(0.3, bars.Model.SegmentRegions.Single(r => r.SegmentIndex == 0).Area.X, 6);
        layout.UndoCommand.Execute(null);
        Assert.Equal(6, bars.Model.SegmentRegions.Count);
        Assert.DoesNotContain(bars.Model.SegmentRegions, r => r.SegmentIndex == 0);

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

    private static RectN[] Bounds(DeviceViewModel device) =>
        [.. device.Model.CustomLayout!.Nodes.Take(device.Model.EffectiveSegmentCount).Select(n => n.Bounds)];

    private static void AssertClose(RectN expected, RectN actual)
    {
        Assert.Equal(expected.X, actual.X, 6);
        Assert.Equal(expected.Y, actual.Y, 6);
        Assert.Equal(expected.W, actual.W, 6);
        Assert.Equal(expected.H, actual.H, 6);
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
