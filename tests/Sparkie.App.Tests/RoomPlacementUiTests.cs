using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Sparkie.App.Controls;
using Sparkie.App.ViewModels;
using Sparkie.Core.Color;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Layout;
using Xunit;

namespace Sparkie.App.Tests;

/// <summary>Multi-device 2D Room Placement on LayoutPage and ScreenPreview.</summary>
public sealed class RoomPlacementUiTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    [AvaloniaFact]
    public async Task Legacy_config_renders_in_LayerLanes_and_SyncPage_glow_works_with_ShowLightsAround_false()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Layout);
        var preview = Preview(ui);

        // Legacy demo config has no room transforms: all devices render in legacy LayerLanes.
        Assert.False(ui.Main.LayoutPage.IsRoomPlacementMode);
        Assert.All(ui.Main.Devices, d => Assert.False(d.Model.HasRoomTransform));
        Assert.NotNull(preview.GetLightBlockRect(ui.Main.Devices[0].Id, 0));
        Assert.Null(preview.GetRoomDeviceBounds(ui.Main.Devices[0].Id));

        // SyncPage keeps ShowLightsAround == false and ShowGlow == true.
        ui.ShowPage(AppPage.Sync);
        var syncPreview = Assert.Single(ui.Window.GetVisualDescendants().OfType<ScreenPreview>());
        Assert.False(syncPreview.ShowLightsAround);
        Assert.True(syncPreview.ShowGlow);
        Assert.False(syncPreview.IsRoomPlacementMode);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task RoomPlacement_supports_multi_device_drag_scale_rotate_click_select_undo_redo_and_persistence()
    {
        var config = MultiLightDeskConfig();
        string configPath;
        await using (var ui = UiHarness.Create(config))
        {
            configPath = ui.ConfigPath;
            ui.ShowPage(AppPage.Layout);
            var layout = ui.Main.LayoutPage;
            var preview = Preview(ui);

            // Enable Room Placement mode.
            layout.IsRoomPlacementMode = true;
            UiHarness.Pump();

            Assert.True(preview.IsRoomPlacementMode);
            Assert.False(preview.AllowRegionSelection);

            var strip = ui.Main.Devices[0];
            var bars = ui.Main.Devices[1];
            var lamp = ui.Main.Devices[2];

            // All three lights are rendered on the unified room stage.
            Assert.NotNull(preview.GetRoomDeviceBounds(strip.Id));
            Assert.NotNull(preview.GetRoomDeviceBounds(bars.Id));
            Assert.NotNull(preview.GetRoomDeviceBounds(lamp.Id));

            // Click the desk lamp directly on ScreenPreview to select it without using the top ListBox.
            Assert.Same(strip, layout.SelectedDevice);
            var lampBounds = preview.GetRoomDeviceBounds(lamp.Id)!.Value;
            Click(ui.Window, preview, lampBounds.Center);
            Assert.Same(lamp, layout.SelectedDevice);

            // Drag the lamp to a new room position (right-bottom of monitor).
            var lampStart = preview.GetRoomDeviceBounds(lamp.Id)!.Value.Center;
            DragAcross(ui.Window, preview, lampStart, new Point(lampStart.X + 70, lampStart.Y - 35));
            Assert.True(lamp.Model.HasRoomTransform);
            var movedX = lamp.Model.CanvasX!.Value;
            var movedY = lamp.Model.CanvasY!.Value;

            // Scale the lamp via its top-right corner handle.
            var scaleHandle = preview.GetRoomScaleHandle(lamp.Id, 1)!.Value;
            var scaleCenter = preview.GetRoomDeviceBounds(lamp.Id)!.Value.Center;
            var scaleTarget = new Point(
                scaleCenter.X + ((scaleHandle.X - scaleCenter.X) * 1.45),
                scaleCenter.Y + ((scaleHandle.Y - scaleCenter.Y) * 1.45));
            DragAcross(ui.Window, preview, scaleHandle, scaleTarget);
            Assert.True(lamp.Model.CanvasScale > 1.05, $"Expected lamp scale > 1.05, got {lamp.Model.CanvasScale}");
            var scaledValue = lamp.Model.CanvasScale!.Value;

            // Rotate the lamp via its top rotation handle.
            var rotateHandle = preview.GetRoomRotateHandle(lamp.Id)!.Value;
            DragAcross(ui.Window, preview, rotateHandle, new Point(rotateHandle.X + 35, rotateHandle.Y + 20));
            Assert.True(Math.Abs(lamp.Model.CanvasRotationDeg ?? 0) > 5.0, $"Expected non-zero rotation, got {lamp.Model.CanvasRotationDeg}");
            var rotatedDeg = lamp.Model.CanvasRotationDeg!.Value;

            // Ctrl+Z undoes rotation, Ctrl+Y redoes rotation.
            ui.Window.KeyPressQwerty(PhysicalKey.Z, RawInputModifiers.Control);
            UiHarness.Pump();
            Assert.Equal(0.0, lamp.Model.CanvasRotationDeg ?? 0.0, precision: 2);
            Assert.Equal(scaledValue, lamp.Model.CanvasScale!.Value, precision: 3);

            ui.Window.KeyPressQwerty(PhysicalKey.Y, RawInputModifiers.Control);
            UiHarness.Pump();
            Assert.Equal(rotatedDeg, lamp.Model.CanvasRotationDeg!.Value, precision: 2);

            // Also place the other two devices so all three lights have saved positions for screenshot & reload check.
            layout.CommitRoomTransformCommand.Execute(new RoomTransformEdit(strip.Id, new RoomTransform(0.5, 0.5, 1.0, 0.0)));
            layout.CommitRoomTransformCommand.Execute(new RoomTransformEdit(bars.Id, new RoomTransform(-0.18, 0.5, 0.9, -12.0)));
            UiHarness.Pump();

            // Capture visual verification screenshot of multi-device Room Placement mode.
            ui.Screenshot("layout-room-placement");

            // Save config to disk and verify persistence on reload.
            layout.SaveLayoutCommand.Execute(null);
            UiHarness.Pump();

            var reloaded = ConfigStore.Load(configPath, out var problem);
            Assert.Null(problem);
            var reloadedLamp = Assert.Single(reloaded.Devices, d => d.Id == lamp.Id);
            Assert.Equal(movedX, reloadedLamp.CanvasX!.Value, precision: 3);
            Assert.Equal(movedY, reloadedLamp.CanvasY!.Value, precision: 3);
            Assert.Equal(scaledValue, reloadedLamp.CanvasScale!.Value, precision: 3);
            Assert.Equal(rotatedDeg, reloadedLamp.CanvasRotationDeg!.Value, precision: 2);
            Assert.Empty(ui.BindingErrors);
        }
    }

    [AvaloniaFact]
    public async Task SyncZonesFromPosition_updates_SegmentRegions_explicitly_without_overwriting_during_drag()
    {
        await using var ui = UiHarness.Create(MultiLightDeskConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var lamp = ui.Main.Devices[2];
        layout.SelectedDevice = lamp;

        // Establish a manual SegmentRegion on the lamp.
        var manualArea = new RectN(0.10, 0.10, 0.20, 0.20);
        lamp.Model.SegmentRegions = [new SegmentRegionMapping { SegmentIndex = 0, Area = manualArea }];
        ui.Main.NotifyDeviceChanged(lamp);
        UiHarness.Pump();

        // Moving the lamp in Room Placement mode MUST NOT silently overwrite manual SegmentRegions.
        layout.IsRoomPlacementMode = true;
        layout.CommitRoomTransformCommand.Execute(new RoomTransformEdit(lamp.Id, new RoomTransform(1.2, 1.2, 0.9, 0.0)));
        UiHarness.Pump();

        var unchanged = Assert.Single(lamp.Model.SegmentRegions);
        Assert.Equal(manualArea, unchanged.Area);

        // Clicking "Sync zones from position" with existing custom regions shows confirmation without overwriting.
        layout.SyncZonesFromPositionCommand.Execute(null);
        UiHarness.Pump();

        Assert.True(layout.NeedsSyncZonesConfirm);
        var stillUnchanged = Assert.Single(lamp.Model.SegmentRegions);
        Assert.Equal(manualArea, stillUnchanged.Area);

        // Cancelling keeps the manual regions and hides the confirmation banner.
        layout.CancelSyncZonesCommand.Execute(null);
        UiHarness.Pump();

        Assert.False(layout.NeedsSyncZonesConfirm);
        Assert.Equal(manualArea, Assert.Single(lamp.Model.SegmentRegions).Area);

        // Triggering again and confirming replaces custom regions with the projected bottom-right zone.
        layout.SyncZonesFromPositionCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(layout.NeedsSyncZonesConfirm);

        // Capture visual verification screenshot with the confirmation banner and Step 3 notice visible.
        ui.Screenshot("layout-room-placement-confirm");

        layout.ConfirmSyncZonesCommand.Execute(null);
        UiHarness.Pump();

        Assert.False(layout.NeedsSyncZonesConfirm);
        var synced = Assert.Single(lamp.Model.SegmentRegions);
        Assert.NotEqual(manualArea, synced.Area);
        Assert.True(synced.Area.Right > 0.95 && synced.Area.Bottom > 0.95, $"Expected bottom-right zone, got {synced.Area}");
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task SyncZonesFromPosition_applies_immediately_without_custom_regions_and_clears_confirm_on_context_changes()
    {
        await using var ui = UiHarness.Create(MultiLightDeskConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var strip = ui.Main.Devices[0];
        var lamp = ui.Main.Devices[2];

        // Light without custom regions syncs immediately with no confirmation banner.
        layout.SelectedDevice = lamp;
        Assert.False(layout.HasCustomRegions);
        layout.IsRoomPlacementMode = true;
        layout.CommitRoomTransformCommand.Execute(new RoomTransformEdit(lamp.Id, new RoomTransform(1.2, 1.2, 0.9, 0.0)));
        layout.SyncZonesFromPositionCommand.Execute(null);
        UiHarness.Pump();

        Assert.False(layout.NeedsSyncZonesConfirm);
        Assert.True(layout.HasCustomRegions);

        // Now that lamp has custom regions, triggering Sync opens the banner; switching device clears it.
        layout.SyncZonesFromPositionCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(layout.NeedsSyncZonesConfirm);

        layout.SelectedDevice = strip;
        UiHarness.Pump();
        Assert.False(layout.NeedsSyncZonesConfirm);

        // Re-trigger on lamp; exiting Room Placement clears the banner.
        layout.SelectedDevice = lamp;
        layout.IsRoomPlacementMode = true;
        layout.SyncZonesFromPositionCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(layout.NeedsSyncZonesConfirm);

        layout.IsRoomPlacementMode = false;
        UiHarness.Pump();
        Assert.False(layout.NeedsSyncZonesConfirm);

        // Re-trigger on lamp; switching layout steps clears the banner and exits Room Placement.
        layout.IsRoomPlacementMode = true;
        layout.SyncZonesFromPositionCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(layout.NeedsSyncZonesConfirm);

        layout.GoToStepCommand.Execute(nameof(LayoutStep.Orientation));
        UiHarness.Pump();
        Assert.False(layout.NeedsSyncZonesConfirm);
        Assert.False(layout.IsRoomPlacementMode);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task RoomPlacement_auto_exits_on_step_changes_orientation_checks_and_arrange_mode()
    {
        await using var ui = UiHarness.Create(MultiLightDeskConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        layout.WalkStepDelay = TimeSpan.FromMilliseconds(20);

        // Switching to Shape via GoToStep exits Room Placement.
        layout.IsRoomPlacementMode = true;
        layout.GoToStepCommand.Execute(nameof(LayoutStep.Shape));
        UiHarness.Pump();
        Assert.Equal(LayoutStep.Shape, layout.CurrentStep);
        Assert.False(layout.IsRoomPlacementMode);

        // Switching to Orientation via GoToStep exits Room Placement.
        layout.IsRoomPlacementMode = true;
        layout.GoToStepCommand.Execute(nameof(LayoutStep.Orientation));
        UiHarness.Pump();
        Assert.Equal(LayoutStep.Orientation, layout.CurrentStep);
        Assert.False(layout.IsRoomPlacementMode);

        // Switching to ScreenAreas via GoToStep exits Room Placement and unlocks region selection.
        layout.IsRoomPlacementMode = true;
        layout.GoToStepCommand.Execute(nameof(LayoutStep.ScreenAreas));
        UiHarness.Pump();
        Assert.Equal(LayoutStep.ScreenAreas, layout.CurrentStep);
        Assert.False(layout.IsRoomPlacementMode);
        Assert.True(layout.AllowStageRegionSelection);

        // Re-clicking the current step in the stepper also exits Room Placement.
        layout.IsRoomPlacementMode = true;
        layout.GoToStepCommand.Execute(nameof(LayoutStep.ScreenAreas));
        UiHarness.Pump();
        Assert.False(layout.IsRoomPlacementMode);

        // Setting CurrentStep directly also exits Room Placement.
        layout.IsRoomPlacementMode = true;
        layout.CurrentStep = LayoutStep.Orientation;
        UiHarness.Pump();
        Assert.False(layout.IsRoomPlacementMode);

        // Starting PlayWalk exits Room Placement.
        layout.IsRoomPlacementMode = true;
        await layout.PlayWalkCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.False(layout.IsRoomPlacementMode);
        await layout.StopWalkAsync();

        // Starting SegmentCalibration exits Room Placement.
        layout.IsRoomPlacementMode = true;
        await layout.StartSegmentCalibrationCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.False(layout.IsRoomPlacementMode);
        await layout.CancelSegmentCalibrationAsync();

        // Entering Arrange mode exits Room Placement.
        layout.IsRoomPlacementMode = true;
        await layout.StartArrangeCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.True(layout.IsArrangeMode);
        Assert.False(layout.IsRoomPlacementMode);
        layout.FinishArrangeCommand.Execute(null);
        UiHarness.Pump();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task RoomPlacement_has_single_undo_redo_pair_and_step3_notice_replaces_screen_draw_hints()
    {
        await using var ui = UiHarness.Create(MultiLightDeskConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;

        Assert.Equal(LayoutStep.ScreenAreas, layout.CurrentStep);
        Assert.True(layout.AllowStageRegionSelection);

        // Enable Room Placement mode on Step 3.
        layout.IsRoomPlacementMode = true;
        UiHarness.Pump();

        Assert.False(layout.AllowStageRegionSelection);

        // Only one visible Undo button and one visible Redo button on the Layout page.
        var visibleButtons = ui.Window.GetVisualDescendants().OfType<Button>().Where(b => b.IsVisible).ToList();
        Assert.Single(visibleButtons, b => string.Equals(b.Content as string, "Undo", StringComparison.Ordinal));
        Assert.Single(visibleButtons, b => string.Equals(b.Content as string, "Redo", StringComparison.Ordinal));

        // Step 3 hides ScreenDrawHint and static region-drawing copy while Room Placement is active.
        var allTextBlocks = ui.Window.GetVisualDescendants().OfType<TextBlock>().ToList();
        var drawHintBlocks = allTextBlocks.Where(t =>
            t.Text is not null &&
            (t.Text.Contains("draw a custom area", StringComparison.Ordinal) ||
             t.Text.Contains("drag the round grip to move its area", StringComparison.Ordinal))).ToList();
        Assert.NotEmpty(drawHintBlocks);
        Assert.All(drawHintBlocks, t => Assert.False(t.IsVisible));

        // Step 3 shows the Room Placement notice and Exit room placement button.
        Assert.Contains(allTextBlocks, t =>
            t.IsVisible &&
            t.Text is not null &&
            t.Text.Contains("Room placement is active", StringComparison.Ordinal));

        var exitButton = Assert.Single(visibleButtons, b =>
            string.Equals(b.Content as string, "Exit room placement", StringComparison.Ordinal));
        exitButton.BringIntoView();
        UiHarness.Pump();
        ui.Screenshot("layout-room-placement-step3-notice");
        exitButton.Command!.Execute(exitButton.CommandParameter);
        UiHarness.Pump();

        Assert.False(layout.IsRoomPlacementMode);
        Assert.True(layout.AllowStageRegionSelection);
        Assert.All(drawHintBlocks, t => Assert.True(t.IsVisible));
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task RoomPlacement_streams_live_summary_during_drag_scale_rotate_and_commits_single_undo_entry()
    {
        await using var ui = UiHarness.Create(MultiLightDeskConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var preview = Preview(ui);
        var lamp = ui.Main.Devices[2];

        layout.SelectedDevice = lamp;
        layout.IsRoomPlacementMode = true;
        UiHarness.Pump();

        Assert.Equal("Auto-placed", layout.RoomTransformSummary);

        // Drag the lamp across multiple intermediate moves without releasing yet.
        var bounds = preview.GetRoomDeviceBounds(lamp.Id)!.Value;
        var start = preview.TranslatePoint(bounds.Center, ui.Window)!.Value;
        var mid = preview.TranslatePoint(new Point(bounds.Center.X + 40, bounds.Center.Y - 20), ui.Window)!.Value;
        var end = preview.TranslatePoint(new Point(bounds.Center.X + 85, bounds.Center.Y - 45), ui.Window)!.Value;

        ui.Window.MouseDown(start, MouseButton.Left);
        UiHarness.Pump();

        ui.Window.MouseMove(mid);
        UiHarness.Pump();
        var midSummary = layout.RoomTransformSummary;
        Assert.NotEqual("Auto-placed", midSummary);
        Assert.False(lamp.Model.HasRoomTransform);
        Assert.False(layout.CanUndo);

        ui.Window.MouseMove(end);
        UiHarness.Pump();
        var endLiveSummary = layout.RoomTransformSummary;
        Assert.NotEqual(midSummary, endLiveSummary);
        Assert.False(lamp.Model.HasRoomTransform);
        Assert.False(layout.CanUndo);

        // Releasing commits once and creates a single undo entry.
        ui.Window.MouseUp(end, MouseButton.Left);
        UiHarness.Pump();
        Assert.True(lamp.Model.HasRoomTransform);
        Assert.Equal(endLiveSummary, layout.RoomTransformSummary);
        Assert.True(layout.CanUndo);

        // A single Undo restores the pre-drag auto-placed state.
        layout.UndoCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(lamp.Model.HasRoomTransform);
        Assert.Equal("Auto-placed", layout.RoomTransformSummary);
        Assert.False(layout.CanUndo);

        // Redo restores the committed position, then verify live scale and rotate readouts before release.
        layout.RedoCommand.Execute(null);
        UiHarness.Pump();
        var committedSummary = layout.RoomTransformSummary;

        var scaleHandle = preview.GetRoomScaleHandle(lamp.Id, 1)!.Value;
        var scaleCenter = preview.GetRoomDeviceBounds(lamp.Id)!.Value.Center;
        var scaleStart = preview.TranslatePoint(scaleHandle, ui.Window)!.Value;
        var scaleTarget = preview.TranslatePoint(
            new Point(scaleCenter.X + ((scaleHandle.X - scaleCenter.X) * 1.4), scaleCenter.Y + ((scaleHandle.Y - scaleCenter.Y) * 1.4)),
            ui.Window)!.Value;

        ui.Window.MouseDown(scaleStart, MouseButton.Left);
        UiHarness.Pump();
        ui.Window.MouseMove(scaleTarget);
        UiHarness.Pump();
        Assert.NotEqual(committedSummary, layout.RoomTransformSummary);
        ui.Window.MouseUp(scaleTarget, MouseButton.Left);
        UiHarness.Pump();

        var afterScaleSummary = layout.RoomTransformSummary;
        var rotateHandle = preview.GetRoomRotateHandle(lamp.Id)!.Value;
        var rotateStart = preview.TranslatePoint(rotateHandle, ui.Window)!.Value;
        var rotateTarget = preview.TranslatePoint(new Point(rotateHandle.X + 40, rotateHandle.Y + 25), ui.Window)!.Value;

        ui.Window.MouseDown(rotateStart, MouseButton.Left);
        UiHarness.Pump();
        ui.Window.MouseMove(rotateTarget);
        UiHarness.Pump();
        Assert.NotEqual(afterScaleSummary, layout.RoomTransformSummary);
        ui.Window.MouseUp(rotateTarget, MouseButton.Left);
        UiHarness.Pump();

        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task RoomPlacement_lights_selected_physical_device_via_selection_light_pump()
    {
        var config = MultiLightDeskConfig();
        config.Devices[0].Transport = TransportKind.Lan;
        config.Devices[0].Address = "LAN";
        config.Devices[0].SegmentCount = 4;

        await using var ui = UiHarness.Create(config);
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var framesBefore = ui.Light.RazerFrames.Count;

        layout.IsRoomPlacementMode = true;
        UiHarness.Pump();

        var litAllWhite = await UiHarness.WaitUntilAsync(
            () => ui.Light.RazerFrames.Skip(framesBefore).Any(f => f.Length == 4 && f.All(c => c == Rgb.White)),
            Timeout);
        Assert.True(litAllWhite, "Expected Room Placement mode to highlight the selected light in white.");

        layout.IsRoomPlacementMode = false;
        await layout.StopSelectionLightAsync();
        Assert.False(layout.IsSelectionLit);
    }

    private static AppConfig MultiLightDeskConfig()
    {
        var config = new AppConfig();
        config.Devices.Add(new DeviceConfig
        {
            Id = "monitor-strip",
            Name = "Monitor Strip",
            Sku = "H6199",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:01",
            SegmentCount = 15,
            Runs = LayoutBuilder.Perimeter(3, 5, 3, 4, StartCorner.BottomLeft, clockwise: true),
        });
        config.Devices.Add(new DeviceConfig
        {
            Id = "side-bars",
            Name = "Side Light Bars",
            Sku = "H6056",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:02",
            SegmentCount = 12,
            Runs =
            [
                new SegmentRun { Start = 0, Count = 6, Edge = EdgePreset.Left },
                new SegmentRun { Start = 6, Count = 6, Edge = EdgePreset.Right },
            ],
        });
        config.Devices.Add(new DeviceConfig
        {
            Id = "desk-lamp",
            Name = "Desk Lamp",
            Sku = "H6008",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:03",
            SegmentCount = 1,
            Runs = [new SegmentRun { Start = 0, Count = 1, Edge = EdgePreset.FullScreen }],
        });
        return config;
    }

    private static ScreenPreview Preview(UiHarness ui) =>
        ui.Window.GetVisualDescendants().OfType<ScreenPreview>().Single(p => p.Name == "PreviewControl");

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
}
