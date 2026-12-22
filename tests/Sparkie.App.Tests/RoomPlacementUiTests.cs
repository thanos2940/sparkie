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
