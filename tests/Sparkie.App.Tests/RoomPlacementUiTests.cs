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

        // Clicking "Sync zones from position" projects the placed position onto SegmentRegions (bottom-right).
        layout.SyncZonesFromPositionCommand.Execute(null);
        UiHarness.Pump();

        var synced = Assert.Single(lamp.Model.SegmentRegions);
        Assert.NotEqual(manualArea, synced.Area);
        Assert.True(synced.Area.Right > 0.95 && synced.Area.Bottom > 0.95, $"Expected bottom-right zone, got {synced.Area}");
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
