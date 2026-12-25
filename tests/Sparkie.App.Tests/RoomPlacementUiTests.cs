using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media.Imaging;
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
    private readonly ITestOutputHelper _output;

    public RoomPlacementUiTests(ITestOutputHelper output) => _output = output;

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
            await layout.SaveLayoutCommand.ExecuteAsync(null);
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

        // Enabling live-link while a light has custom screen areas opens the inline confirmation and keeps IsLiveLinkZones false until confirmed.
        layout.IsLiveLinkZones = true;
        UiHarness.Pump();
        Assert.False(layout.IsLiveLinkZones);
        Assert.True(layout.NeedsSyncZonesConfirm);
        Assert.True(layout.IsLiveLinkConfirmPending);
        layout.ConfirmSyncZonesCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(layout.IsLiveLinkZones);
        Assert.False(layout.NeedsSyncZonesConfirm);

        layout.CommitRoomTransformCommand.Execute(new RoomTransformEdit(lamp.Id, new RoomTransform(1.25, 1.2, 0.9, 0.0)));
        UiHarness.Pump();

        Assert.True(layout.HasSyncZonesStatus);
        Assert.Equal("Updated 1 segment zone from room position.", layout.SyncZonesStatus);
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

        // Bulk replace prompts inline when any placed light has custom SegmentRegions and leaves lights untouched until confirmed.
        Assert.True(layout.NeedsSyncZonesConfirm);
        Assert.Contains("1 custom screen area", layout.SyncZonesConfirmText, StringComparison.Ordinal);
        Assert.Contains("1 light", layout.SyncZonesConfirmText, StringComparison.Ordinal);
        Assert.Empty(strip.Model.SegmentRegions);
        Assert.Empty(bars.Model.SegmentRegions);
        Assert.Equal(originalManualArea, Assert.Single(lamp.Model.SegmentRegions).Area);

        layout.ConfirmSyncZonesCommand.Execute(null);
        UiHarness.Pump();

        Assert.False(layout.NeedsSyncZonesConfirm);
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

    [AvaloniaFact]
    public void RoomPlacement_color_only_renders_allocate_zero_bytes_in_normal_and_edit_modes()
    {
        var (layersA, layersB) = BuildSixLightFleetColorFrames(placedAll: true);
        var preview = new ScreenPreview
        {
            Width = 640,
            Height = 460,
            ShowLightsAround = true,
            ShowZones = false,
            ShowGlow = false,
            Layers = layersA,
            HighlightId = layersA[0].Id,
        };

        var window = new Window
        {
            Width = 640,
            Height = 460,
            Content = preview,
        };

        try
        {
            window.Show();
            UiHarness.Pump();
            Assert.True(preview.TryGetScreenRect(out var screen, out _));

            using var rtb = new RenderTargetBitmap(new PixelSize(640, 460));
            using var dc = rtb.CreateDrawingContext();

            // 1. Normal mode (IsRoomPlacementMode = false): warm up cache, brush cache, tiered PGO, and list capacities.
            preview.IsRoomPlacementMode = false;
            for (var i = 0; i < 200; i++)
            {
                preview.RenderRoomPlacedLightsForTesting(dc, screen, (i & 1) == 0 ? layersA : layersB, includeOverlays: false);
            }

            var geoCountNormal = preview.RoomGeometryRecomputeCountForTesting;
            var tagCountNormal = preview.RoomTagRecomputeCountForTesting;
            var defaultCountNormal = preview.RoomDefaultTransformRecomputeCountForTesting;

            const int normalFrames = 200;
            var startNormal = Stopwatch.GetTimestamp();
            var allocBeforeNormal = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < normalFrames; i++)
            {
                preview.RenderRoomPlacedLightsForTesting(dc, screen, (i & 1) == 0 ? layersA : layersB, includeOverlays: false);
            }

            var allocNormal = GC.GetAllocatedBytesForCurrentThread() - allocBeforeNormal;
            var elapsedNormal = Stopwatch.GetElapsedTime(startNormal);
            Assert.Equal(0L, allocNormal / normalFrames);
            Assert.Equal(geoCountNormal, preview.RoomGeometryRecomputeCountForTesting);
            Assert.Equal(tagCountNormal, preview.RoomTagRecomputeCountForTesting);
            Assert.Equal(defaultCountNormal, preview.RoomDefaultTransformRecomputeCountForTesting);

            // 2. Edit mode (IsRoomPlacementMode = true) including an unplaced light (RoomTransform == null).
            // Measure DrawRoomPlacedLights (housings, segments, cached transforms, cached tag rects) without Skia's
            // per-call dashed-pen/text-draw allocations inside DrawRoomPlacedOverlays.
            var (editLayersA, editLayersB) = BuildSixLightFleetColorFrames(placedAll: false);
            preview.IsRoomPlacementMode = true;
            for (var i = 0; i < 200; i++)
            {
                preview.RenderRoomPlacedLightsForTesting(dc, screen, (i & 1) == 0 ? editLayersA : editLayersB, includeOverlays: false);
            }

            var geoCountEdit = preview.RoomGeometryRecomputeCountForTesting;
            var tagCountEdit = preview.RoomTagRecomputeCountForTesting;
            var defaultCountEdit = preview.RoomDefaultTransformRecomputeCountForTesting;

            const int editFrames = 200;
            var startEdit = Stopwatch.GetTimestamp();
            var allocBeforeEdit = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < editFrames; i++)
            {
                preview.RenderRoomPlacedLightsForTesting(dc, screen, (i & 1) == 0 ? editLayersA : editLayersB, includeOverlays: false);
            }

            var allocEdit = GC.GetAllocatedBytesForCurrentThread() - allocBeforeEdit;
            var elapsedEdit = Stopwatch.GetElapsedTime(startEdit);
            Assert.Equal(0L, allocEdit / editFrames);
            Assert.Equal(geoCountEdit, preview.RoomGeometryRecomputeCountForTesting);
            Assert.Equal(tagCountEdit, preview.RoomTagRecomputeCountForTesting);
            Assert.Equal(defaultCountEdit, preview.RoomDefaultTransformRecomputeCountForTesting);

            // Also verify DrawRoomPlacedOverlays renders cleanly in edit mode without invalidating any caches.
            preview.RenderRoomPlacedLightsForTesting(dc, screen, editLayersA, includeOverlays: true);
            Assert.Equal(geoCountEdit, preview.RoomGeometryRecomputeCountForTesting);
            Assert.Equal(tagCountEdit, preview.RoomTagRecomputeCountForTesting);
            Assert.Equal(defaultCountEdit, preview.RoomDefaultTransformRecomputeCountForTesting);

            var normalUs = elapsedNormal.TotalMicroseconds / normalFrames;
            var editUs = elapsedEdit.TotalMicroseconds / editFrames;
            _output.WriteLine($"6-light (184 seg) steady-state: normal={normalUs:F2} us/frame ({allocNormal} B / {normalFrames} frames), edit={editUs:F2} us/frame ({allocEdit} B / {editFrames} frames)");
        }
        finally
        {
            window.Close();
            UiHarness.Pump();
        }
    }

    [AvaloniaFact]
    public void RoomPlacement_geometry_cache_invalidates_on_transform_layout_viewport_highlight_name_mode_removal_and_detach()
    {
        var (layers, _) = BuildSixLightFleetColorFrames(placedAll: false);
        var threeLayers = layers.Take(3).ToList();
        var preview = new ScreenPreview
        {
            Width = 640,
            Height = 460,
            ShowLightsAround = true,
            ShowZones = false,
            ShowGlow = false,
            IsRoomPlacementMode = true,
            Layers = threeLayers,
            HighlightId = threeLayers[0].Id,
        };

        var window = new Window
        {
            Width = 640,
            Height = 460,
            Content = preview,
        };

        try
        {
            window.Show();
            UiHarness.Pump();
            Assert.True(preview.TryGetScreenRect(out var screen, out _));
            Assert.Equal(3, preview.RoomGeometryCacheCountForTesting);

            using var rtb = new RenderTargetBitmap(new PixelSize(820, 520));
            using var dc = rtb.CreateDrawingContext();
            preview.RenderRoomPlacedLightsForTesting(dc, screen, threeLayers, includeOverlays: true);

            var geoRecomputes = preview.RoomGeometryRecomputeCountForTesting;
            var tagRecomputes = preview.RoomTagRecomputeCountForTesting;
            var defaultTransformRecomputes = preview.RoomDefaultTransformRecomputeCountForTesting;

            // 1. Highlight change: recomputes tag rect for affected lights while preserving cached segment geometry.
            preview.HighlightId = threeLayers[1].Id;
            preview.RenderRoomPlacedLightsForTesting(dc, screen, threeLayers, includeOverlays: true);
            Assert.Equal(geoRecomputes, preview.RoomGeometryRecomputeCountForTesting);
            Assert.Equal(tagRecomputes + 2, preview.RoomTagRecomputeCountForTesting);
            Assert.Equal(defaultTransformRecomputes, preview.RoomDefaultTransformRecomputeCountForTesting);
            tagRecomputes = preview.RoomTagRecomputeCountForTesting;

            // 2. Name change: recomputes tag rect only, keeping cached segment geometry intact.
            var tagBeforeRename = preview.GetRoomDeviceTagBounds(threeLayers[0].Id)!.Value;
            var renamedLayers = new List<PreviewLayer>(threeLayers)
            {
                [0] = threeLayers[0] with { Name = "Living Room Monitor Perimeter Strip" },
            };
            preview.RenderRoomPlacedLightsForTesting(dc, screen, renamedLayers, includeOverlays: true);
            Assert.Equal(geoRecomputes, preview.RoomGeometryRecomputeCountForTesting);
            Assert.Equal(tagRecomputes + 1, preview.RoomTagRecomputeCountForTesting);
            var tagAfterRename = preview.GetRoomDeviceTagBounds(threeLayers[0].Id)!.Value;
            Assert.True(tagAfterRename.Width > tagBeforeRename.Width, "Renaming light to a longer title should widen its cached tag rect.");
            tagRecomputes = preview.RoomTagRecomputeCountForTesting;

            // 3. Transform change: invalidates geometry for the moved light only and updates bounds.
            var boundsBeforeMove = preview.GetRoomDeviceBounds(renamedLayers[0].Id)!.Value;
            var movedLayers = new List<PreviewLayer>(renamedLayers)
            {
                [0] = renamedLayers[0] with { RoomTransform = new RoomTransform(0.75, 0.65, 1.15, 15.0) },
            };
            preview.RenderRoomPlacedLightsForTesting(dc, screen, movedLayers, includeOverlays: true);
            Assert.Equal(geoRecomputes + 1, preview.RoomGeometryRecomputeCountForTesting);
            Assert.NotEqual(boundsBeforeMove, preview.GetRoomDeviceBounds(movedLayers[0].Id)!.Value);
            geoRecomputes = preview.RoomGeometryRecomputeCountForTesting;

            // 4. DevicePhysicalLayout reference replacement: invalidates geometry for that light only.
            var replacedLayout = new DevicePhysicalLayout(
                movedLayers[1].PhysicalLayout!.Shape,
                movedLayers[1].PhysicalLayout!.AspectRatio,
                movedLayers[1].PhysicalLayout!.Nodes,
                movedLayers[1].PhysicalLayout!.PartHeaders);
            var layoutChangedLayers = new List<PreviewLayer>(movedLayers)
            {
                [1] = movedLayers[1] with { PhysicalLayout = replacedLayout },
            };
            preview.RenderRoomPlacedLightsForTesting(dc, screen, layoutChangedLayers, includeOverlays: true);
            Assert.Equal(geoRecomputes + 1, preview.RoomGeometryRecomputeCountForTesting);
            geoRecomputes = preview.RoomGeometryRecomputeCountForTesting;

            // 4b. Zones change on an unplaced light (index 2 has RoomTransform == null): invalidates cached default transform.
            var zonesChangedLayers = new List<PreviewLayer>(layoutChangedLayers)
            {
                [2] = layoutChangedLayers[2] with { Zones = [new RectN(0.0, 0.25, 0.15, 0.50)] },
            };
            preview.RenderRoomPlacedLightsForTesting(dc, screen, zonesChangedLayers, includeOverlays: true);
            Assert.Equal(defaultTransformRecomputes + 1, preview.RoomDefaultTransformRecomputeCountForTesting);
            Assert.Equal(geoRecomputes + 1, preview.RoomGeometryRecomputeCountForTesting);
            geoRecomputes = preview.RoomGeometryRecomputeCountForTesting;
            layoutChangedLayers = zonesChangedLayers;

            // 5. Mode toggle (edit -> normal -> edit): invalidates geometry & tags immediately.
            preview.IsRoomPlacementMode = false;
            preview.RenderRoomPlacedLightsForTesting(dc, screen, layoutChangedLayers, includeOverlays: false);
            Assert.True(preview.RoomGeometryRecomputeCountForTesting > geoRecomputes);
            Assert.Null(preview.GetRoomDeviceTagBounds(layoutChangedLayers[0].Id));
            // Unplaced light (index 2 has RoomTransform == null) is pruned when leaving edit mode.
            Assert.Equal(2, preview.RoomGeometryCacheCountForTesting);

            preview.IsRoomPlacementMode = true;
            geoRecomputes = preview.RoomGeometryRecomputeCountForTesting;
            preview.RenderRoomPlacedLightsForTesting(dc, screen, layoutChangedLayers, includeOverlays: true);
            Assert.Equal(geoRecomputes + 3, preview.RoomGeometryRecomputeCountForTesting);
            Assert.Equal(3, preview.RoomGeometryCacheCountForTesting);
            Assert.NotNull(preview.GetRoomDeviceTagBounds(layoutChangedLayers[0].Id));
            geoRecomputes = preview.RoomGeometryRecomputeCountForTesting;

            // 6. Viewport resize: invalidates geometry for all lights.
            var boundsBeforeResize = preview.GetRoomDeviceBounds(layoutChangedLayers[0].Id)!.Value;
            window.Width = 820;
            window.Height = 520;
            preview.Width = 820;
            preview.Height = 520;
            preview.Layers = layoutChangedLayers;
            UiHarness.Pump();
            Assert.True(preview.TryGetScreenRect(out var resizedScreen, out _));
            Assert.True(preview.RoomGeometryRecomputeCountForTesting >= geoRecomputes + 3);
            Assert.NotEqual(boundsBeforeResize, preview.GetRoomDeviceBounds(layoutChangedLayers[0].Id)!.Value);

            // 7. Removing a light from Layers prunes its cache entry.
            var reducedLayers = layoutChangedLayers.Take(2).ToList();
            preview.RenderRoomPlacedLightsForTesting(dc, resizedScreen, reducedLayers, includeOverlays: true);
            Assert.Equal(2, preview.RoomGeometryCacheCountForTesting);

            // 8. Detaching from visual tree clears the cache, and re-attaching cleanly repopulates it.
            window.Content = null;
            UiHarness.Pump();
            Assert.Equal(0, preview.RoomGeometryCacheCountForTesting);

            window.Content = preview;
            preview.Layers = reducedLayers;
            preview.InvalidateVisual();
            UiHarness.Pump();
            Assert.Equal(2, preview.RoomGeometryCacheCountForTesting);
            Assert.NotNull(preview.GetRoomDeviceBounds(reducedLayers[0].Id));
        }
        finally
        {
            window.Close();
            UiHarness.Pump();
        }
    }

    private static (IReadOnlyList<PreviewLayer> FrameA, IReadOnlyList<PreviewLayer> FrameB) BuildSixLightFleetColorFrames(bool placedAll)
    {
        var devices = new[]
        {
            new DeviceConfig
            {
                Id = "tv-strip",
                Name = "TV Backlight",
                Sku = "H6199",
                SegmentCount = 60,
                Runs = LayoutBuilder.Perimeter(12, 18, 12, 18, StartCorner.BottomLeft, clockwise: true),
            },
            new DeviceConfig
            {
                Id = "dual-bars",
                Name = "Flow Pro Bars",
                Sku = "H6056",
                SegmentCount = 30,
                Runs =
                [
                    new SegmentRun { Start = 0, Count = 15, Edge = EdgePreset.Left },
                    new SegmentRun { Start = 15, Count = 15, Edge = EdgePreset.Right },
                ],
            },
            new DeviceConfig
            {
                Id = "desk-lamp",
                Name = "Desk Lamp",
                Sku = "H6008",
                SegmentCount = 1,
                Runs = [new SegmentRun { Start = 0, Count = 1, Edge = EdgePreset.FullScreen }],
            },
            new DeviceConfig
            {
                Id = "floor-lamp",
                Name = "Floor Lamp",
                Sku = "H6076",
                SegmentCount = 24,
                Runs = [new SegmentRun { Start = 0, Count = 24, Edge = EdgePreset.Right }],
            },
            new DeviceConfig
            {
                Id = "desk-strip",
                Name = "Desk Edge Strip",
                Sku = "H619A",
                SegmentCount = 45,
                Runs = [new SegmentRun { Start = 0, Count = 45, Edge = EdgePreset.Bottom }],
            },
            new DeviceConfig
            {
                Id = "custom-panels",
                Name = "Wall Hex Panels",
                Sku = "H6061",
                SegmentCount = 24,
                Runs = [new SegmentRun { Start = 0, Count = 24, Edge = EdgePreset.Top }],
                CustomLayout = new CustomSegmentLayout
                {
                    AspectRatio = 1.6,
                    Nodes = Enumerable.Range(0, 24)
                        .Select(i => new CustomSegmentNode
                        {
                            Bounds = new RectN(0.04 + ((i % 6) * 0.15), 0.08 + ((i / 6) * 0.22), 0.12, 0.16),
                        })
                        .ToList(),
                },
            },
        };

        var transforms = new RoomTransform?[]
        {
            new RoomTransform(0.50, 0.50, 1.00, 0.0),
            new RoomTransform(0.50, 0.50, 0.95, 0.0),
            placedAll ? new RoomTransform(1.18, 0.85, 0.90, 12.0) : null,
            new RoomTransform(-0.18, 0.60, 1.05, -8.0),
            new RoomTransform(0.50, 1.18, 1.00, 0.0),
            new RoomTransform(0.50, -0.18, 0.95, 5.0),
        };

        var paletteA = new[]
        {
            new Rgb(255, 64, 32),
            new Rgb(32, 220, 96),
            new Rgb(48, 128, 255),
            new Rgb(240, 200, 32),
        };
        var paletteB = new[]
        {
            new Rgb(48, 128, 255),
            new Rgb(240, 200, 32),
            new Rgb(255, 64, 32),
            new Rgb(32, 220, 96),
        };

        var frameA = new List<PreviewLayer>(devices.Length);
        var frameB = new List<PreviewLayer>(devices.Length);
        for (var i = 0; i < devices.Length; i++)
        {
            var device = devices[i];
            var zones = LayoutBuilder.ResolveVisualZones(device);
            var layout = DeviceGeometryBuilder.Build(device);
            var colorsA = new Rgb[device.SegmentCount];
            var colorsB = new Rgb[device.SegmentCount];
            for (var s = 0; s < device.SegmentCount; s++)
            {
                colorsA[s] = paletteA[(s + i) % paletteA.Length];
                colorsB[s] = paletteB[(s + i) % paletteB.Length];
            }

            frameA.Add(new PreviewLayer(device.Id, device.Name, zones, colorsA, Enabled: true, RoomTransform: transforms[i], PhysicalLayout: layout));
            frameB.Add(new PreviewLayer(device.Id, device.Name, zones, colorsB, Enabled: true, RoomTransform: transforms[i], PhysicalLayout: layout));
        }

        return (frameA, frameB);
    }

    [AvaloniaFact]
    public async Task RoomPlacement_resolves_tag_collisions_preserves_tag_click_select_and_avoids_drag_jitter()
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

        var viewport = new Rect(preview.Bounds.Size);
        AssertNonOverlappingTagsInsideBounds(preview, viewport, strip.Id, bars.Id, lamp.Id);

        // Also verify zero tag overlap when Monitor Strip is scaled to 200% (max scale).
        layout.CommitRoomTransformCommand.Execute(new RoomTransformEdit(strip.Id, new RoomTransform(0.5, 0.5, RoomTransform.MaxScale, 0.0)));
        UiHarness.Pump();
        AssertNonOverlappingTagsInsideBounds(preview, viewport, strip.Id, bars.Id, lamp.Id);

        // Return strip to 100% and verify clicking an unselected light's collision-resolved tag selects it.
        layout.CommitRoomTransformCommand.Execute(new RoomTransformEdit(strip.Id, new RoomTransform(0.5, 0.5, 1.0, 0.0)));
        UiHarness.Pump();

        var lampTagBefore = preview.GetRoomDeviceTagBounds(lamp.Id)!.Value;
        var barsTagBefore = preview.GetRoomDeviceTagBounds(bars.Id)!.Value;
        Assert.False(lampTagBefore.Intersects(barsTagBefore));

        // Dragging the selected light (strip) must not cause unselected lights' tags to jitter.
        var stripEdge = preview.GetRoomSegmentBounds(strip.Id, 4)!.Value.Center;
        DragAcross(ui.Window, preview, stripEdge, new Point(stripEdge.X + 20, stripEdge.Y - 12));
        Assert.Equal(barsTagBefore, preview.GetRoomDeviceTagBounds(bars.Id)!.Value);
        Assert.Equal(lampTagBefore, preview.GetRoomDeviceTagBounds(lamp.Id)!.Value);

        // Clicking the resolved Desk Lamp tag selects Desk Lamp.
        Click(ui.Window, preview, lampTagBefore.Center);
        Assert.Same(lamp, layout.SelectedDevice);
        AssertNonOverlappingTagsInsideBounds(preview, viewport, strip.Id, bars.Id, lamp.Id);

        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task RoomPlacement_renames_match_zone_buttons_and_confirms_bulk_replace_with_non_clipping_banners()
    {
        await using var ui = UiHarness.Create(MultiLightDeskConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var preview = Preview(ui);
        var strip = ui.Main.Devices[0];
        var bars = ui.Main.Devices[1];
        var lamp = ui.Main.Devices[2];

        layout.CurrentStep = LayoutStep.ScreenAreas;
        layout.IsRoomPlacementMode = true;
        UiHarness.Pump();

        // 1. Toolbar uses zone-projection terminology ("Match all zones" and "Match zones") with matching tooltips.
        var visibleButtons = ui.Window.GetVisualDescendants()
            .OfType<Button>()
            .Where(b => b.IsEffectivelyVisible)
            .ToList();
        var matchAllButton = Assert.Single(visibleButtons, b => string.Equals(b.Content as string, "Match all zones", StringComparison.Ordinal));
        var matchZonesButton = Assert.Single(visibleButtons, b => string.Equals(b.Content as string, "Match zones", StringComparison.Ordinal));
        Assert.DoesNotContain(visibleButtons, b => string.Equals(b.Content as string, "Sync all lights", StringComparison.Ordinal));
        Assert.DoesNotContain(visibleButtons, b => string.Equals(b.Content as string, "Sync this light", StringComparison.Ordinal));
        Assert.Contains("zone", ToolTip.GetTip(matchAllButton) as string ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("zone", ToolTip.GetTip(matchZonesButton) as string ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // 2. Place all three lights with NO custom regions: Match all zones applies immediately without confirmation.
        layout.CommitRoomTransformCommand.Execute(new RoomTransformEdit(strip.Id, new RoomTransform(0.5, 0.5, 1.0, 0.0)));
        layout.CommitRoomTransformCommand.Execute(new RoomTransformEdit(bars.Id, new RoomTransform(0.5, 0.5, 1.0, 0.0)));
        layout.CommitRoomTransformCommand.Execute(new RoomTransformEdit(lamp.Id, new RoomTransform(0.5, 1.15, 0.85, 0.0)));
        UiHarness.Pump();

        layout.SyncAllLightsCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(layout.NeedsSyncZonesConfirm);
        Assert.True(layout.HasSyncZonesStatus);

        // Status banner keeps the bottom Monitor Strip tag fully visible inside the stage card ScrollViewer at 1280x840.
        AssertTagVisibleInsideStageScrollViewer(ui.Window, preview, strip.Id);

        // 3. Add custom SegmentRegions to two lights (strip: 11, lamp: 1 -> 12 across 2 lights) and click Match all zones.
        var customStripArea = new RectN(0.05, 0.05, 0.2, 0.2);
        var customLampArea = new RectN(0.10, 0.10, 0.2, 0.2);
        strip.Model.SegmentRegions = Enumerable.Range(0, 11)
            .Select(i => new SegmentRegionMapping { SegmentIndex = i, Area = customStripArea })
            .ToList();
        bars.Model.SegmentRegions = [];
        lamp.Model.SegmentRegions = [new SegmentRegionMapping { SegmentIndex = 0, Area = customLampArea }];
        ui.Main.NotifyDeviceChanged(strip);
        ui.Main.NotifyDeviceChanged(bars);
        ui.Main.NotifyDeviceChanged(lamp);
        UiHarness.Pump();

        layout.SyncAllLightsCommand.Execute(null);
        UiHarness.Pump();

        Assert.True(layout.NeedsSyncZonesConfirm);
        Assert.Equal("Replace 12 custom screen areas across 2 lights with projected zones?", layout.SyncZonesConfirmText);
        Assert.Equal(11, strip.Model.SegmentRegions.Count);
        Assert.Empty(bars.Model.SegmentRegions);
        Assert.Equal(customLampArea, Assert.Single(lamp.Model.SegmentRegions).Area);

        // Confirmation banner keeps all tags non-overlapping and the bottom Monitor Strip tag fully visible at 1280x840.
        AssertNonOverlappingTagsInsideBounds(preview, new Rect(preview.Bounds.Size), strip.Id, bars.Id, lamp.Id);
        AssertTagVisibleInsideStageScrollViewer(ui.Window, preview, strip.Id);
        ui.Screenshot("layout-room-placement-bulk-confirm");

        // Cancel clears confirmation and leaves all custom SegmentRegions intact.
        layout.CancelSyncZonesCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(layout.NeedsSyncZonesConfirm);
        Assert.Equal(11, strip.Model.SegmentRegions.Count);
        Assert.Equal(customStripArea, strip.Model.SegmentRegions[0].Area);
        Assert.Equal(customLampArea, Assert.Single(lamp.Model.SegmentRegions).Area);

        // Re-trigger and confirm Replace zones -> updates all 3 lights in one grouped undo step.
        layout.SyncAllLightsCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(layout.NeedsSyncZonesConfirm);

        layout.ConfirmSyncZonesCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(layout.NeedsSyncZonesConfirm);
        Assert.True(layout.HasSyncZonesStatus);
        Assert.Equal(15, strip.Model.SegmentRegions.Count);
        Assert.Equal(12, bars.Model.SegmentRegions.Count);
        Assert.NotEqual(customLampArea, Assert.Single(lamp.Model.SegmentRegions).Area);
        AssertTagVisibleInsideStageScrollViewer(ui.Window, preview, strip.Id);

        // Single Undo restores all three lights to their pre-bulk state.
        layout.UndoCommand.Execute(null);
        UiHarness.Pump();
        Assert.Equal(11, strip.Model.SegmentRegions.Count);
        Assert.Empty(bars.Model.SegmentRegions);
        Assert.Equal(customLampArea, Assert.Single(lamp.Model.SegmentRegions).Area);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task LiveLinkZones_prompts_before_overwriting_custom_areas_and_shows_undo_status_after_edits()
    {
        await using var ui = UiHarness.Create(MultiLightDeskConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var preview = Preview(ui);
        var strip = ui.Main.Devices[0];
        var bars = ui.Main.Devices[1];
        var lamp = ui.Main.Devices[2];

        layout.SelectedDevice = strip;
        layout.IsRoomPlacementMode = true;
        UiHarness.Pump();

        var liveLinkToggle = ui.Window.GetVisualDescendants()
            .OfType<Avalonia.Controls.Primitives.ToggleButton>()
            .Single(t => t.IsEffectivelyVisible &&
                string.Equals(Avalonia.Automation.AutomationProperties.GetName(t), "Live-link zones", StringComparison.Ordinal));

        // 1. Zero lights with custom areas -> clicking Live-link zones enables immediately with no banner.
        Click(ui.Window, liveLinkToggle, new Point(liveLinkToggle.Bounds.Width / 2, liveLinkToggle.Bounds.Height / 2));
        Assert.True(layout.IsLiveLinkZones);
        Assert.True(liveLinkToggle.IsChecked);
        Assert.False(layout.NeedsSyncZonesConfirm);
        Assert.False(layout.IsLiveLinkConfirmPending);

        // Turn off again before adding custom screen areas.
        Click(ui.Window, liveLinkToggle, new Point(liveLinkToggle.Bounds.Width / 2, liveLinkToggle.Bounds.Height / 2));
        Assert.False(layout.IsLiveLinkZones);
        Assert.False(liveLinkToggle.IsChecked);

        // 2. Add custom screen area to 1 light (Monitor Strip) and click Live-link zones toggle.
        var originalStripArea = new RectN(0.05, 0.05, 0.25, 0.20);
        strip.Model.SegmentRegions = [new SegmentRegionMapping { SegmentIndex = 0, Area = originalStripArea }];
        ui.Main.NotifyDeviceChanged(strip);
        UiHarness.Pump();

        Click(ui.Window, liveLinkToggle, new Point(liveLinkToggle.Bounds.Width / 2, liveLinkToggle.Bounds.Height / 2));

        Assert.False(layout.IsLiveLinkZones);
        Assert.False(liveLinkToggle.IsChecked);
        Assert.True(layout.NeedsSyncZonesConfirm);
        Assert.True(layout.IsLiveLinkConfirmPending);
        Assert.Contains("pending", liveLinkToggle.Classes);
        Assert.Equal("Enable live-link", layout.SyncZonesConfirmPrimaryText);
        Assert.False(layout.ShowResetPositionOnlyAction);
        Assert.Contains("1 light has custom screen areas", layout.SyncZonesConfirmText, StringComparison.Ordinal);
        Assert.Contains(strip.Title, layout.SyncZonesConfirmText, StringComparison.Ordinal);
        Assert.DoesNotContain("SegmentRegions", layout.SyncZonesConfirmText, StringComparison.Ordinal);
        Assert.DoesNotContain("RoomTransform", layout.SyncZonesConfirmText, StringComparison.Ordinal);
        AssertTagVisibleInsideStageScrollViewer(ui.Window, preview, strip.Id);
        ui.Screenshot("layout-room-placement-livelink-confirm");

        // While confirmation is pending, move/scale/rotate/flip MUST NOT overwrite SegmentRegions.
        layout.CommitRoomTransformCommand.Execute(new RoomTransformEdit(strip.Id, new RoomTransform(0.6, 0.4, 1.0, 0.0)));
        layout.RoomScalePercent = 110m;
        layout.RoomRotationDegrees = 15m;
        layout.FlipRoomHorizontalCommand.Execute(null);
        UiHarness.Pump();
        Assert.Equal(originalStripArea, Assert.Single(strip.Model.SegmentRegions).Area);

        // Cancel dismisses the banner without enabling live-link.
        layout.CancelSyncZonesCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(layout.IsLiveLinkZones);
        Assert.False(layout.NeedsSyncZonesConfirm);
        Assert.False(layout.IsLiveLinkConfirmPending);
        Assert.DoesNotContain("pending", liveLinkToggle.Classes);

        // 3. Add custom area to a second light too -> plural count in confirmation text.
        var originalLampArea = new RectN(0.10, 0.10, 0.20, 0.20);
        lamp.Model.SegmentRegions = [new SegmentRegionMapping { SegmentIndex = 0, Area = originalLampArea }];
        ui.Main.NotifyDeviceChanged(lamp);
        UiHarness.Pump();

        layout.IsLiveLinkZones = true;
        UiHarness.Pump();
        Assert.False(layout.IsLiveLinkZones);
        Assert.True(layout.NeedsSyncZonesConfirm);
        Assert.Contains("2 lights have custom screen areas", layout.SyncZonesConfirmText, StringComparison.Ordinal);

        // Confirm Enable live-link.
        layout.ConfirmSyncZonesCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(layout.IsLiveLinkZones);
        Assert.True(liveLinkToggle.IsChecked);
        Assert.False(layout.NeedsSyncZonesConfirm);

        // 4. Every transform edit (move, scale, rotation, flip) while live-link is active shows SyncZonesStatus with Undo.
        layout.CommitRoomTransformCommand.Execute(new RoomTransformEdit(strip.Id, new RoomTransform(0.55, 0.45, 1.0, 0.0)));
        UiHarness.Pump();
        Assert.True(layout.HasSyncZonesStatus);
        Assert.Equal("Updated 15 segment zones from room position.", layout.SyncZonesStatus);
        Assert.True(layout.CanUndo);
        ui.Screenshot("layout-room-placement-livelink-undo-status");

        // Undo restores both previous RoomTransform and previous SegmentRegions in one step.
        layout.UndoCommand.Execute(null);
        UiHarness.Pump();
        Assert.Equal(originalStripArea, Assert.Single(strip.Model.SegmentRegions).Area);
        Assert.True(strip.Model.CanvasFlipX);

        // Flip, scale, and rotation also set SyncZonesStatus.
        layout.FlipRoomVerticalCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(layout.HasSyncZonesStatus);
        Assert.Equal("Updated 15 segment zones from room position.", layout.SyncZonesStatus);

        layout.RoomScalePercent = 120m;
        UiHarness.Pump();
        Assert.True(layout.HasSyncZonesStatus);

        layout.RoomRotationDegrees = 25m;
        UiHarness.Pump();
        Assert.True(layout.HasSyncZonesStatus);

        // 5. Dismissal paths for live-link confirmation: light switch, exit Room Placement, Escape key.
        layout.IsLiveLinkZones = false;
        UiHarness.Pump();
        layout.IsLiveLinkZones = true;
        UiHarness.Pump();
        Assert.True(layout.NeedsSyncZonesConfirm);

        // Switching lights dismisses pending live-link confirmation cleanly.
        layout.SelectedDevice = bars;
        UiHarness.Pump();
        Assert.False(layout.NeedsSyncZonesConfirm);
        Assert.False(layout.IsLiveLinkZones);

        // Exiting Room Placement dismisses pending live-link confirmation cleanly.
        layout.IsLiveLinkZones = true;
        UiHarness.Pump();
        Assert.True(layout.NeedsSyncZonesConfirm);
        layout.IsRoomPlacementMode = false;
        UiHarness.Pump();
        Assert.False(layout.NeedsSyncZonesConfirm);
        Assert.False(layout.IsLiveLinkZones);

        // Pressing Escape dismisses pending live-link confirmation cleanly.
        layout.IsRoomPlacementMode = true;
        layout.IsLiveLinkZones = true;
        UiHarness.Pump();
        Assert.True(layout.NeedsSyncZonesConfirm);
        preview.Focus();
        UiHarness.Pump();
        ui.Window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        UiHarness.Pump();
        Assert.False(layout.NeedsSyncZonesConfirm);
        Assert.False(layout.IsLiveLinkZones);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task ResetRoomTransform_prompts_to_clear_zones_with_single_step_undo_and_clean_dismissal()
    {
        await using var ui = UiHarness.Create(MultiLightDeskConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var preview = Preview(ui);
        var strip = ui.Main.Devices[0];
        var bars = ui.Main.Devices[1];

        layout.SelectedDevice = strip;
        layout.IsRoomPlacementMode = true;
        UiHarness.Pump();

        // 1. Place strip with NO custom regions -> Reset position clears immediately with no banner.
        layout.CommitRoomTransformCommand.Execute(new RoomTransformEdit(strip.Id, new RoomTransform(0.6, 0.4, 1.1, 10.0)));
        UiHarness.Pump();
        Assert.True(strip.Model.HasRoomTransform);
        Assert.Empty(strip.Model.SegmentRegions);

        layout.ResetRoomTransformCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(layout.NeedsSyncZonesConfirm);
        Assert.False(strip.Model.HasRoomTransform);

        // 2. Place strip AND project zones -> Reset position opens inline prompt with 3 buttons.
        var placedTransform = new RoomTransform(0.6, 0.4, 1.1, 10.0);
        layout.CommitRoomTransformCommand.Execute(new RoomTransformEdit(strip.Id, placedTransform));
        layout.SyncZonesFromPositionCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(strip.Model.HasRoomTransform);
        Assert.Equal(15, strip.Model.SegmentRegions.Count);
        var projectedBeforeReset = strip.Model.SegmentRegions.Select(r => r.Area).ToList();

        layout.ResetRoomTransformCommand.Execute(null);
        UiHarness.Pump();

        Assert.True(layout.NeedsSyncZonesConfirm);
        Assert.Equal("Reset position and zones", layout.SyncZonesConfirmPrimaryText);
        Assert.True(layout.ShowResetPositionOnlyAction);
        Assert.DoesNotContain("SegmentRegions", layout.SyncZonesConfirmText, StringComparison.Ordinal);
        Assert.DoesNotContain("RoomTransform", layout.SyncZonesConfirmText, StringComparison.Ordinal);
        Assert.True(strip.Model.HasRoomTransform);
        Assert.Equal(15, strip.Model.SegmentRegions.Count);
        AssertTagVisibleInsideStageScrollViewer(ui.Window, preview, strip.Id);
        ui.Screenshot("layout-room-placement-reset-confirm");

        // Verify all three buttons are visible in the inline banner.
        var visibleButtons = ui.Window.GetVisualDescendants()
            .OfType<Button>()
            .Where(b => b.IsEffectivelyVisible)
            .Select(b => b.Content as string)
            .ToList();
        Assert.Contains("Reset position and zones", visibleButtons);
        Assert.Contains("Reset position only", visibleButtons);
        Assert.Contains("Cancel", visibleButtons);

        // Cancel leaves both RoomTransform and SegmentRegions untouched.
        layout.CancelSyncZonesCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(layout.NeedsSyncZonesConfirm);
        Assert.True(strip.Model.HasRoomTransform);
        Assert.Equal(15, strip.Model.SegmentRegions.Count);

        // Switching lights dismisses pending reset confirmation cleanly.
        layout.ResetRoomTransformCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(layout.NeedsSyncZonesConfirm);
        layout.SelectedDevice = bars;
        UiHarness.Pump();
        Assert.False(layout.NeedsSyncZonesConfirm);
        Assert.True(strip.Model.HasRoomTransform);
        Assert.Equal(15, strip.Model.SegmentRegions.Count);

        // Exiting Room Placement dismisses pending reset confirmation cleanly.
        layout.SelectedDevice = strip;
        layout.ResetRoomTransformCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(layout.NeedsSyncZonesConfirm);
        layout.IsRoomPlacementMode = false;
        UiHarness.Pump();
        Assert.False(layout.NeedsSyncZonesConfirm);
        Assert.True(strip.Model.HasRoomTransform);
        Assert.Equal(15, strip.Model.SegmentRegions.Count);

        // Pressing Escape dismisses pending reset confirmation cleanly.
        layout.IsRoomPlacementMode = true;
        layout.ResetRoomTransformCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(layout.NeedsSyncZonesConfirm);
        preview.Focus();
        UiHarness.Pump();
        ui.Window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        UiHarness.Pump();
        Assert.False(layout.NeedsSyncZonesConfirm);
        Assert.True(strip.Model.HasRoomTransform);
        Assert.Equal(15, strip.Model.SegmentRegions.Count);

        // 3. Choosing "Reset position only" clears RoomTransform while keeping SegmentRegions.
        layout.ResetRoomTransformCommand.Execute(null);
        UiHarness.Pump();
        layout.ConfirmResetPositionOnlyCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(layout.NeedsSyncZonesConfirm);
        Assert.False(strip.Model.HasRoomTransform);
        Assert.Equal(15, strip.Model.SegmentRegions.Count);

        // Undo restores the RoomTransform so we can test "Reset position and zones".
        layout.UndoCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(strip.Model.HasRoomTransform);
        Assert.Equal(15, strip.Model.SegmentRegions.Count);

        // 4. Choosing "Reset position and zones" clears both RoomTransform and SegmentRegions in ONE undo step with SyncZonesStatus.
        layout.ResetRoomTransformCommand.Execute(null);
        UiHarness.Pump();
        layout.ConfirmSyncZonesCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(layout.NeedsSyncZonesConfirm);
        Assert.False(strip.Model.HasRoomTransform);
        Assert.Empty(strip.Model.SegmentRegions);
        Assert.False(layout.HasCustomRegions);
        Assert.True(layout.HasSyncZonesStatus);
        Assert.Equal("Reset position and cleared 15 screen zones.", layout.SyncZonesStatus);

        // Single Undo restores BOTH RoomTransform and all 15 SegmentRegions.
        layout.UndoCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(strip.Model.HasRoomTransform);
        Assert.Equal(placedTransform.X, strip.Model.CanvasX!.Value, precision: 4);
        Assert.Equal(placedTransform.Y, strip.Model.CanvasY!.Value, precision: 4);
        Assert.Equal(placedTransform.Scale, strip.Model.CanvasScale!.Value, precision: 4);
        Assert.Equal(placedTransform.RotationDeg, strip.Model.CanvasRotationDeg!.Value, precision: 4);
        Assert.Equal(projectedBeforeReset, strip.Model.SegmentRegions.Select(r => r.Area).ToList());
        Assert.Empty(ui.BindingErrors);
    }

    private static void AssertNonOverlappingTagsInsideBounds(ScreenPreview preview, Rect viewport, params string[] layerIds)
    {
        var tags = new List<(string Id, Rect Rect)>(layerIds.Length);
        foreach (var id in layerIds)
        {
            var tag = preview.GetRoomDeviceTagBounds(id);
            Assert.NotNull(tag);
            Assert.True(
                viewport.Contains(tag.Value.TopLeft) && viewport.Contains(tag.Value.BottomRight),
                $"Tag for '{id}' ({tag.Value}) clipped outside preview viewport ({viewport}).");
            tags.Add((id, tag.Value));
        }

        for (var i = 0; i < tags.Count; i++)
        {
            for (var j = i + 1; j < tags.Count; j++)
            {
                Assert.False(
                    tags[i].Rect.Intersects(tags[j].Rect),
                    $"Tags for '{tags[i].Id}' ({tags[i].Rect}) and '{tags[j].Id}' ({tags[j].Rect}) intersect.");
            }
        }
    }

    private static void AssertTagVisibleInsideStageScrollViewer(Window window, ScreenPreview preview, string layerId)
    {
        var tag = preview.GetRoomDeviceTagBounds(layerId);
        Assert.NotNull(tag);

        var scrollViewer = preview.GetVisualAncestors().OfType<ScrollViewer>().First();
        var topLeft = preview.TranslatePoint(tag.Value.TopLeft, scrollViewer);
        var bottomRight = preview.TranslatePoint(tag.Value.BottomRight, scrollViewer);
        Assert.NotNull(topLeft);
        Assert.NotNull(bottomRight);

        var visibleRect = new Rect(scrollViewer.Bounds.Size);
        Assert.True(
            topLeft.Value.Y >= visibleRect.Top && bottomRight.Value.Y <= visibleRect.Bottom,
            $"Tag for '{layerId}' ({topLeft.Value.Y:F1}..{bottomRight.Value.Y:F1}) clipped outside stage viewport ({visibleRect.Top:F1}..{visibleRect.Bottom:F1}) in window {window.Bounds.Size}.");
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
