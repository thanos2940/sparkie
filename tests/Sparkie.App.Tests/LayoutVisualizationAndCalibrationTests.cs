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

public sealed class LayoutVisualizationAndCalibrationTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    [AvaloniaFact]
    public async Task DeviceShapeView_renders_user_devices_and_supports_all_selection_mechanics()
    {
        var config = MultiDeviceConfig();
        await using var ui = UiHarness.Create(config);
        ui.ShowPage(AppPage.Layout);

        var layoutVm = ui.Main.LayoutPage;
        var shapeView = ui.Window.GetVisualDescendants().OfType<DeviceShapeView>().Single(v => v.Name == "ShapeView");

        // 1. H6054: 12 segments in 2 vertical columns of 6 (the segment picker is on step 3, Screen areas)
        layoutVm.SelectedDevice = ui.Main.Devices[0];
        UiHarness.Pump();
        layoutVm.CurrentStep = LayoutStep.ScreenAreas;
        UiHarness.Pump();
        Assert.NotNull(layoutVm.DeviceLayout);
        Assert.Equal(DeviceShapeKind.DualLightBars, layoutVm.DeviceLayout!.Shape);
        Assert.Equal(12, layoutVm.DeviceLayout.Nodes.Count);
        Assert.Equal(["Left Bar", "Right Bar"], layoutVm.PartHeaders);
        Assert.NotNull(shapeView.GetNodeRenderRect(0));
        Assert.NotNull(shapeView.GetNodeRenderRect(11));

        // Single click node 2
        ClickNode(ui.Window, shapeView, 2);
        Assert.Equal([2], layoutVm.SelectedSegments);

        // Ctrl+Click toggles node 8 in, then toggles node 2 out
        ClickNode(ui.Window, shapeView, 8, RawInputModifiers.Control);
        Assert.Equal([2, 8], layoutVm.SelectedSegments);
        ClickNode(ui.Window, shapeView, 2, RawInputModifiers.Control);
        Assert.Equal([8], layoutVm.SelectedSegments);

        // Shift+Click selects contiguous range 8..11
        ClickNode(ui.Window, shapeView, 11, RawInputModifiers.Shift);
        Assert.Equal([8, 9, 10, 11], layoutVm.SelectedSegments);

        // Pointer drag/swipe marquee across Left Bar (nodes 0..5)
        var r0 = shapeView.GetNodeRenderRect(0)!.Value;
        var r5 = shapeView.GetNodeRenderRect(5)!.Value;
        DragAcross(ui.Window, shapeView, r0.TopLeft - new Point(4, 4), r5.BottomRight + new Point(4, 4));
        Assert.Equal([0, 1, 2, 3, 4, 5], layoutVm.SelectedSegments);

        // ScreenPreview stays synced with SelectedSegments
        var preview = ui.Window.GetVisualDescendants().OfType<ScreenPreview>().Single(p => p.Name == "PreviewControl");
        Assert.Equal([0, 1, 2, 3, 4, 5], preview.SelectedSegments);

        // PartHeaders quick selection + All / Clear / Invert
        layoutVm.SelectPartCommand.Execute("Right Bar");
        Assert.Equal([6, 7, 8, 9, 10, 11], layoutVm.SelectedSegments);
        layoutVm.InvertSegmentSelectionCommand.Execute(null);
        Assert.Equal([0, 1, 2, 3, 4, 5], layoutVm.SelectedSegments);
        layoutVm.SelectAllSegmentsCommand.Execute(null);
        Assert.Equal(12, layoutVm.SelectedSegments.Count);
        layoutVm.ClearSegmentSelectionCommand.Execute(null);
        Assert.Empty(layoutVm.SelectedSegments);

        // 2. H6199 (15 TV perimeter), H617C (15 strip), H6022 (15 BLE & 132 LAN), H6008 (1 bulb)
        layoutVm.SelectedDevice = ui.Main.Devices[1]; // H6199
        UiHarness.Pump();
        Assert.Equal(DeviceShapeKind.TvPerimeter, layoutVm.DeviceLayout!.Shape);
        Assert.Equal(15, layoutVm.DeviceLayout.Nodes.Count);
        Assert.Equal(["Left", "Top", "Right", "Bottom"], layoutVm.PartHeaders);
        layoutVm.SelectPartCommand.Execute("Top");
        Assert.Equal([3, 4, 5, 6, 7], layoutVm.SelectedSegments);

        layoutVm.SelectedDevice = ui.Main.Devices[2]; // H617C
        UiHarness.Pump();
        Assert.Equal(DeviceShapeKind.LedStrip, layoutVm.DeviceLayout!.Shape);
        Assert.Equal(15, layoutVm.DeviceLayout.Nodes.Count);

        layoutVm.SelectedDevice = ui.Main.Devices[3]; // H6022 BLE (15)
        UiHarness.Pump();
        Assert.Equal(DeviceShapeKind.TableLamp, layoutVm.DeviceLayout!.Shape);
        Assert.Equal(15, layoutVm.DeviceLayout.Nodes.Count);

        layoutVm.SelectedDevice = ui.Main.Devices[4]; // H6022 LAN (132)
        UiHarness.Pump();
        Assert.Equal(DeviceShapeKind.TableLamp, layoutVm.DeviceLayout!.Shape);
        Assert.Equal(132, layoutVm.DeviceLayout.Nodes.Count);
        Assert.NotNull(shapeView.GetNodeRenderRect(131));

        layoutVm.SelectedDevice = ui.Main.Devices[5]; // H6008 Bulb (1)
        UiHarness.Pump();
        Assert.Equal(DeviceShapeKind.Bulb, layoutVm.DeviceLayout!.Shape);
        Assert.Single(layoutVm.DeviceLayout.Nodes);

        // DevicesPage also shows compact DeviceShapeView without binding errors
        ui.ShowPage(AppPage.Lights);
        ui.Main.LightsPage.SelectedDevice = ui.Main.Devices[0];
        UiHarness.Pump();
        var compactShape = ui.Window.GetVisualDescendants().OfType<DeviceShapeView>().FirstOrDefault(v => v.Compact);
        Assert.NotNull(compactShape);
        Assert.Equal(DeviceShapeKind.DualLightBars, compactShape!.Layout?.Shape);

        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Quick_orientation_and_transforms_remap_deterministically_and_persist()
    {
        var config = MultiDeviceConfig();
        await using var ui = UiHarness.Create(config);
        ui.ShowPage(AppPage.Layout);

        var layoutVm = ui.Main.LayoutPage;
        var bars = ui.Main.Devices[0]; // H6054 12 segments
        layoutVm.SelectedDevice = bars;
        UiHarness.Pump();

        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11], layoutVm.VisualToHardware);
        Assert.True(layoutVm.IsOrientationVertical);

        // Horizontal orientation changes H6054 layout to Top Bar / Bottom Bar
        layoutVm.SetHorizontalCommand.Execute(null);
        Assert.True(layoutVm.IsOrientationHorizontal);
        Assert.Equal(["Top Bar", "Bottom Bar"], layoutVm.PartHeaders);
        Assert.Equal(DeviceOrientation.Horizontal, bars.Model.Calibration.Orientation);

        layoutVm.SetVerticalCommand.Execute(null);
        Assert.Equal(["Left Bar", "Right Bar"], layoutVm.PartHeaders);

        // Flip Horizontal swaps Left Bar <-> Right Bar
        layoutVm.FlipHorizontalCommand.Execute(null);
        Assert.Equal([6, 7, 8, 9, 10, 11, 0, 1, 2, 3, 4, 5], layoutVm.VisualToHardware);

        // Flip Vertical flips top <-> bottom within each bar
        layoutVm.FlipVerticalCommand.Execute(null);
        Assert.Equal([11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 0], layoutVm.VisualToHardware);

        // Rotate 90° cycles orientation
        layoutVm.Rotate90Command.Execute(null);
        Assert.Equal(DeviceOrientation.Rotated90, bars.Model.Calibration.Orientation);

        // Persists across save/reload
        ui.Main.FlushSave();
        var saved = ConfigStore.Load(ui.ConfigPath, out var problem);
        Assert.Null(problem);
        Assert.Equal(DeviceOrientation.Rotated90, saved.Devices[0].Calibration.Orientation);
        Assert.True(saved.Devices[0].Calibration.FlipHorizontal);
        Assert.True(saved.Devices[0].Calibration.FlipVertical);

        // Reset restores identity
        layoutVm.ResetCalibrationCommand.Execute(null);
        AssertDefaultCalibration(bars.Model.Calibration);
        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11], layoutVm.VisualToHardware);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Interactive_segment_calibration_supports_bijection_undo_autocomplete_sweep_save_cancel_and_cleanup()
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
                new SegmentRun { Start = 0, Count = 6, Edge = EdgePreset.Left },
                new SegmentRun { Start = 6, Count = 6, Edge = EdgePreset.Right },
            ],
        };
        var extra = new DeviceConfig
        {
            Name = "Bulb",
            Sku = "H6008",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:01",
            SegmentCount = 1,
            BleMode = BleStreamMode.SingleColorAlt,
            Runs = [LayoutBuilder.EdgeRun(EdgePreset.Center, 1)],
        };
        ModelCatalog.ApplyDefaults(bars);
        bars.Transport = TransportKind.Lan;
        bars.Address = "LAN";
        bars.RazerStartDelayMs = 0;

        await using var ui = UiHarness.Create(new AppConfig
        {
            Capture = { Backend = CaptureBackendKind.TestEdges },
            Devices = [bars, extra],
        });

        ui.ShowPage(AppPage.Layout);
        var layoutVm = ui.Main.LayoutPage;
        var barsVm = ui.Main.Devices[0];
        layoutVm.SelectedDevice = barsVm;
        UiHarness.Pump();

        // Start calibration: step 0 lights ONLY hardware segment 0 in bright White
        await layoutVm.StartSegmentCalibrationCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.True(layoutVm.IsSegmentCalibrationActive);
        Assert.Equal(LayoutStep.Orientation, layoutVm.CurrentStep);
        var cal = Assert.IsType<SegmentCalibrationViewModel>(layoutVm.SegmentCalibration);
        Assert.Equal(0, cal.CurrentHardwareStep);
        Assert.True(await UiHarness.WaitUntilAsync(() =>
            ui.Light.RazerFrames.Any(f => f.Length == 12 && f[0] == Rgb.White && f.Skip(1).All(c => c == Rgb.Black)), Timeout));

        // Find the calibration DeviceShapeView in visual tree and click node 11
        var calShape = ui.Window.GetVisualDescendants().OfType<DeviceShapeView>().Single(v => v.IsCalibrationTargetMode);
        ClickNode(ui.Window, calShape, 11);
        UiHarness.Pump();
        Assert.Equal(1, cal.CurrentHardwareStep);
        Assert.Equal(0, cal.AssignedVisualToHardware[11]);
        Assert.True(await UiHarness.WaitUntilAsync(() =>
            ui.Light.RazerFrames.Any(f => f.Length == 12 && f[1] == Rgb.White && f[0] == Rgb.Black && f.Skip(2).All(c => c == Rgb.Black)), Timeout));

        // Strict bijection guard: clicking node 11 again is rejected
        ClickNode(ui.Window, calShape, 11);
        UiHarness.Pump();
        Assert.Equal(1, cal.CurrentHardwareStep);
        Assert.True(cal.IsHintError);
        Assert.Equal("Segment already mapped — use Back to undo", cal.StatusHint);

        // StepBack undoes node 11 and re-lights hardware segment 0
        await cal.StepBackCommand.ExecuteAsync(null);
        Assert.Equal(0, cal.CurrentHardwareStep);
        Assert.Null(cal.AssignedVisualToHardware[11]);
        Assert.False(cal.CanStepBack);

        // Two consecutive clicks (11, then 10) enable Auto-complete (-1 order)
        ClickNode(ui.Window, calShape, 11);
        Assert.False(cal.CanAutoComplete);
        ClickNode(ui.Window, calShape, 10);
        Assert.True(cal.CanAutoComplete);

        await cal.AutoCompleteRemainingCommand.ExecuteAsync(null);
        Assert.True(cal.IsComplete);
        Assert.Equal(Enumerable.Range(0, 12).Reverse().Select(i => (int?)i).ToArray(), cal.AssignedVisualToHardware);

        // Cancel restores pre-calibration snapshot and stops DeviceTestRunner
        await cal.CancelCommand.ExecuteAsync(null);
        Assert.False(layoutVm.IsSegmentCalibrationActive);
        AssertDefaultCalibration(barsVm.Model.Calibration);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Host.Tests.Output is null, Timeout));

        // Re-start with an initial FlipHorizontal snapshot, complete & Save
        barsVm.Model.Calibration.FlipHorizontal = true;
        await layoutVm.StartSegmentCalibrationCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => barsVm.State == OutputState.Running, Timeout));
        cal = layoutVm.SegmentCalibration!;
        await cal.AssignVisualNodeCommand.ExecuteAsync(11);
        await cal.AssignVisualNodeCommand.ExecuteAsync(10);
        await cal.AutoCompleteRemainingCommand.ExecuteAsync(null);
        Assert.True(cal.CanVerifySweep);
        Assert.True(cal.CanSave);

        // Verify sweep runs cleanly
        ui.Light.RazerFrames.Clear();
        await cal.VerifySweepCommand.ExecuteAsync(null);
        Assert.Contains(ui.Light.RazerFrames, f => f.Length == 12 && f[11] == Rgb.White);
        Assert.Contains(ui.Light.RazerFrames, f => f.Length == 12 && f[0] == Rgb.White);

        await cal.SaveCommand.ExecuteAsync(null);
        Assert.False(layoutVm.IsSegmentCalibrationActive);
        Assert.Equal([11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 0], barsVm.Model.Calibration.VisualToHardware);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Host.Tests.Output is null, Timeout));

        // Lifecycle guards: leaving Layout page, switching device, starting sync, or removing device closes wizard & stops runner
        await layoutVm.StartSegmentCalibrationCommand.ExecuteAsync(null);
        Assert.True(layoutVm.IsSegmentCalibrationActive);
        ui.ShowPage(AppPage.Sync);
        Assert.True(await UiHarness.WaitUntilAsync(() => !layoutVm.IsSegmentCalibrationActive && ui.Host.Tests.Output is null, Timeout));

        ui.ShowPage(AppPage.Layout);
        await layoutVm.StartSegmentCalibrationCommand.ExecuteAsync(null);
        Assert.True(layoutVm.IsSegmentCalibrationActive);
        layoutVm.SelectedDevice = ui.Main.Devices[1];
        Assert.True(await UiHarness.WaitUntilAsync(() => !layoutVm.IsSegmentCalibrationActive && ui.Host.Tests.Output is null, Timeout));

        layoutVm.SelectedDevice = barsVm;
        await layoutVm.StartSegmentCalibrationCommand.ExecuteAsync(null);
        Assert.True(layoutVm.IsSegmentCalibrationActive);
        await ui.Main.LightsPage.TestCommand.ExecuteAsync("Red");
        Assert.False(layoutVm.IsSegmentCalibrationActive);
        await ui.Main.StopTestAsync();

        await layoutVm.StartSegmentCalibrationCommand.ExecuteAsync(null);
        Assert.True(layoutVm.IsSegmentCalibrationActive);
        await ui.Main.StartSyncAsync();
        Assert.False(layoutVm.IsSegmentCalibrationActive);
        Assert.True(ui.Main.IsSyncing);
        await ui.Main.StopSyncAsync();

        await layoutVm.StartSegmentCalibrationCommand.ExecuteAsync(null);
        Assert.True(layoutVm.IsSegmentCalibrationActive);
        await ui.Main.RemoveDeviceAsync(barsVm);
        Assert.False(layoutVm.IsSegmentCalibrationActive);
        Assert.Null(ui.Host.Tests.Output);

        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task ScreenPreview_region_picker_respects_AllowRegionSelection_threshold_and_SpreadMode()
    {
        var config = MultiDeviceConfig();
        await using var ui = UiHarness.Create(config);

        // 1. SyncPage ScreenPreview has AllowRegionSelection == false: dragging must NOT mutate SegmentRegions
        ui.ShowPage(AppPage.Sync);
        var syncPreview = ui.Window.GetVisualDescendants().OfType<ScreenPreview>().Single();
        Assert.False(syncPreview.AllowRegionSelection);
        syncPreview.TryGetScreenRect(out _, out var syncContent);
        DragAcross(ui.Window, syncPreview, syncContent.TopLeft + new Point(10, 10), syncContent.BottomRight - new Point(10, 10));
        Assert.Empty(ui.Main.Devices[0].Model.SegmentRegions);

        // 2. LayoutPage ScreenPreview has AllowRegionSelection == true
        ui.ShowPage(AppPage.Layout);
        var layoutVm = ui.Main.LayoutPage;
        var barsVm = ui.Main.Devices[0];
        layoutVm.SelectedDevice = barsVm;
        UiHarness.Pump();
        layoutVm.CurrentStep = LayoutStep.ScreenAreas;
        UiHarness.Pump();

        var layoutPreview = ui.Window.GetVisualDescendants().OfType<ScreenPreview>().Single(p => p.Name == "PreviewControl");
        Assert.True(layoutPreview.AllowRegionSelection);
        Assert.True(layoutPreview.TryGetScreenRect(out _, out var content));

        // Select segment 0 and perform a tiny accidental click (< 4 px): ignored
        layoutVm.SelectedSegments = [0];
        DragAcross(ui.Window, layoutPreview, content.Center, content.Center + new Point(1.5, 1.5));
        Assert.Empty(barsVm.Model.SegmentRegions);

        // Drag real region with 1 segment selected -> exact RectN
        var startPt = new Point(content.X + (content.Width * 0.20), content.Y + (content.Height * 0.25));
        var endPt = new Point(content.X + (content.Width * 0.60), content.Y + (content.Height * 0.75));
        DragAcross(ui.Window, layoutPreview, startPt, endPt);
        var single = Assert.Single(barsVm.Model.SegmentRegions);
        Assert.Equal(0, single.SegmentIndex);
        Assert.Equal(0.20, single.Area.X, 2);
        Assert.Equal(0.25, single.Area.Y, 2);
        Assert.Equal(0.40, single.Area.W, 2);
        Assert.Equal(0.50, single.Area.H, 2);

        // Select 4 segments [0, 1, 2, 3], SpreadMode == Auto, wide region (W >= H) -> splits horizontally
        layoutVm.SelectedSegments = [3, 1, 0, 2]; // unsorted input must sort in visual order 0,1,2,3
        Assert.Equal([0, 1, 2, 3], layoutVm.SelectedSegments);
        layoutVm.SpreadMode = RegionSpreadAxis.Auto;
        DragAcross(
            ui.Window,
            layoutPreview,
            new Point(content.X + (content.Width * 0.10), content.Y + (content.Height * 0.10)),
            new Point(content.X + (content.Width * 0.90), content.Y + (content.Height * 0.30)));
        Assert.Equal(4, barsVm.Model.SegmentRegions.Count);
        for (var i = 0; i < 4; i++)
        {
            var m = barsVm.Model.SegmentRegions[i];
            Assert.Equal(i, m.SegmentIndex);
            Assert.Equal(0.10 + (i * 0.20), m.Area.X, 2);
            Assert.Equal(0.20, m.Area.W, 2);
            Assert.Equal(0.10, m.Area.Y, 2);
            Assert.Equal(0.20, m.Area.H, 2);
        }

        // Tall region (H > W) with SpreadMode == Auto -> splits vertically (start on empty screen space, not the active top-left resize handle)
        DragAcross(
            ui.Window,
            layoutPreview,
            new Point(content.X + (content.Width * 0.20), content.Y + (content.Height * 0.90)),
            new Point(content.X + (content.Width * 0.10), content.Y + (content.Height * 0.10)));
        for (var i = 0; i < 4; i++)
        {
            var m = barsVm.Model.SegmentRegions[i];
            Assert.Equal(0.10, m.Area.X, 2);
            Assert.Equal(0.10, m.Area.W, 2);
            Assert.Equal(0.10 + (i * 0.20), m.Area.Y, 2);
            Assert.Equal(0.20, m.Area.H, 2);
        }

        // Same Area (Shared) mode assigns exact RectN to every selected segment
        layoutVm.IsSameArea = true;
        Assert.Equal(RegionSpreadAxis.Shared, layoutVm.SpreadMode);
        layoutVm.ApplyRegionPresetCommand.Execute("Center");
        Assert.All(barsVm.Model.SegmentRegions, m => Assert.Equal(new RectN(0.25, 0.25, 0.5, 0.5), m.Area));

        // Fine-tune X%/Y%/W%/H% sliders update SegmentRegions deterministically
        layoutVm.RegionXPercent = 10;
        layoutVm.RegionYPercent = 20;
        layoutVm.RegionWPercent = 30;
        layoutVm.RegionHPercent = 40;
        Assert.All(barsVm.Model.SegmentRegions, m =>
        {
            Assert.Equal(0.10, m.Area.X, 2);
            Assert.Equal(0.20, m.Area.Y, 2);
            Assert.Equal(0.30, m.Area.W, 2);
            Assert.Equal(0.40, m.Area.H, 2);
        });

        // UpdateSummary counts R4 custom regions even with Runs cleared
        barsVm.Model.Runs.Clear();
        layoutVm.SelectAllSegmentsCommand.Execute(null);
        layoutVm.ApplyRegionPresetCommand.Execute("FullScreen");
        Assert.False(layoutVm.HasMappingWarning);
        Assert.Equal("All 12 segments are placed.", layoutVm.MappingSummary);

        // Quick Setup preset clears conflicting SegmentRegions
        layoutVm.ApplySideBarsCommand.Execute(null);
        Assert.Empty(barsVm.Model.SegmentRegions);

        // ClearCustomRegions removes explicit overrides
        layoutVm.SelectedSegments = [0, 1];
        layoutVm.ApplyRegionPresetCommand.Execute("TopLeft");
        Assert.Equal(2, barsVm.Model.SegmentRegions.Count);
        layoutVm.ClearCustomRegionsCommand.Execute(null);
        Assert.Empty(barsVm.Model.SegmentRegions);

        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task ScreenPreview_gates_drawing_when_selection_is_empty_and_updates_guidance_and_cursor()
    {
        var config = MultiDeviceConfig();
        await using var ui = UiHarness.Create(config);
        ui.ShowPage(AppPage.Layout);

        var layoutVm = ui.Main.LayoutPage;
        var barsVm = ui.Main.Devices[0];
        layoutVm.SelectedDevice = barsVm;
        layoutVm.CurrentStep = LayoutStep.ScreenAreas;
        layoutVm.ShowSelectionOnLight = false;
        UiHarness.Pump();

        var preview = ui.Window.GetVisualDescendants().OfType<ScreenPreview>().Single(p => p.Name == "PreviewControl");
        Assert.True(preview.AllowRegionSelection);
        Assert.True(preview.SelectGroupsTogether);
        Assert.False(new ScreenPreview().SelectGroupsTogether);
        Assert.True(preview.TryGetScreenRect(out _, out var content));
        Assert.Empty(layoutVm.SelectedSegments);

        // StepCaption and Step 3 helper hint reflect empty selection and ApplyDrawnRegionCommand cannot execute.
        Assert.Contains("first", layoutVm.StepCaption, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("first", layoutVm.ScreenDrawHint, StringComparison.OrdinalIgnoreCase);
        Assert.False(layoutVm.ApplyDrawnRegionCommand.CanExecute(RectN.Full));
        Assert.Contains(layoutVm.StepCaption, ui.VisibleTexts());
        Assert.Contains(layoutVm.ScreenDrawHint, ui.VisibleTexts());
        ui.Screenshot("step3-empty-selection-guidance");

        // Hovering empty screen keeps default cursor; hovering a segment zone shows Hand cursor.
        var zones = LayoutBuilder.ResolveVisualZones(barsVm.Model);
        Point At(RectN zone) => new(content.X + ((zone.X + (zone.W / 2)) * content.Width), content.Y + ((zone.Y + (zone.H / 2)) * content.Height));
        var emptyPt = preview.TranslatePoint(content.Center, ui.Window)!.Value;
        ui.Window.MouseMove(emptyPt);
        UiHarness.Pump();
        Assert.Null(preview.Cursor);

        var zonePt = preview.TranslatePoint(At(zones[2]!.Value), ui.Window)!.Value;
        ui.Window.MouseMove(zonePt);
        UiHarness.Pump();
        Assert.Equal("Hand", preview.Cursor?.ToString());

        // Spy on RegionCommittedCommand to verify empty-selection drag never executes it.
        var originalCommand = preview.RegionCommittedCommand;
        var commitCount = 0;
        var spy = new CommunityToolkit.Mvvm.Input.RelayCommand<RectN>(r =>
        {
            commitCount++;
            if (originalCommand?.CanExecute(r) == true)
            {
                originalCommand.Execute(r);
            }
        });
        preview.RegionCommittedCommand = spy;

        // Dragging across the screen while SelectedSegments is empty must not enter draw mode or commit a region.
        var startPt = new Point(content.X + (content.Width * 0.20), content.Y + (content.Height * 0.25));
        var endPt = new Point(content.X + (content.Width * 0.65), content.Y + (content.Height * 0.75));
        DragAcross(ui.Window, preview, startPt, endPt);
        Assert.Equal(0, commitCount);
        Assert.Empty(barsVm.Model.SegmentRegions);

        // Restore real command binding and click a segment to select it.
        preview.RegionCommittedCommand = originalCommand;
        ui.Window.MouseDown(zonePt, MouseButton.Left);
        UiHarness.Pump();
        ui.Window.MouseUp(zonePt, MouseButton.Left);
        UiHarness.Pump();

        Assert.Equal([2], layoutVm.SelectedSegments);
        Assert.True(layoutVm.ApplyDrawnRegionCommand.CanExecute(RectN.Full));
        Assert.Contains("amber", layoutVm.StepCaption, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Drag on the screen to draw a custom area for the selected segments.", layoutVm.ScreenDrawHint);

        // Hovering over the screen with a selection shows a non-null (Cross) cursor and dragging commits immediately.
        ui.Window.MouseMove(emptyPt);
        UiHarness.Pump();
        Assert.NotNull(preview.Cursor);

        DragAcross(ui.Window, preview, startPt, endPt);
        var committed = Assert.Single(barsVm.Model.SegmentRegions);
        Assert.Equal(2, committed.SegmentIndex);
        Assert.Equal(0.20, committed.Area.X, 2);
        Assert.Equal(0.25, committed.Area.Y, 2);
        Assert.Equal(0.45, committed.Area.W, 2);
        Assert.Equal(0.50, committed.Area.H, 2);
        ui.Screenshot("step3-selected-drawn-region");

        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Live_sync_pushes_calibrated_visual_colors_to_DeviceShapeView_and_ScreenPreview()
    {
        var bars = new DeviceConfig
        {
            Name = "Flow Pro",
            Sku = "H6054",
            Transport = TransportKind.Lan,
            Address = "LAN",
            SegmentCount = 4,
            RazerStartDelayMs = 0,
            Runs = LayoutBuilder.Perimeter(1, 1, 1, 1, StartCorner.BottomLeft, clockwise: true, depth: 0.1),
            Calibration = new SegmentCalibration
            {
                VisualToHardware = [3, 2, 1, 0],
            },
        };

        await using var ui = UiHarness.Create(new AppConfig
        {
            Capture = { Backend = CaptureBackendKind.TestEdges },
            Devices = [bars],
        });

        await ui.Main.StartSyncAsync();
        ui.ShowPage(AppPage.Layout);
        var layoutVm = ui.Main.LayoutPage;
        layoutVm.SelectedDevice = ui.Main.Devices[0];

        // Hardware receives reversed colors (visual[0]=Red -> hardware[3], visual[1]=Green -> hardware[2], etc.)
        Assert.True(await UiHarness.WaitUntilAsync(() =>
            ui.Light.RazerFrames.Any(f =>
                f.Length == 4 &&
                f[3].R > 150 && f[3].G < 110 &&
                f[2].G > 150 && f[2].R < 110 &&
                f[1].B > 150 && f[1].R < 110 &&
                f[0].R > 150 && f[0].G > 110), Timeout));

        // VisualColors on LayoutPage & PreviewLayer remain in visual order [Red, Green, Blue, Yellow]
        Assert.True(await UiHarness.WaitUntilAsync(() =>
            layoutVm.SelectedDeviceVisualColors is { Count: 4 } vc &&
            vc[0].R > 150 && vc[0].G < 110 &&
            vc[1].G > 150 && vc[1].R < 110, Timeout));

        var layer = Assert.Single(ui.Main.Preview.Layers!);
        Assert.NotNull(layer.Colors);
        Assert.True(layer.Colors![0].R > 150 && layer.Colors[0].G < 110);

        await ui.Main.StopSyncAsync();
        AssertNoBindingErrors(ui);
    }

    private static void ClickNode(Window window, DeviceShapeView shapeView, int visualIndex, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        shapeView.BringIntoView();
        UiHarness.Pump();
        var rect = shapeView.GetNodeRenderRect(visualIndex) ?? throw new InvalidOperationException($"Missing rect for node {visualIndex}");
        var local = rect.Center;
        var pt = shapeView.TranslatePoint(local, window) ?? throw new InvalidOperationException("Failed to translate point to window.");
        window.MouseDown(pt, MouseButton.Left, modifiers);
        UiHarness.Pump();
        window.MouseUp(pt, MouseButton.Left, modifiers);
        UiHarness.Pump();
    }

    private static void DragAcross(Window window, Control control, Point localStart, Point localEnd, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        control.BringIntoView();
        UiHarness.Pump();
        var p1 = control.TranslatePoint(localStart, window) ?? throw new InvalidOperationException("Failed to translate start point.");
        var p2 = control.TranslatePoint(localEnd, window) ?? throw new InvalidOperationException("Failed to translate end point.");
        window.MouseDown(p1, MouseButton.Left, modifiers);
        UiHarness.Pump();
        window.MouseMove(p2, modifiers);
        UiHarness.Pump();
        window.MouseUp(p2, MouseButton.Left, modifiers);
        UiHarness.Pump();
    }

    private static AppConfig MultiDeviceConfig()
    {
        var h6054 = new DeviceConfig
        {
            Name = "Flow Pro",
            Sku = "H6054",
            Transport = TransportKind.Lan,
            Address = "LAN",
            SegmentCount = 12,
            Runs =
            [
                new SegmentRun { Start = 0, Count = 6, Edge = EdgePreset.Left, Reverse = true },
                new SegmentRun { Start = 6, Count = 6, Edge = EdgePreset.Right, Reverse = true },
            ],
        };
        var h6199 = new DeviceConfig
        {
            Name = "DreamView T1",
            Sku = "H6199",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:01",
            SegmentCount = 15,
            Runs = LayoutBuilder.Perimeter(3, 5, 3, 4, StartCorner.BottomLeft, clockwise: true),
        };
        var h617c = new DeviceConfig
        {
            Name = "RGBIC Strip",
            Sku = "H617C",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:02",
            SegmentCount = 15,
            Runs = [LayoutBuilder.EdgeRun(EdgePreset.Bottom, 15)],
        };
        var h6022Ble = new DeviceConfig
        {
            Name = "Table Lamp BLE",
            Sku = "H6022",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:03",
        };
        ModelCatalog.ApplyDefaults(h6022Ble);
        h6022Ble.Runs = [LayoutBuilder.EdgeRun(EdgePreset.Left, h6022Ble.SegmentCount)];

        var h6022Lan = new DeviceConfig
        {
            Name = "Table Lamp LAN",
            Sku = "H6022",
            Transport = TransportKind.Lan,
            Address = "127.0.0.2",
        };
        ModelCatalog.ApplyDefaults(h6022Lan);
        h6022Lan.Runs = [LayoutBuilder.EdgeRun(EdgePreset.Right, h6022Lan.SegmentCount)];

        var h6008 = new DeviceConfig
        {
            Name = "Desk Bulb",
            Sku = "H6008",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:04",
        };
        ModelCatalog.ApplyDefaults(h6008);
        h6008.Runs = [LayoutBuilder.EdgeRun(EdgePreset.Center, 1)];

        return new AppConfig
        {
            Capture = { Backend = CaptureBackendKind.TestEdges },
            Devices = [h6054, h6199, h617c, h6022Ble, h6022Lan, h6008],
        };
    }

    private static void AssertDefaultCalibration(SegmentCalibration calibration)
    {
        Assert.Equal(DeviceOrientation.Default, calibration.Orientation);
        Assert.False(calibration.FlipHorizontal);
        Assert.False(calibration.FlipVertical);
        Assert.False(calibration.Reversed);
        Assert.Null(calibration.VisualToHardware);
    }

    private static void AssertNoBindingErrors(UiHarness ui) =>
        Assert.True(ui.BindingErrors.Count == 0, "Binding errors:\n" + string.Join("\n", ui.BindingErrors.Distinct()));
}
