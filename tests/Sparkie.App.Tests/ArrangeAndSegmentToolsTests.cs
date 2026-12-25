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
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Host.Engine.HasOutputFor(bars.Id) && !ui.Light.RazerFrames.IsEmpty, Timeout));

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
        Assert.Equal(LayoutStep.ScreenAreas, layout.CurrentStep);
        Assert.False(layout.HasCustomArrangement);
        Assert.Null(bars.Model.CustomLayout);
        Assert.Equal(DeviceShapeKind.DualLightBars, layout.DeviceLayout!.Shape);
        Assert.Equal(DeviceShapeKind.Custom, layout.ArrangeLayout!.Shape);
        Assert.Equal(CustomSegmentLayout.FromLayout(preset).Nodes.Select(n => n.Bounds), layout.ArrangeLayout.Nodes.Select(n => n.Bounds));
        Assert.Equal(wiring, layout.VisualToHardware);
        Assert.False(Preview(ui).IsEffectivelyVisible);
        var view = Assert.IsType<DeviceShapeView>(ArrangeView(ui));
        Assert.True(view.AllowNodeDragging);
        Assert.Contains("Arrange segments", ui.VisibleTexts());
        Assert.Contains("Arrange tools", ui.VisibleTexts());
        Assert.Contains("Done arranging", ui.VisibleTexts());

        // Grabbing a tile selects it and lights that segment on the real light; dragging it moves it and lazily materializes CustomLayout.
        var tile = view.GetNodeRenderRect(4)!.Value;
        var before = layout.ArrangeLayout.Nodes[4].Bounds;
        DragAcross(ui.Window, view, tile.Center, tile.Center + new Point(40, 25));
        Assert.Equal([4], layout.SelectedSegments);
        Assert.True(layout.HasCustomArrangement);
        Assert.NotNull(bars.Model.CustomLayout);
        Assert.Equal(wiring, bars.Model.Calibration.VisualToHardware);
        var after = bars.Model.CustomLayout!.Nodes[4].Bounds;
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
        await layout.SaveLayoutCommand.ExecuteAsync(null);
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
        var grid = CustomSegmentLayout.FromLayout(layout.DeviceLayout!).Grid;
        var view = Assert.IsType<DeviceShapeView>(ArrangeView(ui));
        Assert.Equal((grid.Columns, grid.Rows), (layout.ArrangeGridColumns, layout.ArrangeGridRows));
        Assert.Equal((grid.Columns, grid.Rows), (view.GridColumns, view.GridRows));
        Assert.Equal($"{grid.Columns} × {grid.Rows}", layout.GridSizeText);
        Assert.True(view.SnapToGrid);
        Assert.False(layout.CanUndo);
        Assert.Null(bars.Model.CustomLayout);
        var texts = ui.VisibleTexts().ToList();
        foreach (var expected in new[] { "Arrange tools", "Place by lighting…", "Draw where they run…", "Number order", "Shape selection", "Merge and name", "Undo", "Redo" })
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

        // Undo walks all the way back to before the first edit, restoring CustomLayout to null while keeping the workspace open; Redo brings everything back.
        var undone = 0;
        while (layout.CanUndo)
        {
            layout.UndoCommand.Execute(null);
            undone++;
        }

        Assert.Equal(8, undone);
        Assert.Null(bars.Model.CustomLayout);
        Assert.True(layout.IsArrangeMode);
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
        var grid = CustomSegmentLayout.FromLayout(layout.DeviceLayout!).Grid;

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
        var grid = CustomSegmentLayout.FromLayout(layout.DeviceLayout!).Grid;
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

        // Screen areas uses the same "Clear" label and tooltip as Arrange mode, and clears the selection.
        Assert.DoesNotContain(ui.Window.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && Equals(b.Content, "None"));
        var clearButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && Equals(b.Content, "Clear"));
        Assert.Equal("Pick nothing (Esc)", ToolTip.GetTip(clearButton));
        clearButton.Command!.Execute(clearButton.CommandParameter);
        UiHarness.Pump();
        Assert.Empty(layout.SelectedSegments);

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
        var custom = CustomSegmentLayout.FromLayout(layout.DeviceLayout!);
        bars.Model.CustomLayout = custom;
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

        // The grip on the inward-facing border of the selection moves every selected area together.
        layout.SelectedSegments = [2, 3];
        UiHarness.Pump();
        ui.Screenshot("layout-step3-handles");
        var union = Union(zones[2]!.Value, zones[3]!.Value);
        var unionPx = new Rect(
            content.X + (union.X * content.Width),
            content.Y + (union.Y * content.Height),
            union.W * content.Width,
            union.H * content.Height);
        var grip = ScreenPreview.MoveGripCentre(unionPx, content);
        DragAcross(ui.Window, preview, grip, grip + new Point(content.Width * 0.30, 0));
        Assert.Equal(2, bars.Model.SegmentRegions.Count);
        var moved2 = bars.Model.SegmentRegions.Single(r => r.SegmentIndex == 2).Area;
        var moved3 = bars.Model.SegmentRegions.Single(r => r.SegmentIndex == 3).Area;
        Assert.Equal(zones[2]!.Value.X + 0.30, moved2.X, 2);
        Assert.Equal(zones[2]!.Value.Y, moved2.Y, 4);
        Assert.Equal(zones[2]!.Value.W, moved2.W, 4);
        Assert.Equal(zones[3]!.Value.H, moved3.H, 4);

        // A corner handle (anchored on the box corner, clamped inside contentRect) resizes them, scaling each area within the box.
        UiHarness.Pump();
        var box = Union(moved2, moved3);
        var boxPx = new Rect(
            content.X + (box.X * content.Width),
            content.Y + (box.Y * content.Height),
            box.W * content.Width,
            box.H * content.Height);
        var bottomRight = ScreenPreview.HandleCentres(boxPx, content)[2];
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
    public async Task Stage_merged_group_clicks_match_ShapeView_and_expand_when_switching_lights()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var bars = ui.Main.Devices[0];
        var tv = ui.Main.Devices[1];
        layout.SelectedDevice = bars;
        layout.CurrentStep = LayoutStep.ScreenAreas;
        layout.ShowSelectionOnLight = false;
        UiHarness.Pump();

        var preview = Preview(ui);
        var shape = ui.Window.GetVisualDescendants().OfType<DeviceShapeView>().Single(v => v.Name == "ShapeView");
        Assert.True(preview.SelectGroupsTogether);
        Assert.True(preview.TryGetScreenRect(out _, out var content));
        Point At(RectN zone) => new(content.X + ((zone.X + (zone.W / 2)) * content.Width), content.Y + ((zone.Y + (zone.H / 2)) * content.Height));

        // Merge a range group (3-5) and a non-contiguous group (0, 10) on Flow Pro.
        layout.SelectedSegments = [3, 4, 5];
        layout.MergeSelectionCommand.Execute(null);
        layout.SelectedSegments = [0, 10];
        layout.MergeSelectionCommand.Execute(null);
        layout.ClearSegmentSelectionCommand.Execute(null);
        UiHarness.Pump();

        var zones = LayoutBuilder.ResolveVisualZones(bars.Model);

        // Plain-clicking a range merged zone on ScreenPreview selects the entire group, matching ShapeView.
        Click(ui.Window, preview, At(zones[4]!.Value));
        Assert.Equal([3, 4, 5], layout.SelectedSegments);
        layout.ClearSegmentSelectionCommand.Execute(null);
        Click(ui.Window, shape, shape.GetNodeRenderRect(4)!.Value.Center);
        Assert.Equal([3, 4, 5], layout.SelectedSegments);
        ui.Screenshot("step3-merged-group-selection");

        // Plain-clicking an outer light block of the range merged group also selects the whole group.
        layout.ClearSegmentSelectionCommand.Execute(null);
        UiHarness.Pump();
        var rangeBlock = preview.GetLightBlockRect(bars.Id, 5);
        Assert.NotNull(rangeBlock);
        Click(ui.Window, preview, rangeBlock!.Value.Center);
        Assert.Equal([3, 4, 5], layout.SelectedSegments);

        // Ctrl+click toggles only that single segment; Shift+click selects the index range from the anchor.
        Click(ui.Window, preview, At(zones[4]!.Value), RawInputModifiers.Control);
        Assert.Equal([3, 5], layout.SelectedSegments);
        Click(ui.Window, preview, At(zones[4]!.Value), RawInputModifiers.Control);
        Assert.Equal([3, 4, 5], layout.SelectedSegments);
        Click(ui.Window, preview, At(zones[7]!.Value), RawInputModifiers.Shift);
        Assert.Equal([4, 5, 6, 7], layout.SelectedSegments);

        // Plain-clicking a non-contiguous merged zone or block selects all members of that group, matching ShapeView.
        Click(ui.Window, preview, At(zones[10]!.Value));
        Assert.Equal([0, 10], layout.SelectedSegments);
        layout.ClearSegmentSelectionCommand.Execute(null);
        UiHarness.Pump();
        var memberBlock = preview.GetLightBlockRect(bars.Id, 0);
        Assert.NotNull(memberBlock);
        Click(ui.Window, preview, memberBlock!.Value.Center);
        Assert.Equal([0, 10], layout.SelectedSegments);
        layout.ClearSegmentSelectionCommand.Execute(null);
        Click(ui.Window, shape, shape.GetNodeRenderRect(10)!.Value.Center);
        Assert.Equal([0, 10], layout.SelectedSegments);

        // Merge a group on TV backlight, switch back to Flow Pro, then click TV's merged block around the screen.
        layout.SelectedDevice = tv;
        layout.CurrentStep = LayoutStep.ScreenAreas;
        layout.SelectedSegments = [5, 6, 7];
        layout.MergeSelectionCommand.Execute(null);
        layout.SelectedDevice = bars;
        layout.CurrentStep = LayoutStep.ScreenAreas;
        UiHarness.Pump();

        var tvBlock = preview.GetLightBlockRect(tv.Id, 6);
        Assert.NotNull(tvBlock);
        Click(ui.Window, preview, tvBlock!.Value.Center);
        Assert.Same(tv, layout.SelectedDevice);
        Assert.Equal(LayoutStep.ScreenAreas, layout.CurrentStep);
        Assert.Equal([5, 6, 7], layout.SelectedSegments);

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
        Assert.Null(lights.SelectedTestDescription);
        Assert.False(lights.IsSelectedDeviceTesting);
        Assert.DoesNotContain("Between 1 and 255 segments", finder.ProgressText);
        Assert.StartsWith("Question 1", finder.ProgressText);
        UiHarness.Pump();
        var finderTexts = ui.VisibleTexts().ToList();
        Assert.Contains("Find the number of segments", finderTexts);
        Assert.DoesNotContain("Finding the number of segments.", finderTexts);
        Assert.DoesNotContain(finderTexts, t => t.Contains("Between 1 and 255 segments", StringComparison.Ordinal));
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

    // ---- Lights with many segments ----------------------------------------------------------------------------

    [AvaloniaFact]
    public async Task A_light_with_a_hundred_segments_can_be_zoomed_into_and_scrolled_round()
    {
        await using var ui = UiHarness.Create(StripConfig(100));
        var (layout, _, view) = await ArrangeAsync(ui);
        Assert.Equal(1.0, layout.ArrangeZoom);
        Assert.Equal("100%", layout.ZoomText);
        Assert.False(layout.IsZoomedIn);
        var whole = view.GetNodeRenderRect(9)!.Value;

        // Zooming to the picked segments makes them big enough to see and hit.
        layout.SelectedSegments = [.. Enumerable.Range(5, 10)];
        layout.ZoomToPickedCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(layout.IsZoomedIn);
        Assert.Equal(layout.ArrangeZoom, view.Zoom, 9);
        var zoomed = view.GetNodeRenderRect(9)!.Value;
        Assert.Equal(whole.Height * layout.ArrangeZoom, zoomed.Height, 6);
        Assert.True(new Rect(view.Bounds.Size).Contains(zoomed), "The picked tiles aren't in view.");
        ui.Screenshot("layout-arrange-many-zoomed");

        // Clicking a tile still picks it.
        Click(ui.Window, view, view.GetNodeRenderRect(12)!.Value.Center);
        Assert.Equal([12], layout.SelectedSegments);

        // Zoomed in, the wheel scrolls the drawing (Shift+wheel sideways) and the middle button drags it.
        Point OnWindow(Point p) => view.TranslatePoint(p, ui.Window)!.Value;
        var before = view.GetNodeRenderRect(12)!.Value;
        ui.Window.MouseWheel(OnWindow(before.Center), new Vector(0, -1));
        UiHarness.Pump();
        var after = view.GetNodeRenderRect(12)!.Value;
        Assert.True(after.Y < before.Y, "The wheel didn't scroll the drawing.");
        Assert.Equal(before.X, after.X, 6);
        before = after;
        ui.Window.MouseWheel(OnWindow(before.Center), new Vector(0, -1), RawInputModifiers.Shift);
        UiHarness.Pump();
        after = view.GetNodeRenderRect(12)!.Value;
        Assert.True(after.X < before.X, "Shift+wheel didn't scroll the drawing sideways.");
        Assert.Equal(before.Y, after.Y, 6);
        before = after;
        var grab = OnWindow(before.Center);
        ui.Window.MouseDown(grab, MouseButton.Middle);
        ui.Window.MouseMove(grab + new Point(0, 30));
        ui.Window.MouseUp(grab + new Point(0, 30), MouseButton.Middle);
        UiHarness.Pump();
        Assert.Equal(before.Y + 30, view.GetNodeRenderRect(12)!.Value.Y, 6);
        Assert.Equal([12], layout.SelectedSegments);

        // Ctrl+wheel zooms about the pointer: the tile under it stays under it.
        layout.ZoomToFitCommand.Execute(null);
        UiHarness.Pump();
        Assert.Equal("100%", layout.ZoomText);
        var tile = view.GetNodeRenderRect(85)!.Value;
        ui.Window.MouseWheel(OnWindow(tile.Center), new Vector(0, 3), RawInputModifiers.Control);
        UiHarness.Pump();
        Assert.Equal(Math.Pow(1.25, 3), layout.ArrangeZoom, 6);
        Assert.Equal("195%", layout.ZoomText);
        Assert.True(view.GetNodeRenderRect(85)!.Value.Contains(tile.Center), "The tile under the pointer moved away.");

        // The buttons and Ctrl with + and 0 zoom too, never out past the whole light.
        layout.ZoomOutCommand.Execute(null);
        layout.ZoomOutCommand.Execute(null);
        Assert.Equal(1.0, layout.ArrangeZoom);
        Assert.False(layout.IsZoomedIn);
        layout.ZoomInCommand.Execute(null);
        Assert.Equal("150%", layout.ZoomText);
        view.Focus();
        ui.Window.KeyPress(Key.OemPlus, RawInputModifiers.Control, PhysicalKey.Equal, null);
        UiHarness.Pump();
        Assert.Equal(2.25, layout.ArrangeZoom, 6);
        ui.Window.KeyPress(Key.D0, RawInputModifiers.Control, PhysicalKey.Digit0, null);
        UiHarness.Pump();
        Assert.Equal(1.0, layout.ArrangeZoom);

        // Leaving arrange mode shows the whole light again.
        layout.ZoomInCommand.Execute(null);
        layout.FinishArrangeCommand.Execute(null);
        Assert.Equal(1.0, layout.ArrangeZoom);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Tiles_too_small_for_their_number_are_numbered_every_few_segments_and_under_the_pointer()
    {
        await using var ui = UiHarness.Create(StripConfig(100));
        var (layout, _, view) = await ArrangeAsync(ui);
        bool Small(int i) => view.GetNodeRenderRect(i) is { } r && (r.Width < 14 || r.Height < 12);
        var small = Enumerable.Range(0, 100).Where(Small).ToList();
        Assert.Contains(40, small);

        // Not every small tile gets its number, but every few do, and the first and last of each part.
        var tags = view.NumberTags.ToList();
        Assert.NotEmpty(tags);
        Assert.All(tags, i => Assert.Contains(i, small));
        Assert.True(tags.Count < small.Count / 2, $"{tags.Count} of {small.Count} small tiles were numbered.");
        Assert.Contains(25, tags);
        Assert.Contains(74, tags);
        ui.Screenshot("layout-arrange-many-numbers");

        // The tile under the pointer always shows its number.
        var hovered = Enumerable.Range(30, 40).First(i => !tags.Contains(i));
        ui.Window.MouseMove(view.TranslatePoint(view.GetNodeRenderRect(hovered)!.Value.Center, ui.Window)!.Value);
        UiHarness.Pump();
        Assert.Contains(hovered, view.NumberTags);

        // So do a few picked ones.
        var untagged = Enumerable.Range(34, 36).Where(i => !view.NumberTags.Contains(i)).ToList();
        int[] few = [untagged[0], untagged[untagged.Count / 2], untagged[^1]];
        layout.SelectedSegments = few;
        UiHarness.Pump();
        Assert.All(few, i => Assert.Contains(i, view.NumberTags));

        // Zoomed in on, tiles get room for their own numbers.
        layout.SelectedSegments = [40, 41, 42];
        layout.ZoomToPickedCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(layout.IsZoomedIn);
        Assert.False(Small(41));
        Assert.DoesNotContain(41, view.NumberTags);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task A_run_of_segments_is_laid_along_a_line_drawn_on_the_grid_in_number_order_as_one_undo_step()
    {
        await using var ui = UiHarness.Create(StripConfig(100));
        var (layout, strip, view) = await ArrangeAsync(ui);
        var v2h = layout.VisualToHardware;
        var start = Bounds(strip);
        int[] top = [.. Enumerable.Range(25, 50)];
        void ClickAt(double x, double y) => Click(ui.Window, view, view.GetCanvasPoint(x, y)!.Value);
        void Press(Key key, PhysicalKey physical)
        {
            ui.Window.KeyPress(key, RawInputModifiers.None, physical, null);
            UiHarness.Pump();
        }

        // Drawing a line starts at the first picked segment, lit on the light to show where to click.
        layout.SelectPartCommand.Execute("Top");
        Assert.Equal(top, layout.SelectedSegments);
        layout.StartPathCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(layout.IsDrawingPath);
        Assert.False(layout.IsArrangeIdle);
        Assert.True(view.IsPlacing);
        Assert.True(view.IsFocused);
        Assert.False(layout.CanUndo);
        Assert.False(layout.CanFinishPath);
        Assert.Equal("Segment 26 is lit white on your light: click where it is.", layout.PathPrompt);
        Assert.Equal([25], layout.SelectedSegments);
        Assert.True(await WaitForFrameAsync(ui, f => OnlyWhite(f, 100, v2h[25])), "Segment 26 wasn't lit.");
        Assert.Contains("Lay them along the line", ui.VisibleTexts());

        // Clicks snap to the middle of a grid cell; after the first, the last segment lights up.
        var grid = CustomSegmentLayout.FromLayout(layout.DeviceLayout!).Grid;
        ClickAt(0.2, 0.62);
        Assert.Equal([74], layout.SelectedSegments);
        Assert.StartsWith("Segment 75 is lit now", layout.PathPrompt);
        Assert.True(await WaitForFrameAsync(ui, f => OnlyWhite(f, 100, v2h[74])), "Segment 75 wasn't lit.");
        var first = grid.SnapPoint(0.2, 0.62);
        Assert.Equal(new CanvasPoint(first.X, first.Y), layout.PathDraft!.Points.Single());

        // Backspace takes the corner back; Esc stops without changing anything and gives the picked segments back.
        Press(Key.Back, PhysicalKey.Backspace);
        Assert.Empty(layout.PathDraft!.Points);
        Assert.Equal([25], layout.SelectedSegments);
        Press(Key.Escape, PhysicalKey.Escape);
        Assert.False(layout.IsDrawingPath);
        Assert.Null(layout.PathDraft);
        Assert.Equal(top, layout.SelectedSegments);
        Assert.Equal(start, Bounds(strip));

        // Down from the first, round a corner and along to a double-click on the last: the run is laid along it.
        layout.StartPathCommand.Execute(null);
        UiHarness.Pump();
        ClickAt(0.2, 0.62);
        ClickAt(0.2, 0.88);
        Assert.True(layout.CanFinishPath);
        ui.Window.MouseMove(view.TranslatePoint(view.GetCanvasPoint(0.8, 0.88)!.Value, ui.Window)!.Value);
        UiHarness.Pump();
        ui.Screenshot("layout-arrange-many-line");
        ClickAt(0.8, 0.88);
        ClickAt(0.8, 0.88);
        Assert.False(layout.IsDrawingPath);
        Assert.True(layout.IsArrangeIdle);
        Assert.Equal("Segments 26–75 run along the line now.", layout.ArrangeStatus);
        Assert.Equal(top, layout.SelectedSegments);

        // In number order and evenly spaced along the line (measured with the canvas's width as wide as it looks).
        var aspect = layout.DeviceLayout!.AspectRatio;
        var corner = grid.SnapPoint(0.2, 0.88);
        var last = grid.SnapPoint(0.8, 0.88);
        var length = (corner.Y - first.Y) + ((last.X - corner.X) * aspect);
        var laid = Bounds(strip);
        for (var k = 0; k < top.Length; k++)
        {
            var (x, y) = (laid[top[k]].X + (laid[top[k]].W * 0.5), laid[top[k]].Y + (laid[top[k]].H * 0.5));
            var along = Math.Abs(x - first.X) < 1e-9 && y <= corner.Y + 1e-9
                ? y - first.Y
                : (corner.Y - first.Y) + ((x - corner.X) * aspect);
            Assert.True(Math.Abs(x - first.X) < 1e-9 || Math.Abs(y - corner.Y) < 1e-9, $"Segment {top[k] + 1} is off the line.");
            Assert.Equal(k * length / (top.Length - 1), along, 6);
        }

        Assert.All(Enumerable.Range(0, 100).Except(top), i => Assert.Equal(start[i], laid[i]));
        ui.Screenshot("layout-arrange-many-line-laid");

        // The whole line is one step to undo.
        Assert.True(layout.CanUndo);
        layout.UndoCommand.Execute(null);
        Assert.Equal(start, Bounds(strip));
        layout.RedoCommand.Execute(null);
        Assert.Equal(laid, Bounds(strip));

        // With nothing picked the line is for every segment, and Enter lays them along it.
        layout.SelectedSegments = [];
        layout.StartPathCommand.Execute(null);
        UiHarness.Pump();
        Assert.Equal("Segment 1 is lit white on your light: click where it is.", layout.PathPrompt);
        ClickAt(0.05, 0.52);
        Assert.StartsWith("Segment 100 is lit now", layout.PathPrompt);
        ClickAt(0.95, 0.52);
        Press(Key.Enter, PhysicalKey.Enter);
        Assert.False(layout.IsDrawingPath);
        Assert.Equal("Segments 1–100 run along the line now.", layout.ArrangeStatus);
        laid = Bounds(strip);
        Assert.All(laid, b => Assert.Equal(laid[0].Y, b.Y, 9));
        Assert.All(Enumerable.Range(1, 99), i => Assert.True(laid[i].X > laid[i - 1].X, $"Segment {i + 1} is out of order."));

        // A line needs two segments or more to lay along it.
        layout.SelectedSegments = [3];
        layout.StartPathCommand.Execute(null);
        Assert.False(layout.IsDrawingPath);
        Assert.Equal("Pick two or more segments (or none, for all of them) to lay along a line.", layout.ArrangeStatus);

        // Leaving arrange mode stops a line being drawn.
        layout.SelectedSegments = [];
        layout.StartPathCommand.Execute(null);
        Assert.True(layout.IsDrawingPath);
        layout.FinishArrangeCommand.Execute(null);
        Assert.False(layout.IsDrawingPath);
        Assert.False(layout.IsPickingPoints);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task A_long_light_is_picked_a_block_at_a_time_and_split_into_parts_named_by_their_numbers()
    {
        await using var ui = UiHarness.Create(StripConfig(100));
        var (layout, strip, _) = await ArrangeAsync(ui);
        static int[] Block(int from, int count) => [.. Enumerable.Range(from, count)];

        // ‹ and › pick as many segments again just before or after the picked ones.
        layout.SelectedSegments = Block(0, 10);
        layout.PickNextCommand.Execute(null);
        Assert.Equal(Block(10, 10), layout.SelectedSegments);
        var next = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && Equals(b.Content, "›"));
        Click(ui.Window, next, new Point(next.Bounds.Width / 2, next.Bounds.Height / 2));
        Assert.Equal(Block(20, 10), layout.SelectedSegments);
        layout.PickPreviousCommand.Execute(null);
        Assert.Equal(Block(10, 10), layout.SelectedSegments);

        // At the end of the light, what is left is picked, and past it nothing changes.
        layout.SelectedSegments = Block(90, 7);
        layout.PickNextCommand.Execute(null);
        Assert.Equal(Block(97, 3), layout.SelectedSegments);
        layout.PickNextCommand.Execute(null);
        Assert.Equal(Block(97, 3), layout.SelectedSegments);

        // Parts of 10: each gets a button named by its numbers, and picks its segments.
        layout.SelectedSegments = [];
        layout.PartSize = 10;
        layout.MakePartsCommand.Execute(null);
        Assert.Equal("Made 10 parts of up to 10 segments. Pick one with its button, or double-click any of its tiles.", layout.ArrangeStatus);
        string[] names = [.. Enumerable.Range(0, 10).Select(p => $"{(p * 10) + 1}–{(p * 10) + 10}")];
        Assert.Equal(names, layout.PartHeaders);
        UiHarness.Pump();
        Assert.Contains("41–50", ui.VisibleTexts());
        layout.SelectPartCommand.Execute("41–50");
        Assert.Equal(Block(40, 10), layout.SelectedSegments);
        ui.Screenshot("layout-arrange-many-parts");

        // The picked segments alone can be made one part, and splitting is one step to undo.
        layout.SelectedSegments = Block(0, 25);
        layout.PartSize = 25;
        layout.MakePartsCommand.Execute(null);
        Assert.Equal("Segments 1–25 are one part now.", layout.ArrangeStatus);
        Assert.Equal("1–25", layout.PartHeaders[0]);
        layout.UndoCommand.Execute(null);
        Assert.Equal(names, layout.PartHeaders);
        Assert.Equal(100, strip.Model.CustomLayout!.Nodes.Count);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Tidying_a_dense_strip_makes_the_grid_finer_so_the_strip_stays_in_one_line()
    {
        await using var ui = UiHarness.Create(StripConfig(100, topOnly: true));
        var (layout, strip, view) = await ArrangeAsync(ui);
        var rows = layout.ArrangeGridRows;

        // A hundred segments laid along a line across the grid sit closer together than its cells.
        layout.StartPathCommand.Execute(null);
        UiHarness.Pump();
        Click(ui.Window, view, view.GetCanvasPoint(0.05, 0.12)!.Value);
        Click(ui.Window, view, view.GetCanvasPoint(0.95, 0.12)!.Value);
        ui.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        UiHarness.Pump();
        Assert.False(layout.IsDrawingPath);
        layout.SelectedSegments = [];

        // Tidying them onto the grid makes it finer to fit them, so they stay in line.
        layout.TidyToGridCommand.Execute(null);
        UiHarness.Pump();
        var grid = strip.Model.CustomLayout!.Grid;
        Assert.True(grid.Rows > rows, $"The grid stayed {grid.Columns} × {grid.Rows}.");
        Assert.Equal($"Every segment sits in a grid cell of its own now. The grid got finer ({grid.Columns} × {grid.Rows}) to keep them in line.", layout.ArrangeStatus);
        Assert.Equal(grid.Rows, layout.ArrangeGridRows);
        Assert.Equal(grid.Rows, view.GridRows);

        // Still one line, in number order, each in a cell of its own.
        var tidied = Bounds(strip);
        Assert.All(tidied, b => Assert.Equal(tidied[0].Y, b.Y, 9));
        Assert.All(Enumerable.Range(1, 99), i => Assert.True(tidied[i].X > tidied[i - 1].X, $"Segment {i + 1} is out of order."));
        Assert.Equal(100, tidied.Select(b => grid.CellAt(b.X + (b.W * 0.5), b.Y + (b.H * 0.5))).Distinct().Count());
        ui.Screenshot("layout-arrange-many-tidy");

        // Undo takes the finer grid back with the tidying.
        layout.UndoCommand.Execute(null);
        Assert.Equal(rows, layout.ArrangeGridRows);
        Assert.Equal(rows, strip.Model.CustomLayout!.Grid.Rows);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Arrange_from_step_3_hides_stepper_and_done_arranging_returns_to_step_3()
    {
        await using var ui = UiHarness.Create(BarsConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var bars = ui.Main.Devices[0];
        layout.SelectedDevice = bars;
        layout.CurrentStep = LayoutStep.ScreenAreas;
        layout.ShowSelectionOnLight = false;
        UiHarness.Pump();

        Assert.True(layout.ShowStepWorkspace);
        Assert.Contains("3 · Screen areas", ui.VisibleTexts());

        await layout.StartArrangeCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.True(layout.IsArrangeMode);
        Assert.False(layout.ShowStepWorkspace);
        Assert.Equal(LayoutStep.ScreenAreas, layout.CurrentStep);
        Assert.Equal("Opened from Step 3 · Screen areas", layout.ArrangeOriginText);
        var texts = ui.VisibleTexts().ToList();
        Assert.Contains("Arrange segments", texts);
        Assert.Contains("Opened from Step 3 · Screen areas", texts);
        Assert.Contains("Arrange tools", texts);
        Assert.DoesNotContain("2 · Orientation", texts);
        Assert.DoesNotContain("3 · Screen areas", texts);

        layout.FinishArrangeCommand.Execute(null);
        UiHarness.Pump();

        Assert.False(layout.IsArrangeMode);
        Assert.True(layout.ShowStepWorkspace);
        Assert.Equal(LayoutStep.ScreenAreas, layout.CurrentStep);
        Assert.Contains("3 · Screen areas", ui.VisibleTexts());

        // Opening from Step 2 returns to Step 2 as well.
        layout.CurrentStep = LayoutStep.Orientation;
        UiHarness.Pump();
        await layout.StartArrangeCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.Equal("Opened from Step 2 · Orientation", layout.ArrangeOriginText);
        layout.FinishArrangeCommand.Execute(null);
        UiHarness.Pump();
        Assert.Equal(LayoutStep.Orientation, layout.CurrentStep);

        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Entering_and_exiting_arrange_without_edits_does_not_mutate_or_save_config()
    {
        await using var ui = UiHarness.Create(BarsConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var bars = ui.Main.Devices[0];
        layout.SelectedDevice = bars;
        layout.CurrentStep = LayoutStep.ScreenAreas;
        layout.ShowSelectionOnLight = false;
        ui.Main.FlushSave();
        UiHarness.Pump();

        Assert.Null(bars.Model.CustomLayout);
        Assert.False(layout.HasCustomArrangement);
        Assert.False(layout.CanUndo);
        Assert.False(ui.Main.HasPendingSave);

        await layout.StartArrangeCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.True(layout.IsArrangeMode);
        Assert.Null(bars.Model.CustomLayout);
        Assert.False(layout.HasCustomArrangement);
        Assert.False(layout.CanUndo);
        Assert.False(ui.Main.HasPendingSave);

        // Starting and stopping guided modes without committing an edit also leaves CustomLayout null and triggers no save.
        layout.StartPlacingCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(layout.IsPlacing);
        layout.FinishPlacingCommand.Execute(null);
        UiHarness.Pump();
        Assert.Null(bars.Model.CustomLayout);
        Assert.False(ui.Main.HasPendingSave);

        layout.ClearSegmentSelectionCommand.Execute(null);
        layout.StartPathCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(layout.IsDrawingPath);
        layout.CancelPathCommand.Execute(null);
        UiHarness.Pump();
        Assert.Null(bars.Model.CustomLayout);
        Assert.False(ui.Main.HasPendingSave);

        layout.FinishArrangeCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(layout.IsArrangeMode);
        Assert.Null(bars.Model.CustomLayout);
        Assert.False(layout.HasCustomArrangement);
        Assert.False(layout.CanUndo);
        Assert.False(ui.Main.HasPendingSave);

        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Arrange_workspace_has_no_canvas_scrollbar_and_keeps_header_and_zoom_visible_at_1280x840()
    {
        await using var ui = UiHarness.Create(BarsConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var bars = ui.Main.Devices[0];
        layout.SelectedDevice = bars;
        layout.CurrentStep = LayoutStep.ScreenAreas;
        layout.ShowSelectionOnLight = false;

        await layout.StartArrangeCommand.ExecuteAsync(null);
        UiHarness.Pump();

        var view = Assert.IsType<DeviceShapeView>(ArrangeView(ui));
        Assert.Empty(view.GetVisualAncestors().OfType<ScrollViewer>());

        void AssertChromeInBounds(string state)
        {
            UiHarness.Pump();
            var windowRect = new Rect(0, 0, ui.Window.Bounds.Width, ui.Window.Bounds.Height);
            Assert.True(view.Bounds.Height > 150, $"Canvas collapsed in {state}: {view.Bounds.Height}px.");
            foreach (var label in new[] { "Undo", "Redo", "Done arranging", "−", "+", "Picked", "Whole light" })
            {
                var button = ui.Window.GetVisualDescendants().OfType<Button>()
                    .FirstOrDefault(b => b.IsEffectivelyVisible && Equals(b.Content, label));
                Assert.True(button is not null, $"Button '{label}' not visible in {state}.");
                var topLeft = button!.TranslatePoint(new Point(0, 0), ui.Window);
                var bottomRight = button.TranslatePoint(new Point(button.Bounds.Width, button.Bounds.Height), ui.Window);
                Assert.True(topLeft is not null && bottomRight is not null, $"Could not locate '{label}' in {state}.");
                var rect = new Rect(topLeft!.Value, bottomRight!.Value);
                Assert.True(windowRect.Contains(rect), $"Button '{label}' clipped in {state}: {rect} outside {windowRect}.");
            }
        }

        // Idle state
        AssertChromeInBounds("idle");
        ui.Screenshot("layout-arrange-workspace-idle");

        // Place by lighting state
        layout.StartPlacingCommand.Execute(null);
        Assert.True(layout.IsPlacing);
        AssertChromeInBounds("placing");
        ui.Screenshot("layout-arrange-workspace-placing");
        layout.FinishPlacingCommand.Execute(null);

        // Draw where they run state
        layout.ClearSegmentSelectionCommand.Execute(null);
        layout.StartPathCommand.Execute(null);
        Assert.True(layout.IsDrawingPath);
        AssertChromeInBounds("drawing-path");
        ui.Screenshot("layout-arrange-workspace-path");
        layout.CancelPathCommand.Execute(null);

        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Zooming_away_from_segment_1_hides_badge_and_clamps_visible_overlays_to_viewport()
    {
        await using var ui = UiHarness.Create(StripConfig(100));
        var (layout, _, view) = await ArrangeAsync(ui);
        layout.ShowSelectionOnLight = false;
        UiHarness.Pump();

        var viewport = view.GetViewportRect()!.Value;
        Assert.True(viewport.Width > 0 && viewport.Height > 0);
        Assert.NotNull(view.FirstSegmentBadgeRect);
        Assert.True(viewport.Inflate(1e-6).Contains(view.FirstSegmentBadgeRect!.Value), "Unzoomed segment 1 badge fell outside viewport.");

        // Zoom in on the far right side (segments 76..80), well away from segment 1 on the left.
        layout.SelectedSegments = [75, 76, 77, 78, 79];
        layout.ZoomToPickedCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(layout.IsZoomedIn);
        viewport = view.GetViewportRect()!.Value;
        Assert.False(view.GetNodeRenderRect(0)!.Value.Intersects(viewport), "Segment 1 should be off-screen.");
        Assert.Null(view.FirstSegmentBadgeRect);
        ui.Screenshot("layout-arrange-zoomed-away-from-seg1");

        // Zoom in where segment 1 is visible near the edge: the badge appears and stays inside the viewport.
        layout.SelectedSegments = [0, 1, 2];
        layout.ZoomToPickedCommand.Execute(null);
        UiHarness.Pump();
        viewport = view.GetViewportRect()!.Value;
        Assert.True(view.GetNodeRenderRect(0)!.Value.Intersects(viewport), "Segment 1 should be visible.");
        Assert.NotNull(view.FirstSegmentBadgeRect);
        Assert.True(viewport.Inflate(1e-6).Contains(view.FirstSegmentBadgeRect!.Value),
            $"Zoomed segment 1 badge {view.FirstSegmentBadgeRect} escaped viewport {viewport}.");
        ui.Screenshot("layout-arrange-zoomed-seg1-visible");

        // Moderate zoom on a dense strip still uses number tags: off-screen nodes are skipped and visible tags clamp to viewport.
        layout.SelectedSegments = [];
        layout.ArrangeZoom = 1.6;
        layout.ArrangeViewCenter = new CanvasPoint(0.85, 0.2);
        UiHarness.Pump();
        viewport = view.GetViewportRect()!.Value;
        Assert.NotEmpty(view.NumberTags);
        Assert.Equal(view.NumberTags.Count, view.NumberTagRects.Count);
        Assert.All(view.NumberTags, idx => Assert.True(
            view.GetNodeRenderRect(idx)!.Value.Intersects(viewport),
            $"Off-screen segment {idx + 1} placed a number tag while zoomed."));
        Assert.All(view.NumberTagRects, tag => Assert.True(
            viewport.Inflate(1e-6).Contains(tag),
            $"Number tag {tag} escaped viewport {viewport}."));

        // Path draft endpoint tags also render cleanly when zoomed and clamped to viewport.
        layout.SelectedSegments = [.. Enumerable.Range(25, 50)];
        layout.StartPathCommand.Execute(null);
        UiHarness.Pump();
        Click(ui.Window, view, view.GetCanvasPoint(0.75, 0.1)!.Value);
        Click(ui.Window, view, view.GetCanvasPoint(0.98, 0.1)!.Value);
        UiHarness.Pump();
        layout.CancelPathCommand.Execute(null);

        // Tiny viewports narrower/shorter than a badge or tag render without throwing.
        var tinyView = new DeviceShapeView
        {
            Layout = layout.ArrangeLayout,
            ShowFirstSegmentMarker = true,
            AllowZoom = true,
            Zoom = 2.0,
            ViewCenter = new CanvasPoint(0.05, 0.95),
        };
        var tinyWindow = new Window { Content = tinyView, Width = 30, Height = 30 };
        tinyWindow.Show();
        UiHarness.Pump();
        using var tinyFrame = tinyWindow.CaptureRenderedFrame();
        Assert.NotNull(tinyFrame);
        tinyWindow.Close();

        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Zoom_is_opt_in_for_arrange_view_and_blocked_on_step_2_and_step_3_views()
    {
        await using var ui = UiHarness.Create(BarsConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var bars = ui.Main.Devices[0];
        layout.SelectedDevice = bars;
        layout.CurrentStep = LayoutStep.ScreenAreas;
        layout.ShowSelectionOnLight = false;
        UiHarness.Pump();

        Point OnWindow(Control c, Point p) => c.TranslatePoint(p, ui.Window)!.Value;

        // Step 3 ShapeView does not opt in to zoom: Ctrl+wheel and Ctrl++ are ignored.
        var shape = ui.Window.GetVisualDescendants().OfType<DeviceShapeView>().Single(v => v.Name == "ShapeView");
        Assert.False(shape.AllowZoom);
        Assert.Equal(1.0, shape.Zoom);
        var shapeCenter = new Point(shape.Bounds.Width * 0.5, shape.Bounds.Height * 0.5);
        ui.Window.MouseWheel(OnWindow(shape, shapeCenter), new Vector(0, 3), RawInputModifiers.Control);
        shape.Focus();
        ui.Window.KeyPress(Key.OemPlus, RawInputModifiers.Control, PhysicalKey.Equal, null);
        UiHarness.Pump();
        Assert.Equal(1.0, shape.Zoom);
        Assert.Equal(new CanvasPoint(0.5, 0.5), shape.ViewCenter);

        // Step 2 calibration DeviceShapeView also blocks zoom.
        ui.ShowPage(AppPage.Lights);
        ui.Main.LightsPage.SelectedDevice = bars;
        await ui.Main.LightsPage.CalibrateSegmentsCommand.ExecuteAsync(null);
        UiHarness.Pump();
        var calShape = ui.Window.GetVisualDescendants().OfType<DeviceShapeView>().Single(v => v.IsCalibrationTargetMode);
        Assert.False(calShape.AllowZoom);
        var calCenter = new Point(calShape.Bounds.Width * 0.5, calShape.Bounds.Height * 0.5);
        ui.Window.MouseWheel(OnWindow(calShape, calCenter), new Vector(0, 3), RawInputModifiers.Control);
        calShape.Focus();
        ui.Window.KeyPress(Key.OemPlus, RawInputModifiers.Control, PhysicalKey.Equal, null);
        UiHarness.Pump();
        Assert.Equal(1.0, calShape.Zoom);
        Assert.Equal(new CanvasPoint(0.5, 0.5), calShape.ViewCenter);
        await layout.CancelSegmentCalibrationAsync();

        // ArrangeView opts in to zoom, and dragging a tile (replacing ArrangeLayout) preserves zoom and view center.
        await layout.StartArrangeCommand.ExecuteAsync(null);
        UiHarness.Pump();
        var arrange = Assert.IsType<DeviceShapeView>(ArrangeView(ui));
        Assert.True(arrange.AllowZoom);
        var tile = arrange.GetNodeRenderRect(4)!.Value;
        ui.Window.MouseWheel(OnWindow(arrange, tile.Center), new Vector(0, 3), RawInputModifiers.Control);
        UiHarness.Pump();
        Assert.True(arrange.Zoom > 1.5, $"ArrangeView did not zoom in: {arrange.Zoom}");
        var zoomBeforeDrag = arrange.Zoom;
        var centerBeforeDrag = arrange.ViewCenter;

        var zoomedTile = arrange.GetNodeRenderRect(4)!.Value;
        DragAcross(ui.Window, arrange, zoomedTile.Center, zoomedTile.Center + new Point(30, 20));
        UiHarness.Pump();
        Assert.Equal(zoomBeforeDrag, arrange.Zoom, 6);
        Assert.Equal(centerBeforeDrag.X, arrange.ViewCenter.X, 6);
        Assert.Equal(centerBeforeDrag.Y, arrange.ViewCenter.Y, 6);

        // Disabling AllowZoom or clearing Layout resets Zoom and ViewCenter back to (1.0, (0.5, 0.5)).
        arrange.AllowZoom = false;
        UiHarness.Pump();
        Assert.Equal(1.0, arrange.Zoom);
        Assert.Equal(new CanvasPoint(0.5, 0.5), arrange.ViewCenter);

        arrange.AllowZoom = true;
        ui.Window.MouseWheel(OnWindow(arrange, tile.Center), new Vector(0, 3), RawInputModifiers.Control);
        UiHarness.Pump();
        Assert.True(arrange.Zoom > 1.5);
        arrange.Layout = null;
        UiHarness.Pump();
        Assert.Equal(1.0, arrange.Zoom);
        Assert.Equal(new CanvasPoint(0.5, 0.5), arrange.ViewCenter);

        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task No_op_arrange_commands_leave_preset_layout_and_undo_history_untouched()
    {
        var config = BarsConfig();
        config.Devices[0].Calibration = new SegmentCalibration { FlipHorizontal = true };
        await using var ui = UiHarness.Create(config);
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var bars = ui.Main.Devices[0];
        layout.SelectedDevice = bars;
        layout.ShowSelectionOnLight = false;
        await layout.StartArrangeCommand.ExecuteAsync(null);
        UiHarness.Pump();

        void AssertStillPreset()
        {
            Assert.Null(bars.Model.CustomLayout);
            Assert.False(layout.HasCustomArrangement);
            Assert.False(layout.CanUndo);
            Assert.Null(bars.Model.Calibration.VisualToHardware);
            Assert.Equal(DeviceShapeKind.DualLightBars, layout.DeviceLayout!.Shape);
        }

        AssertStillPreset();

        // NamePart with no selected segments must not materialize CustomLayout or clear PartName.
        layout.ClearSegmentSelectionCommand.Execute(null);
        layout.PartName = "Top";
        layout.NamePartCommand.Execute(null);
        Assert.Equal("Top", layout.PartName);
        AssertStillPreset();

        // RepeatShape when no following segments exist must report status without materializing CustomLayout.
        layout.SelectedSegments = [11];
        layout.RepeatShapeCommand.Execute(null);
        Assert.Equal("There are no segments after these to lay out the same way.", layout.ArrangeStatus);
        AssertStillPreset();

        layout.SelectedSegments = [6, 7, 8, 9, 10, 11];
        layout.RepeatShapeCommand.Execute(null);
        Assert.Equal("There are no segments after these to lay out the same way.", layout.ArrangeStatus);
        AssertStillPreset();

        // MakeParts with no valid target segments must not materialize CustomLayout.
        layout.SelectedSegments = [10, 11];
        bars.Model.SegmentCount = 6;
        layout.MakePartsCommand.Execute(null);
        bars.Model.SegmentCount = 12;
        AssertStillPreset();

        // ResizeGrid and MakeParts with no selected device must be safe no-ops.
        layout.SelectedDevice = null;
        layout.MakePartsCommand.Execute(null);
        layout.FinerGridCommand.Execute(null);
        layout.CoarserGridCommand.Execute(null);
        layout.SelectedDevice = bars;
        await layout.StartArrangeCommand.ExecuteAsync(null);
        AssertStillPreset();

        // ResizeGrid at MinGridRows / MaxGridRows must return early without adding extra undo steps.
        var resizeSteps = 0;
        while (layout.ArrangeGridRows > CustomSegmentLayout.MinGridRows)
        {
            layout.CoarserGridCommand.Execute(null);
            resizeSteps++;
        }

        Assert.Equal(CustomSegmentLayout.MinGridRows, layout.ArrangeGridRows);
        var statusAtMin = layout.ArrangeStatus;
        layout.CoarserGridCommand.Execute(null);
        Assert.Equal(CustomSegmentLayout.MinGridRows, layout.ArrangeGridRows);
        Assert.Equal(statusAtMin, layout.ArrangeStatus);

        while (layout.ArrangeGridRows < CustomSegmentLayout.MaxGridRows)
        {
            layout.FinerGridCommand.Execute(null);
            resizeSteps++;
        }

        Assert.Equal(CustomSegmentLayout.MaxGridRows, layout.ArrangeGridRows);
        var statusAtMax = layout.ArrangeStatus;
        layout.FinerGridCommand.Execute(null);
        Assert.Equal(CustomSegmentLayout.MaxGridRows, layout.ArrangeGridRows);
        Assert.Equal(statusAtMax, layout.ArrangeStatus);

        var undone = 0;
        while (layout.CanUndo)
        {
            layout.UndoCommand.Execute(null);
            undone++;
        }

        Assert.Equal(resizeSteps, undone);
        Assert.Null(bars.Model.CustomLayout);
        Assert.False(layout.HasCustomArrangement);

        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Reset_arrangement_refreshes_status_and_restores_redundant_wiring_while_preserving_custom_wiring()
    {
        // Preset transform flags: ResetArrangement clears the redundant VisualToHardware snapshot while keeping wiring.
        var flippedConfig = BarsConfig();
        flippedConfig.Devices[0].Calibration = new SegmentCalibration { FlipHorizontal = true };
        await using (var ui = UiHarness.Create(flippedConfig))
        {
            ui.ShowPage(AppPage.Layout);
            var layout = ui.Main.LayoutPage;
            var bars = ui.Main.Devices[0];
            layout.SelectedDevice = bars;
            layout.ShowSelectionOnLight = false;
            var wiring = layout.VisualToHardware.ToArray();

            await layout.StartArrangeCommand.ExecuteAsync(null);
            layout.SelectedSegments = [0, 1, 2];
            layout.ArrangeInLineCommand.Execute("LeftToRight");
            Assert.NotNull(bars.Model.CustomLayout);
            Assert.Equal(wiring, bars.Model.Calibration.VisualToHardware);
            Assert.StartsWith("Segments 1–3", layout.ArrangeStatus);

            layout.ResetArrangementCommand.Execute(null);
            Assert.Null(bars.Model.CustomLayout);
            Assert.False(layout.HasCustomArrangement);
            Assert.Null(bars.Model.Calibration.VisualToHardware);
            Assert.Equal(wiring, layout.VisualToHardware);
            Assert.Equal("Back to the model's shape.", layout.ArrangeStatus);
            Assert.Equal(DeviceShapeKind.DualLightBars, layout.DeviceLayout!.Shape);

            // Undo restores the custom arrangement.
            Assert.True(layout.CanUndo);
            layout.UndoCommand.Execute(null);
            Assert.NotNull(bars.Model.CustomLayout);
            Assert.True(layout.HasCustomArrangement);

            AssertNoBindingErrors(ui);
        }

        // Custom interactive wiring: ResetArrangement preserves Calibration.VisualToHardware.
        int[] customWiring = [1, 0, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11];
        var customConfig = BarsConfig();
        customConfig.Devices[0].Calibration = new SegmentCalibration { VisualToHardware = [.. customWiring] };
        await using (var ui = UiHarness.Create(customConfig))
        {
            ui.ShowPage(AppPage.Layout);
            var layout = ui.Main.LayoutPage;
            var bars = ui.Main.Devices[0];
            layout.SelectedDevice = bars;
            layout.ShowSelectionOnLight = false;

            await layout.StartArrangeCommand.ExecuteAsync(null);
            layout.SelectedSegments = [0, 1, 2];
            layout.ArrangeInLineCommand.Execute("LeftToRight");
            Assert.NotNull(bars.Model.CustomLayout);

            layout.ResetArrangementCommand.Execute(null);
            Assert.Null(bars.Model.CustomLayout);
            Assert.False(layout.HasCustomArrangement);
            Assert.Equal(customWiring, bars.Model.Calibration.VisualToHardware);
            Assert.Equal(customWiring, layout.VisualToHardware);
            Assert.Equal("Back to the model's shape.", layout.ArrangeStatus);
            Assert.Equal(DeviceShapeKind.DualLightBars, layout.DeviceLayout!.Shape);

            AssertNoBindingErrors(ui);
        }
    }

    [AvaloniaFact]
    public async Task Perimeter_preset_matches_inset_and_legacy_configs_and_preview_handles_stay_clamped()
    {
        // Legacy full-span saved perimeter config (From = 0, To = 1 on all 4 edges).
        var legacyDevice = new DeviceConfig
        {
            Name = "Legacy Strip",
            Sku = "H6199",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:11",
            SegmentCount = 15,
            Runs =
            [
                new SegmentRun { Start = 0, Count = 3, Edge = EdgePreset.Left, From = 0, To = 1, Depth = 0.15, Reverse = true },
                new SegmentRun { Start = 3, Count = 5, Edge = EdgePreset.Top, From = 0, To = 1, Depth = 0.15, Reverse = false },
                new SegmentRun { Start = 8, Count = 3, Edge = EdgePreset.Right, From = 0, To = 1, Depth = 0.15, Reverse = false },
                new SegmentRun { Start = 11, Count = 4, Edge = EdgePreset.Bottom, From = 0, To = 1, Depth = 0.15, Reverse = true },
            ],
        };

        // New inset perimeter config with non-default depth.
        var insetDevice = new DeviceConfig
        {
            Name = "Inset Strip",
            Sku = "H6199",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:12",
            SegmentCount = 15,
            Runs = LayoutBuilder.Perimeter(3, 5, 3, 4, StartCorner.BottomLeft, clockwise: true, depth: 0.12),
        };

        // Custom partial edge runs should still be treated as custom.
        var customDevice = new DeviceConfig
        {
            Name = "Custom Strip",
            Sku = "H6199",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:13",
            SegmentCount = 15,
            Runs =
            [
                new SegmentRun { Start = 0, Count = 3, Edge = EdgePreset.Left, From = 0.3, To = 0.7, Depth = 0.15, Reverse = true },
                new SegmentRun { Start = 3, Count = 5, Edge = EdgePreset.Top, From = 0, To = 1, Depth = 0.15, Reverse = false },
                new SegmentRun { Start = 8, Count = 3, Edge = EdgePreset.Right, From = 0.3, To = 0.7, Depth = 0.15, Reverse = false },
                new SegmentRun { Start = 11, Count = 4, Edge = EdgePreset.Bottom, From = 0, To = 1, Depth = 0.15, Reverse = true },
            ],
        };

        await using var ui = UiHarness.Create(new AppConfig
        {
            Capture = { Backend = CaptureBackendKind.TestEdges },
            Devices = [legacyDevice, insetDevice, customDevice],
        });

        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;

        layout.SelectedDevice = ui.Main.Devices[0];
        UiHarness.Pump();
        Assert.Equal(ShapePresetKind.StripAround, layout.ShapePreset);
        Assert.False(layout.IsCustomShape);
        Assert.Equal(StartCorner.BottomLeft, layout.PerimeterStart.Value);
        Assert.True(layout.PerimeterClockwise);

        layout.SelectedDevice = ui.Main.Devices[1];
        UiHarness.Pump();
        Assert.Equal(ShapePresetKind.StripAround, layout.ShapePreset);
        Assert.False(layout.IsCustomShape);
        Assert.Equal(StartCorner.BottomLeft, layout.PerimeterStart.Value);
        Assert.True(layout.PerimeterClockwise);

        layout.SelectedDevice = ui.Main.Devices[2];
        UiHarness.Pump();
        Assert.True(layout.IsCustomShape);

        // Select a single edge segment on the inset perimeter in Step 3 and capture a screenshot.
        layout.SelectedDevice = ui.Main.Devices[1];
        layout.CurrentStep = LayoutStep.ScreenAreas;
        layout.ShowSelectionOnLight = false;
        layout.SelectedSegments = [0];
        UiHarness.Pump();
        ui.Screenshot("layout-step3-perimeter-single-segment");

        // Verify geometric invariants of HandleCentres, HitCorner, MoveGripCentre, and HitGrip.
        var content = new Rect(40, 40, 560, 315);
        var halfHandle = ScreenPreview.HandleSize * 0.5;
        var edgeSelections = new[]
        {
            new Rect(content.Left, content.Top, 112, 47),                     // top-left
            new Rect(content.Right - 112, content.Top, 112, 47),              // top-right
            new Rect(content.Left, content.Bottom - 47, 140, 47),             // bottom-left
            new Rect(content.Right - 140, content.Bottom - 47, 140, 47),      // bottom-right
            new Rect(content.Left, content.Top + 47, 84, 73),                 // left edge
            new Rect(content.Right - 84, content.Top + 47, 84, 73),           // right edge
            content,                                                           // full screen
        };

        foreach (var sel in edgeSelections)
        {
            var centres = ScreenPreview.HandleCentres(sel, content);
            Assert.Equal(4, centres.Length);
            foreach (var c in centres)
            {
                Assert.True(c.X - halfHandle >= content.Left, $"Handle {c} extends past left edge of {content}.");
                Assert.True(c.X + halfHandle <= content.Right, $"Handle {c} extends past right edge of {content}.");
                Assert.True(c.Y - halfHandle >= content.Top, $"Handle {c} extends past top edge of {content}.");
                Assert.True(c.Y + halfHandle <= content.Bottom, $"Handle {c} extends past bottom edge of {content}.");
            }

            // Move grip stays strictly inside contentRect and away from the centered single-segment label.
            var grip = ScreenPreview.MoveGripCentre(sel, content);
            Assert.True(grip.X - ScreenPreview.GripRadius >= content.Left);
            Assert.True(grip.X + ScreenPreview.GripRadius <= content.Right);
            Assert.True(grip.Y - ScreenPreview.GripRadius >= content.Top);
            Assert.True(grip.Y + ScreenPreview.GripRadius <= content.Bottom);
            var distFromCenter = double.Hypot(grip.X - sel.Center.X, grip.Y - sel.Center.Y);
            Assert.True(distFromCenter > ScreenPreview.GripRadius, $"Grip {grip} covers label center {sel.Center} for {sel}.");

            // >= 22x22 px hit box around the move grip.
            Assert.True(ScreenPreview.HitGrip(sel, content, grip + new Point(11, 11)));
            Assert.True(ScreenPreview.HitGrip(sel, content, grip + new Point(-11, -11)));
            Assert.False(ScreenPreview.HitGrip(sel, content, grip + new Point(12, 0)));
        }

        // Normal selection: >= 22x22 px hit box around each corner handle.
        var normal = new Rect(content.Left + 100, content.Top + 80, 120, 90);
        var normalCentres = ScreenPreview.HandleCentres(normal, content);
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(i, ScreenPreview.HitCorner(normal, content, normalCentres[i] + new Point(11, 11)));
            Assert.Equal(i, ScreenPreview.HitCorner(normal, content, normalCentres[i] + new Point(-11, -11)));
            Assert.Equal(-1, ScreenPreview.HitCorner(normal, content, normalCentres[i] + new Point(12, 0)));
        }

        // Tiny selection: effective hit radius shrinks so adjacent corners do not overlap.
        var tiny = new Rect(content.Left + 100, content.Top + 80, 14, 14);
        var tinyCentres = ScreenPreview.HandleCentres(tiny, content);
        Assert.Equal(0, ScreenPreview.HitCorner(tiny, content, tinyCentres[0]));
        Assert.Equal(1, ScreenPreview.HitCorner(tiny, content, tinyCentres[1]));
        Assert.Equal(2, ScreenPreview.HitCorner(tiny, content, tinyCentres[2]));
        Assert.Equal(3, ScreenPreview.HitCorner(tiny, content, tinyCentres[3]));
        // Midpoint between corner 0 and corner 1 is outside both shrunk hit targets.
        var midTop = new Point((tinyCentres[0].X + tinyCentres[1].X) * 0.5, tinyCentres[0].Y);
        Assert.Equal(-1, ScreenPreview.HitCorner(tiny, content, midTop));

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

    /// <summary>
    /// A strip with <paramref name="count"/> segments up the left of the screen, across the top and down the right
    /// (or all across the top).
    /// </summary>
    private static AppConfig StripConfig(int count, bool topOnly = false)
    {
        var side = count / 4;
        var strip = new DeviceConfig
        {
            Name = "Long strip",
            Sku = "H619A",
            Transport = TransportKind.Lan,
            Address = "LAN",
            SegmentCount = count,
            RazerStartDelayMs = 0,
            Runs = topOnly
                ? [new SegmentRun { Start = 0, Count = count, Edge = EdgePreset.Top }]
                :
                [
                    new SegmentRun { Start = 0, Count = side, Edge = EdgePreset.Left, Reverse = true },
                    new SegmentRun { Start = side, Count = count - (2 * side), Edge = EdgePreset.Top },
                    new SegmentRun { Start = count - side, Count = side, Edge = EdgePreset.Right },
                ],
        };
        return new AppConfig
        {
            Capture = { Backend = CaptureBackendKind.TestEdges },
            Devices = [strip],
        };
    }

    /// <summary>Opens the Layout page with the first light arranged by hand.</summary>
    private static async Task<(LayoutPageViewModel Layout, DeviceViewModel Device, DeviceShapeView View)> ArrangeAsync(UiHarness ui)
    {
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var device = ui.Main.Devices[0];
        layout.SelectedDevice = device;
        await layout.StartArrangeCommand.ExecuteAsync(null);
        UiHarness.Pump();
        var view = Assert.IsType<DeviceShapeView>(ArrangeView(ui));
        view.BringIntoView();
        UiHarness.Pump();
        return (layout, device, view);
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

    private static RectN[] Bounds(DeviceViewModel device)
    {
        var count = Math.Max(1, device.Model.EffectiveSegmentCount);
        if (device.Model.CustomLayout is { } custom)
        {
            return [.. custom.Nodes.Take(count).Select(n => n.Bounds)];
        }

        var projected = CustomSegmentLayout.FromLayout(DeviceGeometryBuilder.Build(device.Model));
        return [.. projected.Nodes.Take(count).Select(n => n.Bounds)];
    }

    private static void AssertClose(RectN expected, RectN actual)
    {
        Assert.Equal(expected.X, actual.X, 6);
        Assert.Equal(expected.Y, actual.Y, 6);
        Assert.Equal(expected.W, actual.W, 6);
        Assert.Equal(expected.H, actual.H, 6);
    }

    private static void AssertNoBindingErrors(UiHarness ui) =>
        Assert.True(ui.BindingErrors.Count == 0, "Binding errors:\n" + string.Join("\n", ui.BindingErrors.Distinct()));

    [AvaloniaFact]
    public async Task Custom_region_edits_sort_mappings_and_raise_notifications_across_all_paths()
    {
        await using var ui = UiHarness.Create(BarsConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var bars = ui.Main.Devices[0];
        layout.SelectedDevice = bars;
        layout.CurrentStep = LayoutStep.ScreenAreas;

        var hasCustomRegionNotifications = 0;
        layout.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(LayoutPageViewModel.HasCustomRegions))
            {
                hasCustomRegionNotifications++;
            }
        };

        // AssignRegionToSelection sorts SegmentRegions and notifies HasCustomRegions.
        layout.SelectedSegments = [5, 1];
        hasCustomRegionNotifications = 0;
        layout.AssignRegionToSelection(new RectN(0.1, 0.2, 0.3, 0.4));
        Assert.True(layout.HasCustomRegions);
        Assert.Equal([1, 5], bars.Model.SegmentRegions.Select(r => r.SegmentIndex));
        Assert.True(hasCustomRegionNotifications >= 1);

        // EditZones inserts out-of-order segment, sorts SegmentRegions, and notifies HasCustomRegions.
        var originalZone = LayoutBuilder.ResolveVisualZones(bars.Model)[3]!.Value;
        var movedZone = new RectN(0.2, 0.3, originalZone.W, originalZone.H);
        hasCustomRegionNotifications = 0;
        layout.EditZonesCommand.Execute(new ZoneEdit([3], originalZone, movedZone));
        Assert.Equal([1, 3, 5], bars.Model.SegmentRegions.Select(r => r.SegmentIndex));
        Assert.True(hasCustomRegionNotifications >= 1);

        // ResetSelectedAreas removes selected custom regions and notifies HasCustomRegions.
        layout.SelectedSegments = [3];
        hasCustomRegionNotifications = 0;
        layout.ResetSelectedAreasCommand.Execute(null);
        Assert.Equal([1, 5], bars.Model.SegmentRegions.Select(r => r.SegmentIndex));
        Assert.True(layout.HasCustomRegions);
        Assert.True(hasCustomRegionNotifications >= 1);

        // ClearCustomRegions clears all custom regions and notifies HasCustomRegions.
        hasCustomRegionNotifications = 0;
        layout.ClearCustomRegionsCommand.Execute(null);
        Assert.Empty(bars.Model.SegmentRegions);
        Assert.False(layout.HasCustomRegions);
        Assert.True(hasCustomRegionNotifications >= 1);

        AssertNoBindingErrors(ui);
    }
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

        // On Settings, snap and adaptive smoothing live inside Advanced colour tuning and only apply to Responsive.
        ui.ShowPage(AppPage.Settings);
        settings.ShowAdvancedColour = true;
        UiHarness.Pump();
        var toggle = ui.Window.GetVisualDescendants().OfType<ToggleSwitch>().Single(t => (t.OnContent as string)?.StartsWith("Adaptive smoothing", StringComparison.Ordinal) == true);
        Assert.False(toggle.IsEnabled);
        Assert.Contains(ui.VisibleTexts(), t => t.Contains("Applies when Smooth blend is off", StringComparison.Ordinal));

        settings.IsBlendTransition = false;
        UiHarness.Pump();
        Assert.True(toggle.IsEnabled);
        Assert.Equal(Sparkie.Core.Color.TransitionStyle.Responsive, ui.Host.Config.Color.Transition);
        Assert.DoesNotContain("Ignore small changes", ui.VisibleTexts());
        Assert.True(ui.BindingErrors.Count == 0, string.Join("\n", ui.BindingErrors));
    }
}
