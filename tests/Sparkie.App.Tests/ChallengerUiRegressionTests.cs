using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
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

public sealed class ChallengerUiRegressionTests
{

    [AvaloniaFact]
    public async Task StartingSegmentCalibration_WhileGuidedCalibrationIsActive_ClosesGuidedCalibration()
    {
        var device = new DeviceConfig
        {
            Name = "Flow Pro",
            Sku = "H6054",
            Transport = TransportKind.Lan,
            Address = "LAN",
            SegmentCount = 6,
            RazerStartDelayMs = 0,
            Runs = [LayoutBuilder.EdgeRun(EdgePreset.FullScreen, 6)],
        };

        await using var ui = UiHarness.Create(new AppConfig
        {
            Capture = { Backend = CaptureBackendKind.TestEdges },
            Devices = [device],
        });

        // Start Guided Colour Calibration on Lights page
        ui.ShowPage(AppPage.Lights);
        ui.Main.LightsPage.SelectedDevice = ui.Main.Devices[0];
        await ui.Main.LightsPage.StartCalibrationCommand.ExecuteAsync(null);
        Assert.True(ui.Main.LightsPage.IsCalibrating);
        Assert.NotNull(ui.Main.LightsPage.Calibration);

        // Navigate to Layout page and start Segment Calibration: Guided Calibration must close cleanly, not remain orphaned.
        ui.ShowPage(AppPage.Layout);
        ui.Main.LayoutPage.SelectedDevice = ui.Main.Devices[0];
        await ui.Main.LayoutPage.StartSegmentCalibrationCommand.ExecuteAsync(null);

        Assert.True(ui.Main.LayoutPage.IsSegmentCalibrationActive);
        Assert.False(ui.Main.LightsPage.IsCalibrating);
        Assert.Null(ui.Main.LightsPage.Calibration);
    }

    [AvaloniaFact]
    public async Task CancellingSegmentCalibration_WhileStoppingSync_DoesNotLeaveTestRunnerStuckLit()
    {
        var bars = new DeviceConfig
        {
            Name = "Flow Pro",
            Sku = "H6054",
            Transport = TransportKind.Lan,
            Address = "LAN",
            SegmentCount = 6,
            RazerStartDelayMs = 0,
            Runs = [LayoutBuilder.EdgeRun(EdgePreset.FullScreen, 6)],
        };

        await using var ui = UiHarness.Create(new AppConfig
        {
            Capture = { Backend = CaptureBackendKind.TestEdges },
            Devices = [bars],
        });

        await ui.Main.StartSyncAsync();
        Assert.True(ui.Main.IsSyncing);

        ui.ShowPage(AppPage.Layout);
        ui.Main.LayoutPage.SelectedDevice = ui.Main.Devices[0];
        UiHarness.Pump();

        // Start segment calibration while sync is running, then immediately cancel/leave page mid-StopSync.
        var startTask = ui.Main.LayoutPage.StartSegmentCalibrationCommand.ExecuteAsync(null);
        await ui.Main.LayoutPage.CancelSegmentCalibrationAsync();
        await startTask;
        UiHarness.Pump();

        Assert.False(ui.Main.LayoutPage.IsSegmentCalibrationActive);
        Assert.Null(ui.Host.Tests.Output);
        Assert.Null(ui.Main.TestingDevice);
    }

    [AvaloniaFact]
    public async Task SwitchingDevices_DuringSegmentCalibration_AllowsStartingCalibrationOnSecondDeviceCleanly()
    {
        var devA = new DeviceConfig
        {
            Name = "Flow Pro A",
            Sku = "H6054",
            Transport = TransportKind.Lan,
            Address = "LAN",
            SegmentCount = 6,
            RazerStartDelayMs = 0,
            Runs = [LayoutBuilder.EdgeRun(EdgePreset.FullScreen, 6)],
        };
        var devB = new DeviceConfig
        {
            Name = "Strip B",
            Sku = "H617C",
            Transport = TransportKind.Lan,
            Address = "LAN",
            SegmentCount = 6,
            RazerStartDelayMs = 0,
            Runs = [LayoutBuilder.EdgeRun(EdgePreset.FullScreen, 6)],
        };

        await using var ui = UiHarness.Create(new AppConfig
        {
            Capture = { Backend = CaptureBackendKind.TestEdges },
            Devices = [devA, devB],
        });

        ui.ShowPage(AppPage.Layout);
        var layoutVm = ui.Main.LayoutPage;
        layoutVm.SelectedDevice = ui.Main.Devices[0];
        await layoutVm.StartSegmentCalibrationCommand.ExecuteAsync(null);
        Assert.True(layoutVm.IsSegmentCalibrationActive);

        // Immediately switch to devB and start calibration on devB:
        // cancelling devA must not race and kill devB's calibration runner.
        layoutVm.SelectedDevice = ui.Main.Devices[1];
        await layoutVm.StartSegmentCalibrationCommand.ExecuteAsync(null);
        await Task.Delay(150);
        UiHarness.Pump();

        Assert.True(layoutVm.IsSegmentCalibrationActive);
        Assert.Equal(ui.Main.Devices[1], layoutVm.SegmentCalibration?.Device);
        Assert.NotNull(ui.Host.Tests.Output);
        Assert.Equal(devB.Id, ui.Host.Tests.DeviceId);

        await layoutVm.CancelSegmentCalibrationAsync();
    }

    [AvaloniaFact]
    public async Task SingleColorMultiZoneDevice_AssignRegionFromShape_UpdatesAllEffectiveSampling()
    {
        var bulb = new DeviceConfig
        {
            Name = "Multi-Run Bulb",
            Sku = "H6008",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:99",
            SegmentCount = 4,
            BleMode = BleStreamMode.SingleColorAlt,
            Runs = [LayoutBuilder.EdgeRun(EdgePreset.FullScreen, 4)],
        };

        await using var ui = UiHarness.Create(new AppConfig
        {
            Capture = { Backend = CaptureBackendKind.TestEdges },
            Devices = [bulb],
        });

        ui.ShowPage(AppPage.Layout);
        var layoutVm = ui.Main.LayoutPage;
        layoutVm.SelectedDevice = ui.Main.Devices[0];
        UiHarness.Pump();

        // SingleColorAlt exposes 1 visual node on DeviceShapeView
        Assert.Single(layoutVm.DeviceLayout!.Nodes);
        layoutVm.SelectedSegments = [0];
        layoutVm.ApplyRegionPresetCommand.Execute("LeftEdge");

        // All resolved zones for this 1-channel device must reflect LeftEdge (none left as FullScreen from Runs[1..3]).
        var zones = LayoutBuilder.ResolveVisualZones(ui.Main.Devices[0].Model);
        Assert.All(zones, z => Assert.Equal(new RectN(0, 0, 0.2, 1.0), z));
        Assert.Equal("The light's colour is the average of its area.", layoutVm.MappingSummary);
    }

    [AvaloniaFact]
    public async Task BleDeviceOver32Segments_UpdateSummary_Matches32ControllableNodes()
    {
        var ble40 = new DeviceConfig
        {
            Name = "Long BLE Strip",
            Sku = "H6022",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:88",
            SegmentCount = 40,
            BleMode = BleStreamMode.Segments,
            Runs = [LayoutBuilder.EdgeRun(EdgePreset.FullScreen, 32)],
        };

        await using var ui = UiHarness.Create(new AppConfig
        {
            Capture = { Backend = CaptureBackendKind.TestEdges },
            Devices = [ble40],
        });

        ui.ShowPage(AppPage.Layout);
        var layoutVm = ui.Main.LayoutPage;
        layoutVm.SelectedDevice = ui.Main.Devices[0];
        UiHarness.Pump();

        // DeviceShapeView renders 32 controllable nodes; UpdateSummary must agree that all 32 are placed without phantom 33..40 warning.
        Assert.Equal(32, layoutVm.DeviceLayout!.Nodes.Count);
        Assert.False(layoutVm.HasMappingWarning, layoutVm.MappingSummary);
        Assert.Equal("All 32 segments are placed.", layoutVm.MappingSummary);
    }

    [AvaloniaFact]
    public async Task ScreenPreview_And_DeviceShapeView_RenderDegenerateZonesAndExtremeCountsWithoutThrowing()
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

        // Include zero-width/height SegmentRegions
        floorLamp174.SegmentRegions.Add(new SegmentRegionMapping { SegmentIndex = 0, Area = new RectN(0.5, 0.5, 0, 0) });

        await using var ui = UiHarness.Create(new AppConfig
        {
            Capture = { Backend = CaptureBackendKind.TestEdges },
            Devices = [floorLamp174],
        });

        ui.ShowPage(AppPage.Layout);
        var layoutVm = ui.Main.LayoutPage;
        layoutVm.SelectedDevice = ui.Main.Devices[0];
        layoutVm.SelectedSegments = [0, 173];
        UiHarness.Pump();

        var shapeView = ui.Window.GetVisualDescendants().OfType<DeviceShapeView>().Single(v => v.Name == "ShapeView");
        var preview = ui.Window.GetVisualDescendants().OfType<ScreenPreview>().Single(p => p.Name == "PreviewControl");
        Assert.Equal(174, shapeView.Layout?.Nodes.Count);
        Assert.NotNull(preview.Layers);

        // Force a full Avalonia headless render pass
        using var frame = ui.Window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        Assert.Empty(ui.BindingErrors);
    }
}
