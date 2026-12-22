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

        DragAcross(ui.Window, preview, lampRotate.Value, new Point(lampRotate.Value.X + 40, lampRotate.Value.Y + 10));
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
