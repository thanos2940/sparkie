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

        // Clicking "Sync zones from position" with existing custom regions opens the inline confirmation without overwriting yet.
        layout.SyncZonesFromPositionCommand.Execute(null);
        UiHarness.Pump();

        Assert.True(layout.NeedsSyncZonesConfirm);
        Assert.Contains("1 custom screen area", layout.SyncZonesConfirmText, StringComparison.Ordinal);
        Assert.Equal(manualArea, Assert.Single(lamp.Model.SegmentRegions).Area);

        // Cancelling keeps custom regions intact.
        layout.CancelSyncZonesCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(layout.NeedsSyncZonesConfirm);
        Assert.Equal(manualArea, Assert.Single(lamp.Model.SegmentRegions).Area);

        // Re-triggering and confirming replaces SegmentRegions and shows the post-sync status with Undo.
        layout.SyncZonesFromPositionCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(layout.NeedsSyncZonesConfirm);

        layout.ConfirmSyncZonesCommand.Execute(null);
        UiHarness.Pump();

        Assert.False(layout.NeedsSyncZonesConfirm);
        var synced = Assert.Single(lamp.Model.SegmentRegions);
        Assert.NotEqual(manualArea, synced.Area);
        Assert.True(synced.Area.Right > 0.95 && synced.Area.Bottom > 0.95, $"Expected bottom-right zone, got {synced.Area}");
        Assert.True(layout.HasSyncZonesStatus);
        Assert.Contains("1 segment zone", layout.SyncZonesStatus, StringComparison.Ordinal);
        Assert.True(layout.CanUndo);

        // Clicking Undo restores the manual region and clears the status strip.
        layout.UndoCommand.Execute(null);
        UiHarness.Pump();
        Assert.Equal(manualArea, Assert.Single(lamp.Model.SegmentRegions).Area);
        Assert.False(layout.HasSyncZonesStatus);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task RoomPlacement_auto_exits_on_step_transitions_and_Step2_actions()
    {
        var config = MultiLightDeskConfig();
        config.Devices[0].Transport = TransportKind.Lan;
        config.Devices[0].Address = "LAN";

        await using var ui = UiHarness.Create(config);
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var preview = Preview(ui);

        // Switching from Step 1 -> Step 2 -> Step 3 via CurrentStep and GoToStepCommand always exits room placement.
        layout.CurrentStep = LayoutStep.Shape;
        layout.IsRoomPlacementMode = true;
        UiHarness.Pump();
        Assert.True(preview.IsRoomPlacementMode);

        layout.GoToStepCommand.Execute(nameof(LayoutStep.Orientation));
        UiHarness.Pump();
        Assert.False(layout.IsRoomPlacementMode);
        Assert.False(preview.IsRoomPlacementMode);

        // Switching to Step 3 restores AllowStageRegionSelection immediately.
        layout.IsRoomPlacementMode = true;
        UiHarness.Pump();
        Assert.False(layout.AllowStageRegionSelection);

        layout.GoToStepCommand.Execute(nameof(LayoutStep.ScreenAreas));
        UiHarness.Pump();
        Assert.False(layout.IsRoomPlacementMode);
        Assert.True(layout.AllowStageRegionSelection);
        Assert.True(preview.AllowRegionSelection);

        // Re-clicking Step 3 while room placement is active on Step 3 also exits room placement.
        layout.IsRoomPlacementMode = true;
        UiHarness.Pump();
        Assert.False(layout.AllowStageRegionSelection);

        layout.GoToStepCommand.Execute(nameof(LayoutStep.ScreenAreas));
        UiHarness.Pump();
        Assert.False(layout.IsRoomPlacementMode);
        Assert.True(layout.AllowStageRegionSelection);

        // Direct CurrentStep assignment also exits room placement.
        layout.IsRoomPlacementMode = true;
        UiHarness.Pump();
        layout.CurrentStep = LayoutStep.Orientation;
        UiHarness.Pump();
        Assert.False(layout.IsRoomPlacementMode);

        // Starting PlayWalkAsync while room placement is active exits room placement.
        layout.WalkStepDelay = TimeSpan.FromMilliseconds(20);
        layout.IsRoomPlacementMode = true;
        UiHarness.Pump();
        await layout.PlayWalkCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.False(layout.IsRoomPlacementMode);
        Assert.False(preview.IsRoomPlacementMode);
        await layout.StopWalkAsync();

        // Starting StartSegmentCalibrationAsync while room placement is active exits room placement.
        layout.IsRoomPlacementMode = true;
        UiHarness.Pump();
        await layout.StartSegmentCalibrationCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.False(layout.IsRoomPlacementMode);
        Assert.False(preview.IsRoomPlacementMode);
        await layout.CancelSegmentCalibrationAsync();

        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task RoomPlacement_has_single_Undo_Redo_pair_and_Step3_exit_notice()
    {
        await using var ui = UiHarness.Create(MultiLightDeskConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var strip = ui.Main.Devices[0];

        // Add custom regions on the strip so we can also capture the inline confirmation banner screenshot.
        strip.Model.SegmentRegions = Enumerable.Range(0, 12)
            .Select(i => new SegmentRegionMapping { SegmentIndex = i, Area = new RectN(0.05, 0.05, 0.2, 0.2) })
            .ToList();
        ui.Main.NotifyDeviceChanged(strip);
        layout.CurrentStep = LayoutStep.ScreenAreas;
        layout.IsRoomPlacementMode = true;
        UiHarness.Pump();

        // Exactly one visible Undo button and one visible Redo button on the Layout page.
        var visibleButtons = ui.Window.GetVisualDescendants()
            .OfType<Button>()
            .Where(b => b.IsEffectivelyVisible)
            .ToList();
        Assert.Single(visibleButtons, b => string.Equals(b.Content as string, "Undo", StringComparison.Ordinal));
        Assert.Single(visibleButtons, b => string.Equals(b.Content as string, "Redo", StringComparison.Ordinal));

        // Step 3 ScreenDrawHint explains room placement is active and offers Exit room placement link.
        Assert.Contains("Room placement is active", layout.ScreenDrawHint, StringComparison.Ordinal);
        var exitButton = Assert.Single(visibleButtons, b => string.Equals(b.Content as string, "Exit room placement", StringComparison.Ordinal));

        // Trigger inline confirmation notice and capture screenshot for visual verification.
        layout.SyncZonesFromPositionCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(layout.NeedsSyncZonesConfirm);
        Assert.Contains("12 custom screen areas", layout.SyncZonesConfirmText, StringComparison.Ordinal);
        ui.Screenshot("layout-room-placement-inline-feedback");

        // Clicking the Exit room placement link exits room placement and restores Step 3 drawing.
        exitButton.Command!.Execute(exitButton.CommandParameter);
        UiHarness.Pump();
        Assert.False(layout.IsRoomPlacementMode);
        Assert.False(layout.NeedsSyncZonesConfirm);
        Assert.True(layout.AllowStageRegionSelection);
        Assert.DoesNotContain("Room placement is active", layout.ScreenDrawHint, StringComparison.Ordinal);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task RoomPlacement_streams_live_transform_summary_during_drag_and_commits_single_undo_step()
    {
        await using var ui = UiHarness.Create(MultiLightDeskConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var preview = Preview(ui);
        var lamp = ui.Main.Devices[2];

        layout.SelectedDevice = lamp;
        layout.IsRoomPlacementMode = true;
        UiHarness.Pump();

        Assert.StartsWith("Auto-placed", layout.RoomTransformSummary, StringComparison.Ordinal);
        Assert.False(layout.CanUndo);

        // Start dragging the lamp without releasing the mouse button yet.
        var startLocal = preview.GetRoomDeviceBounds(lamp.Id)!.Value.Center;
        var midLocal = new Point(startLocal.X + 40, startLocal.Y - 20);
        var endLocal = new Point(startLocal.X + 80, startLocal.Y - 40);

        preview.BringIntoView();
        UiHarness.Pump();
        var pStart = preview.TranslatePoint(startLocal, ui.Window)!.Value;
        var pMid = preview.TranslatePoint(midLocal, ui.Window)!.Value;
        var pEnd = preview.TranslatePoint(endLocal, ui.Window)!.Value;

        ui.Window.MouseDown(pStart, MouseButton.Left);
        UiHarness.Pump();

        // First move: RoomTransformSummary updates live while model and undo stack remain untouched.
        ui.Window.MouseMove(pMid);
        UiHarness.Pump();
        var midSummary = layout.RoomTransformSummary;
        Assert.DoesNotContain("Auto-placed", midSummary, StringComparison.Ordinal);
        Assert.NotNull(layout.LiveRoomTransform);
        Assert.False(lamp.Model.HasRoomTransform);
        Assert.False(layout.CanUndo);

        // Second move: RoomTransformSummary updates continuously before pointer release.
        ui.Window.MouseMove(pEnd);
        UiHarness.Pump();
        var endSummary = layout.RoomTransformSummary;
        Assert.NotEqual(midSummary, endSummary);
        Assert.False(lamp.Model.HasRoomTransform);
        Assert.False(layout.CanUndo);

        // Pointer release clears LiveRoomTransform and commits a single undo step.
        ui.Window.MouseUp(pEnd, MouseButton.Left);
        UiHarness.Pump();
        Assert.Null(layout.LiveRoomTransform);
        Assert.True(lamp.Model.HasRoomTransform);
        Assert.Equal(endSummary, layout.RoomTransformSummary);
        Assert.True(layout.CanUndo);

        // A single Undo returns the lamp to auto-placed (proving no intermediate undo snapshots were pushed).
        layout.UndoCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(lamp.Model.HasRoomTransform);
        Assert.StartsWith("Auto-placed", layout.RoomTransformSummary, StringComparison.Ordinal);
        Assert.False(layout.CanUndo);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task SyncZonesFromPosition_uses_StageAspectRatio_when_different_from_Preview_AspectRatio()
    {
        await using var ui = UiHarness.Create(MultiLightDeskConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var lamp = ui.Main.Devices[2];
        layout.SelectedDevice = lamp;

        // Place the lamp off-center and wait for the idle snapshot on Step 3 (or force an ultrawide preview aspect vs stage aspect).
        layout.CurrentStep = LayoutStep.ScreenAreas;
        var waited = await UiHarness.WaitUntilAsync(() => layout.StageFrame is not null, Timeout);
        Assert.True(waited, "Expected Step 3 idle snapshot to load.");

        // Diverge Main.Preview.AspectRatio from StageAspectRatio (which comes from the idle snapshot while Screen Sync is inactive).
        ui.Main.Preview.AspectRatio = 32.0 / 9.0;
        Assert.NotEqual(ui.Main.Preview.AspectRatio, layout.StageAspectRatio);

        layout.IsRoomPlacementMode = true;
        layout.CommitRoomTransformCommand.Execute(new RoomTransformEdit(lamp.Id, new RoomTransform(0.35, 0.25, 1.0, 0.0)));
        UiHarness.Pump();

        // Sync without custom regions applies directly using StageAspectRatio.
        layout.SyncZonesFromPositionCommand.Execute(null);
        UiHarness.Pump();

        Assert.False(layout.NeedsSyncZonesConfirm);
        Assert.True(layout.HasSyncZonesStatus);

        var expected = RoomPlacement.ProjectSegmentRegions(lamp.Model, layout.StageAspectRatio, 2);
        var actual = Assert.Single(lamp.Model.SegmentRegions);
        Assert.Equal(expected[0].Area, actual.Area);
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
        var visibleButtons = ui.Window.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToList();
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

        Assert.StartsWith("Auto-placed", layout.RoomTransformSummary, StringComparison.Ordinal);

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
        Assert.DoesNotContain("Auto-placed", midSummary, StringComparison.Ordinal);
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
        Assert.StartsWith("Auto-placed", layout.RoomTransformSummary, StringComparison.Ordinal);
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

    [AvaloniaFact]
    public async Task LiveLinkZones_FlipHV_and_SyncAllLights_support_grouped_undo_and_mirror_preview()
    {
        await using var ui = UiHarness.Create(MultiLightDeskConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var preview = Preview(ui);
        var strip = ui.Main.Devices[0];
        var bars = ui.Main.Devices[1];
        var lamp = ui.Main.Devices[2];

        layout.IsRoomPlacementMode = true;
        UiHarness.Pump();

        Assert.False(layout.IsLiveLinkZones);
        Assert.False(layout.CanSyncAllLights);
        Assert.Contains("Spatial live", layout.RoomTransformSummary, StringComparison.Ordinal);

        // 1. Live-link zones: dragging/committing a room transform updates SegmentRegions automatically and Ctrl+Z reverts both.
        layout.SelectedDevice = lamp;
        var originalManualArea = new RectN(0.05, 0.05, 0.15, 0.15);
        lamp.Model.SegmentRegions = [new SegmentRegionMapping { SegmentIndex = 0, Area = originalManualArea }];
        ui.Main.NotifyDeviceChanged(lamp);
        UiHarness.Pump();

        layout.IsLiveLinkZones = true;
        layout.CommitRoomTransformCommand.Execute(new RoomTransformEdit(lamp.Id, new RoomTransform(1.25, 1.2, 0.9, 0.0)));
        UiHarness.Pump();

        var liveSynced = Assert.Single(lamp.Model.SegmentRegions);
        Assert.NotEqual(originalManualArea, liveSynced.Area);
        Assert.True(liveSynced.Area.Right > 0.95 && liveSynced.Area.Bottom > 0.95);

        // Ctrl+Z undoes both the room transform and the live-linked SegmentRegions in one step.
        preview.Focus();
        UiHarness.Pump();
        ui.Window.KeyPressQwerty(PhysicalKey.Z, RawInputModifiers.Control);
        UiHarness.Pump();
        Assert.False(lamp.Model.HasRoomTransform);
        Assert.Equal(originalManualArea, Assert.Single(lamp.Model.SegmentRegions).Area);

        // 2. Flip H / Flip V mirror segment order in ScreenPreview and projected zones.
        layout.IsLiveLinkZones = false;
        layout.SelectedDevice = bars;
        layout.CommitRoomTransformCommand.Execute(new RoomTransformEdit(bars.Id, new RoomTransform(0.5, 0.5, 1.0, 0.0)));
        UiHarness.Pump();

        // Exit Room Placement briefly to inspect where ScreenPreview draws segment 0 vs segment 6 (left bar vs right bar).
        layout.IsRoomPlacementMode = false;
        UiHarness.Pump();
        var seg0Before = preview.GetRoomSegmentBounds(bars.Id, 0)!.Value;
        var seg6Before = preview.GetRoomSegmentBounds(bars.Id, 6)!.Value;
        Assert.True(seg0Before.Center.X < seg6Before.Center.X);

        layout.IsRoomPlacementMode = true;
        layout.FlipRoomHorizontalCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(layout.IsRoomFlippedX);
        Assert.Contains("Flip H", layout.RoomTransformSummary, StringComparison.Ordinal);

        layout.IsRoomPlacementMode = false;
        UiHarness.Pump();
        var seg0AfterH = preview.GetRoomSegmentBounds(bars.Id, 0)!.Value;
        var seg6AfterH = preview.GetRoomSegmentBounds(bars.Id, 6)!.Value;
        Assert.True(seg0AfterH.Center.X > seg6AfterH.Center.X, "Flip H should mirror segment positions in ScreenPreview.");

        layout.IsRoomPlacementMode = true;
        layout.FlipRoomVerticalCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(layout.IsRoomFlippedY);
        Assert.Contains("Flip H+V", layout.RoomTransformSummary, StringComparison.Ordinal);

        // 3. Sync all lights projects SegmentRegions for every room-placed light in one action with single-step grouped undo/redo.
        layout.CommitRoomTransformCommand.Execute(new RoomTransformEdit(strip.Id, new RoomTransform(0.5, 0.5, 1.0, 0.0)));
        layout.CommitRoomTransformCommand.Execute(new RoomTransformEdit(lamp.Id, new RoomTransform(1.25, 1.15, 0.85, 0.0)));
        UiHarness.Pump();

        Assert.True(layout.CanSyncAllLights);
        Assert.Empty(strip.Model.SegmentRegions);
        Assert.Empty(bars.Model.SegmentRegions);
        Assert.Equal(originalManualArea, Assert.Single(lamp.Model.SegmentRegions).Area);

        layout.SyncAllLightsCommand.Execute(null);
        UiHarness.Pump();

        Assert.Equal("Updated the zones of 3 lights from their room positions.", layout.SyncZonesStatus);
        Assert.Equal(15, strip.Model.SegmentRegions.Count);
        Assert.Equal(12, bars.Model.SegmentRegions.Count);
        var bulkLampArea = Assert.Single(lamp.Model.SegmentRegions).Area;
        Assert.NotEqual(originalManualArea, bulkLampArea);
        Assert.True(bulkLampArea.Right > 0.95 && bulkLampArea.Bottom > 0.95);

        // Single Ctrl+Z reverts ALL three lights' projected SegmentRegions together.
        ui.Window.KeyPressQwerty(PhysicalKey.Z, RawInputModifiers.Control);
        UiHarness.Pump();
        Assert.Empty(strip.Model.SegmentRegions);
        Assert.Empty(bars.Model.SegmentRegions);
        Assert.Equal(originalManualArea, Assert.Single(lamp.Model.SegmentRegions).Area);

        // Single Ctrl+Y reapplies ALL three lights' projected SegmentRegions together.
        ui.Window.KeyPressQwerty(PhysicalKey.Y, RawInputModifiers.Control);
        UiHarness.Pump();
        Assert.Equal(15, strip.Model.SegmentRegions.Count);
        Assert.Equal(12, bars.Model.SegmentRegions.Count);
        Assert.Equal(bulkLampArea, Assert.Single(lamp.Model.SegmentRegions).Area);

        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task RoomPlaced_light_over_monitor_does_not_block_zone_clicks_while_perimeter_blocks_still_switch_lights()
    {
        await using var ui = UiHarness.Create(MultiLightDeskConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var preview = Preview(ui);

        var strip = ui.Main.Devices[0];
        var bars = ui.Main.Devices[1];
        var lamp = ui.Main.Devices[2];

        // Put strip segment 0 right in the center of the monitor so it sits directly under the room-placed lamp.
        strip.Model.SegmentRegions = [new SegmentRegionMapping { SegmentIndex = 0, Area = new RectN(0.35, 0.35, 0.30, 0.30) }];
        ui.Main.NotifyDeviceChanged(strip);

        // Save a room-placed lamp directly over the monitor center (0.5, 0.5); leave side-bars in automatic edge lanes outside the monitor.
        layout.CommitRoomTransformCommand.Execute(new RoomTransformEdit(lamp.Id, new RoomTransform(0.5, 0.5, 1.0, 0.0)));

        // Switch to Step 3 (Screen areas) outside Room Placement mode with monitor-strip selected.
        layout.IsRoomPlacementMode = false;
        layout.SelectedDevice = strip;
        layout.GoToStepCommand.Execute("ScreenAreas");
        layout.SelectedSegments = [1];
        UiHarness.Pump();

        Assert.True(preview.AllowRegionSelection);
        Assert.False(preview.IsRoomPlacementMode);

        // Overlapping lamp segment inside the monitor must not be registered in _blockHits.
        Assert.Null(preview.GetLightBlockRect(lamp.Id, 0));

        // Clicking the center of the monitor (where the lamp sits at 0.5, 0.5) must select strip segment 0, NOT switch to the lamp.
        Assert.True(preview.TryGetScreenRect(out _, out var content));
        Click(ui.Window, preview, content.Center);
        Assert.Same(strip, layout.SelectedDevice);
        Assert.Equal([0], layout.SelectedSegments);

        // Capture visual verification screenshot of Step 3 with a saved room-placed light over (0.5, 0.5).
        ui.Screenshot("layout-step3-zone-editing-with-room-light");

        // Non-overlapping perimeter blocks outside the monitor must still support single-click light switching.
        var outsideBarBlock = Enumerable.Range(0, bars.Model.SegmentCount)
            .Select(i => preview.GetLightBlockRect(bars.Id, i))
            .FirstOrDefault(r => r.HasValue);
        Assert.NotNull(outsideBarBlock);
        Click(ui.Window, preview, outsideBarBlock!.Value.Center);
        Assert.Same(bars, layout.SelectedDevice);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task RoomPlacement_clamps_handles_inside_bounds_and_flips_rotation_handle_near_top_edge()
    {
        await using var ui = UiHarness.Create(MultiLightDeskConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var preview = Preview(ui);
        var lamp = ui.Main.Devices[2];

        layout.IsRoomPlacementMode = true;
        layout.SelectedDevice = lamp;
        UiHarness.Pump();

        var viewport = new Rect(preview.Bounds.Size);
        Assert.True(viewport.Width > 200 && viewport.Height > 200);

        // Drag far past each of the four corners: all 4 scale handles + rotation handle must stay inside Bounds.
        var targets = new Point[]
        {
            new(-200, -200),
            new(viewport.Width + 200, -200),
            new(viewport.Width + 200, viewport.Height + 200),
            new(-200, viewport.Height + 200),
        };

        for (var i = 0; i < targets.Length; i++)
        {
            var start = preview.GetRoomDeviceBounds(lamp.Id)!.Value.Center;
            DragAcross(ui.Window, preview, start, targets[i]);
            AssertAllHandlesInsideBounds(preview, lamp.Id, viewport);

            if (i == 0)
            {
                // Near the top-left edge, the rotation handle must flip to the bottom (inward) edge.
                var bounds = preview.GetRoomDeviceBounds(lamp.Id)!.Value;
                var rotate = preview.GetRoomRotateHandle(lamp.Id)!.Value;
                Assert.True(rotate.Y > bounds.Center.Y, $"Expected top-edge rotation handle to flip below center ({bounds.Center.Y}), got {rotate.Y}");
                ui.Screenshot("layout-room-placement-top-edge-flip");
            }
        }

        // Scale outward past the bottom-left edge: handles must remain clamped inside Bounds.
        var scaleHandle = preview.GetRoomScaleHandle(lamp.Id, 2)!.Value;
        DragAcross(ui.Window, preview, scaleHandle, new Point(viewport.Width + 200, viewport.Height + 200));
        AssertAllHandlesInsideBounds(preview, lamp.Id, viewport);

        // Rotate near the edge: handles must remain clamped inside Bounds.
        var rotateHandle = preview.GetRoomRotateHandle(lamp.Id)!.Value;
        DragAcross(ui.Window, preview, rotateHandle, new Point(rotateHandle.X + 80, rotateHandle.Y + 80));
        AssertAllHandlesInsideBounds(preview, lamp.Id, viewport);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Saving_first_room_transform_keeps_monitor_height_stable_and_room_mode_expands_MaxHeight()
    {
        await using var ui = UiHarness.Create(MultiLightDeskConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var preview = Preview(ui);
        var lamp = ui.Main.Devices[2];

        Assert.False(layout.IsRoomPlacementMode);
        Assert.Equal(380, preview.MaxHeight);
        Assert.True(preview.TryGetScreenRect(out var screenBefore, out _));

        // Entering Room Placement mode expands MaxHeight so the monitor keeps its full ~300px height alongside the wider room margin.
        layout.IsRoomPlacementMode = true;
        UiHarness.Pump();
        Assert.Equal(460, preview.MaxHeight);
        Assert.True(preview.TryGetScreenRect(out var screenInRoomMode, out _));
        Assert.True(
            Math.Abs(screenBefore.Height - screenInRoomMode.Height) < 3.0,
            $"Expected monitor height to stay near {screenBefore.Height}px in Room Placement mode, got {screenInRoomMode.Height}px");

        // Commit the first room transform and exit Room Placement mode: monitor dimensions must not jump or shrink.
        layout.CommitRoomTransformCommand.Execute(new RoomTransformEdit(lamp.Id, new RoomTransform(1.1, 0.5, 1.0, 0.0)));
        layout.IsRoomPlacementMode = false;
        UiHarness.Pump();

        Assert.Equal(380, preview.MaxHeight);
        Assert.True(preview.TryGetScreenRect(out var screenAfter, out _));
        Assert.Equal(screenBefore.Width, screenAfter.Width, precision: 2);
        Assert.Equal(screenBefore.Height, screenAfter.Height, precision: 2);
        Assert.Empty(ui.BindingErrors);
    }

    private static void AssertAllHandlesInsideBounds(ScreenPreview preview, string layerId, Rect viewport)
    {
        const double cornerHalf = ScreenPreview.HandleSize * 0.5;
        const double rotateRadius = 5.5;

        for (var c = 0; c < 4; c++)
        {
            var pt = preview.GetRoomScaleHandle(layerId, c);
            Assert.NotNull(pt);
            var handleRect = new Rect(pt.Value.X - cornerHalf, pt.Value.Y - cornerHalf, ScreenPreview.HandleSize, ScreenPreview.HandleSize);
            Assert.True(
                viewport.Contains(handleRect.TopLeft) && viewport.Contains(handleRect.BottomRight),
                $"Scale handle {c} rect {handleRect} clipped outside viewport {viewport}");
        }

        var rot = preview.GetRoomRotateHandle(layerId);
        Assert.NotNull(rot);
        var rotRect = new Rect(rot.Value.X - rotateRadius, rot.Value.Y - rotateRadius, rotateRadius * 2, rotateRadius * 2);
        Assert.True(
            viewport.Contains(rotRect.TopLeft) && viewport.Contains(rotRect.BottomRight),
            $"Rotate handle rect {rotRect} clipped outside viewport {viewport}");
    }

    [AvaloniaFact]
    public async Task RoomPlacement_hollow_perimeter_passes_interior_clicks_to_sibling_light_and_keeps_edge_and_tag_draggable()
    {
        await using var ui = UiHarness.Create(MultiLightDeskConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var preview = Preview(ui);

        var strip = ui.Main.Devices[0];
        var lamp = ui.Main.Devices[2];

        layout.IsRoomPlacementMode = true;
        layout.CommitRoomTransformCommand.Execute(new RoomTransformEdit(strip.Id, new RoomTransform(0.5, 0.5, 1.0, 0.0)));
        layout.CommitRoomTransformCommand.Execute(new RoomTransformEdit(lamp.Id, new RoomTransform(0.5, 0.5, 0.85, 0.0)));
        layout.SelectedDevice = strip;
        UiHarness.Pump();

        Assert.Same(strip, layout.SelectedDevice);

        // Clicking inside the empty center of the highlighted TvPerimeter selects the sibling Desk Lamp placed there.
        var lampBounds = preview.GetRoomDeviceBounds(lamp.Id)!.Value;
        Click(ui.Window, preview, lampBounds.Center);
        Assert.Same(lamp, layout.SelectedDevice);

        // Clicking an actual segment edge of the TvPerimeter selects it again, and dragging that edge moves it.
        var stripEdge = preview.GetRoomSegmentBounds(strip.Id, 4)!.Value.Center;
        Click(ui.Window, preview, stripEdge);
        Assert.Same(strip, layout.SelectedDevice);

        var startX = strip.Model.CanvasX!.Value;
        var startY = strip.Model.CanvasY!.Value;
        DragAcross(ui.Window, preview, stripEdge, new Point(stripEdge.X + 36, stripEdge.Y + 24));
        Assert.True(
            Math.Abs(strip.Model.CanvasX!.Value - startX) > 0.02 || Math.Abs(strip.Model.CanvasY!.Value - startY) > 0.02,
            $"Expected dragging TvPerimeter segment edge to move strip from ({startX:F3},{startY:F3}), got ({strip.Model.CanvasX:F3},{strip.Model.CanvasY:F3}).");

        // Clicking the TvPerimeter name tag selects it when another device is currently active.
        layout.SelectedDevice = lamp;
        UiHarness.Pump();
        var tagBounds = preview.GetRoomDeviceTagBounds(strip.Id)!.Value;
        Click(ui.Window, preview, tagBounds.Center);
        Assert.Same(strip, layout.SelectedDevice);

        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Step3_preview_stays_unobscured_and_interactive_after_saving_perimeter_and_bars_room_transforms()
    {
        await using var ui = UiHarness.Create(MultiLightDeskConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var preview = Preview(ui);
        layout.CurrentStep = LayoutStep.ScreenAreas;
        layout.SelectedDevice = ui.Main.Devices[0];
        UiHarness.Pump();

        Assert.True(preview.AllowRegionSelection);
        Assert.True(preview.TryGetScreenRect(out var screenBefore, out _));

        // Sample the monitor preview center with a solid uniform frame before any room transforms are saved.
        var originalFrame = preview.Frame;
        var solidFrame = SolidFrame(240, 180, 90);
        preview.Frame = solidFrame;
        var centerBefore = SamplePreviewPixel(ui.Window, preview, screenBefore.Center);

        var strip = ui.Main.Devices[0];
        var bars = ui.Main.Devices[1];
        var lamp = ui.Main.Devices[2];

        // Save centered TvPerimeter and DualLightBars transforms, plus a flanking Desk Lamp, then exit Room Placement mode.
        layout.IsRoomPlacementMode = true;
        layout.CommitRoomTransformCommand.Execute(new RoomTransformEdit(strip.Id, new RoomTransform(0.5, 0.5, 1.0, 0.0)));
        layout.CommitRoomTransformCommand.Execute(new RoomTransformEdit(bars.Id, new RoomTransform(0.5, 0.5, 1.0, 0.0)));
        layout.CommitRoomTransformCommand.Execute(new RoomTransformEdit(lamp.Id, new RoomTransform(0.95, 1.15, 0.85, 0.0)));
        layout.IsRoomPlacementMode = false;
        layout.CurrentStep = LayoutStep.ScreenAreas;
        layout.SelectedDevice = strip;
        preview.Frame = solidFrame;
        UiHarness.Pump();

        Assert.True(preview.AllowRegionSelection);
        Assert.True(preview.TryGetScreenRect(out var screenAfter, out var contentAfter));

        // The monitor preview center must not be dimmed by a solid dark room-light backdrop.
        var centerAfter = SamplePreviewPixel(ui.Window, preview, screenAfter.Center);
        Assert.Equal(centerBefore, centerAfter);

        // Restore live preview frame and capture visual verification screenshot of Step 3 with room-placed lights behind the monitor.
        preview.Frame = originalFrame;
        UiHarness.Pump();
        ui.Screenshot("layout-step3-room-lights-behind-monitor");

        // Clicking a Step 3 sampling zone inside the monitor selects that segment directly without interference.
        var zones = LayoutBuilder.ResolveVisualZones(strip.Model);
        var targetSegment = 4;
        var zone = zones[targetSegment]!.Value;
        var zoneCenter = new Point(
            contentAfter.X + ((zone.X + (zone.W * 0.5)) * contentAfter.Width),
            contentAfter.Y + ((zone.Y + (zone.H * 0.5)) * contentAfter.Height));
        Click(ui.Window, preview, zoneCenter);
        Assert.Contains(targetSegment, layout.SelectedSegments);

        // Also ensure DualLightBars and Desk Lamp remain placed and visible around the monitor.
        Assert.NotNull(preview.GetRoomDeviceBounds(strip.Id));
        Assert.NotNull(preview.GetRoomDeviceBounds(bars.Id));
        Assert.NotNull(preview.GetRoomDeviceBounds(lamp.Id));
        Assert.Empty(ui.BindingErrors);
    }

    private static Sparkie.Core.Capture.ScreenFrame SolidFrame(byte r, byte g, byte b)
    {
        const int w = 16;
        const int h = 9;
        var bgra = new byte[w * h * 4];
        for (var i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = b;
            bgra[i + 1] = g;
            bgra[i + 2] = r;
            bgra[i + 3] = 255;
        }

        return new Sparkie.Core.Capture.ScreenFrame(w, h, bgra, sequence: 1);
    }

    private static Rgb SamplePreviewPixel(Window window, Control control, Point local)
    {
        control.BringIntoView();
        UiHarness.Pump();
        using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Failed to capture rendered frame.");
        var p = control.TranslatePoint(local, window) ?? throw new InvalidOperationException("Failed to translate point.");
        var scale = window.RenderScaling;
        var px = Math.Clamp((int)Math.Round(p.X * scale), 0, frame.PixelSize.Width - 1);
        var py = Math.Clamp((int)Math.Round(p.Y * scale), 0, frame.PixelSize.Height - 1);
        using var fb = frame.Lock();
        var offset = (py * fb.RowBytes) + (px * 4);
        var b0 = System.Runtime.InteropServices.Marshal.ReadByte(fb.Address, offset);
        var b1 = System.Runtime.InteropServices.Marshal.ReadByte(fb.Address, offset + 1);
        var b2 = System.Runtime.InteropServices.Marshal.ReadByte(fb.Address, offset + 2);
        return frame.Format == Avalonia.Platform.PixelFormat.Rgba8888
            ? new Rgb(b0, b1, b2)
            : new Rgb(b2, b1, b0);
    }

    [AvaloniaFact]
    public async Task RoomPlacement_clamps_handles_for_max_scale_TvPerimeter_and_edge_placed_lights_and_accepts_pointer_drags()
    {
        await using var ui = UiHarness.Create(MultiLightDeskConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var preview = Preview(ui);

        layout.IsRoomPlacementMode = true;
        UiHarness.Pump();

        var strip = ui.Main.Devices[0];
        var lamp = ui.Main.Devices[2];
        var viewport = new Rect(preview.Bounds.Size);

        // Scale TvPerimeter light to maximum (2.0x) where raw handles fall well outside the 380px viewport.
        layout.SelectedDevice = strip;
        layout.CommitRoomTransformCommand.Execute(new RoomTransformEdit(strip.Id, new RoomTransform(0.5, 0.5, RoomTransform.MaxScale, 0.0)));
        UiHarness.Pump();

        for (var corner = 0; corner < 4; corner++)
        {
            var handle = preview.GetRoomScaleHandle(strip.Id, corner);
            Assert.NotNull(handle);
            Assert.True(viewport.Contains(handle.Value), $"Expected TvPerimeter corner {corner} {handle.Value} inside {viewport}.");
            Assert.True(preview.HitTest(handle.Value), $"Expected HitTest to accept TvPerimeter corner {corner} at {handle.Value}.");
        }

        var stripRotate = preview.GetRoomRotateHandle(strip.Id);
        Assert.NotNull(stripRotate);
        Assert.True(viewport.Contains(stripRotate.Value), $"Expected TvPerimeter rotate handle {stripRotate.Value} inside {viewport}.");
        Assert.True(preview.HitTest(stripRotate.Value), $"Expected HitTest to accept TvPerimeter rotate handle at {stripRotate.Value}.");

        ui.Screenshot("layout-room-placement-clamped-max-scale");

        // Drag the clamped rotation handle and verify the TvPerimeter light rotates.
        DragAcross(ui.Window, preview, stripRotate.Value, new Point(stripRotate.Value.X + 45, stripRotate.Value.Y + 15));
        Assert.True(Math.Abs(strip.Model.CanvasRotationDeg ?? 0.0) > 5.0,
            $"Expected TvPerimeter rotation drag to change angle, got {strip.Model.CanvasRotationDeg}.");

        // Drag a clamped scale corner inward toward the center and verify scale decreases from 2.0x.
        var stripCorner = preview.GetRoomScaleHandle(strip.Id, 0)!.Value;
        var stripCenter = preview.GetRoomDeviceBounds(strip.Id)!.Value.Center;
        var inwardTarget = new Point(
            stripCenter.X + ((stripCorner.X - stripCenter.X) * 0.55),
            stripCenter.Y + ((stripCorner.Y - stripCenter.Y) * 0.55));
        DragAcross(ui.Window, preview, stripCorner, inwardTarget);
        Assert.True(strip.Model.CanvasScale < 1.85,
            $"Expected TvPerimeter inward corner drag to reduce scale below 1.85, got {strip.Model.CanvasScale}.");

        // Place the desk lamp at the top-left edge and verify all handles stay clickable and draggable.
        layout.SelectedDevice = lamp;
        layout.CommitRoomTransformCommand.Execute(new RoomTransformEdit(
            lamp.Id,
            new RoomTransform(RoomTransform.MinCanvasX, RoomTransform.MinCanvasY, 1.0, 0.0)));
        UiHarness.Pump();

        for (var corner = 0; corner < 4; corner++)
        {
            var handle = preview.GetRoomScaleHandle(lamp.Id, corner);
            Assert.NotNull(handle);
            Assert.True(viewport.Contains(handle.Value), $"Expected edge lamp corner {corner} {handle.Value} inside {viewport}.");
            Assert.True(preview.HitTest(handle.Value), $"Expected HitTest to accept edge lamp corner {corner} at {handle.Value}.");
        }

        var lampRotate = preview.GetRoomRotateHandle(lamp.Id);
        Assert.NotNull(lampRotate);
        Assert.True(viewport.Contains(lampRotate.Value), $"Expected edge lamp rotate handle {lampRotate.Value} inside {viewport}.");
        Assert.True(preview.HitTest(lampRotate.Value), $"Expected HitTest to accept edge lamp rotate handle at {lampRotate.Value}.");

        DragAcross(ui.Window, preview, lampRotate.Value, new Point(lampRotate.Value.X + 10, lampRotate.Value.Y + 60));
        Assert.True(Math.Abs(lamp.Model.CanvasRotationDeg ?? 0.0) > 5.0,
            $"Expected edge lamp rotation drag to change angle, got {lamp.Model.CanvasRotationDeg}.");

        var lampBrCorner = preview.GetRoomScaleHandle(lamp.Id, 2)!.Value;
        DragAcross(ui.Window, preview, lampBrCorner, new Point(lampBrCorner.X + 40, lampBrCorner.Y + 40));
        Assert.True(lamp.Model.CanvasScale > 1.15,
            $"Expected edge lamp corner drag to increase scale above 1.15, got {lamp.Model.CanvasScale}.");

        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task RoomPlacement_numeric_controls_shortcuts_and_undo_redo_stay_synchronized()
    {
        await using var ui = UiHarness.Create(MultiLightDeskConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var preview = Preview(ui);
        var strip = ui.Main.Devices[0];

        layout.IsRoomPlacementMode = true;
        UiHarness.Pump();

        var scaleNumeric = ui.Window.GetVisualDescendants().OfType<NumericUpDown>().Single(n => n.Name == "RoomScaleNumeric");
        var rotationNumeric = ui.Window.GetVisualDescendants().OfType<NumericUpDown>().Single(n => n.Name == "RoomRotationNumeric");

        Assert.Equal(100m, layout.RoomScalePercent);
        Assert.Equal(0m, layout.RoomRotationDegrees);
        Assert.Equal(100m, scaleNumeric.Value);
        Assert.Equal(0m, rotationNumeric.Value);

        // Re-assigning the same value must not push a redundant undo entry or create a room transform.
        layout.RoomScalePercent = 100m;
        layout.RoomRotationDegrees = 0m;
        UiHarness.Pump();
        Assert.False(strip.Model.HasRoomTransform);
        Assert.False(layout.CanUndo);

        // Setting numeric properties commits room transform changes and synchronizes the controls.
        layout.RoomScalePercent = 165m;
        layout.RoomRotationDegrees = 30m;
        UiHarness.Pump();
        Assert.Equal(1.65, strip.Model.CanvasScale!.Value, precision: 3);
        Assert.Equal(30.0, strip.Model.CanvasRotationDeg!.Value, precision: 2);
        Assert.Equal(165m, scaleNumeric.Value);
        Assert.Equal(30m, rotationNumeric.Value);

        // Keyboard shortcuts adjust scale and rotation when focus is on the preview (outside text inputs).
        preview.Focus();
        UiHarness.Pump();

        ui.Window.KeyPressQwerty(PhysicalKey.Equal, RawInputModifiers.Shift);
        UiHarness.Pump();
        Assert.Equal(170m, layout.RoomScalePercent);
        Assert.Equal(170m, scaleNumeric.Value);

        ui.Window.KeyPressQwerty(PhysicalKey.Minus, RawInputModifiers.None);
        UiHarness.Pump();
        Assert.Equal(165m, layout.RoomScalePercent);

        ui.Window.KeyPressQwerty(PhysicalKey.BracketRight, RawInputModifiers.None);
        UiHarness.Pump();
        Assert.Equal(35m, layout.RoomRotationDegrees);
        Assert.Equal(35m, rotationNumeric.Value);

        ui.Window.KeyPressQwerty(PhysicalKey.BracketLeft, RawInputModifiers.Shift);
        UiHarness.Pump();
        Assert.Equal(20m, layout.RoomRotationDegrees);
        Assert.Equal(20m, rotationNumeric.Value);

        // Focusing the NumericUpDown text box must NOT trigger room placement keyboard shortcuts.
        var rotationTextBox = rotationNumeric.GetVisualDescendants().OfType<TextBox>().First();
        rotationTextBox.Focus();
        UiHarness.Pump();
        ui.Window.KeyPressQwerty(PhysicalKey.BracketRight, RawInputModifiers.None);
        ui.Window.KeyPressQwerty(PhysicalKey.Equal, RawInputModifiers.Shift);
        UiHarness.Pump();
        Assert.Equal(20m, layout.RoomRotationDegrees);
        Assert.Equal(165m, layout.RoomScalePercent);

        // Undo and Redo keep RoomScalePercent, RoomRotationDegrees, and NumericUpDown values synchronized.
        preview.Focus();
        UiHarness.Pump();
        ui.Window.KeyPressQwerty(PhysicalKey.Z, RawInputModifiers.Control);
        UiHarness.Pump();
        Assert.Equal(35m, layout.RoomRotationDegrees);
        Assert.Equal(35m, rotationNumeric.Value);

        ui.Window.KeyPressQwerty(PhysicalKey.Y, RawInputModifiers.Control);
        UiHarness.Pump();
        Assert.Equal(20m, layout.RoomRotationDegrees);
        Assert.Equal(20m, rotationNumeric.Value);

        // Reset returns numeric controls to default values.
        layout.ResetRoomTransformCommand.Execute(null);
        UiHarness.Pump();
        Assert.Equal(100m, layout.RoomScalePercent);
        Assert.Equal(0m, layout.RoomRotationDegrees);
        Assert.Equal(100m, scaleNumeric.Value);
        Assert.Equal(0m, rotationNumeric.Value);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task RoomPlacement_oversized_light_can_still_be_moved_and_typed_values_keep_flips_and_live_link()
    {
        await using var ui = UiHarness.Create(MultiLightDeskConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var preview = Preview(ui);
        var strip = ui.Main.Devices[0];
        layout.SelectedDevice = strip;
        layout.IsRoomPlacementMode = true;
        layout.IsLiveLinkZones = true;
        layout.FlipRoomHorizontalCommand.Execute(null);

        layout.RoomScalePercent = 200m;
        layout.RoomRotationDegrees = 10m;
        UiHarness.Pump();
        Assert.True(strip.Model.CanvasFlipX);
        Assert.Equal(strip.Model.SegmentCount, strip.Model.SegmentRegions.Count);

        var x = strip.Model.CanvasX!.Value;
        var grip = preview.GetRoomSegmentBounds(strip.Id, 4)!.Value.Center;
        var target = new Point(Math.Clamp(grip.X, 40, preview.Bounds.Width - 40), Math.Clamp(grip.Y, 20, preview.Bounds.Height - 20));
        DragAcross(ui.Window, preview, target, new Point(target.X + 60, target.Y));
        Assert.True(strip.Model.CanvasX!.Value > x + 0.05, $"Expected the oversized light to move right of {x:F3}, got {strip.Model.CanvasX:F3}.");
        Assert.Equal(2.0, strip.Model.CanvasScale!.Value, precision: 3);
        Assert.True(strip.Model.CanvasFlipX);
        Assert.Empty(ui.BindingErrors);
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
