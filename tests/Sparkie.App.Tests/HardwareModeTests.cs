using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Sparkie.App.ViewModels;
using Sparkie.Core.Lighting;
using Sparkie.Core.Telemetry;
using Xunit;

namespace Sparkie.App.Tests;

public sealed class HardwareModeTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [AvaloniaFact]
    public async Task HardwareMode_DisplaysLiveReadout_UpdatesControls_AndCapturesScreenshot()
    {
        var telemetry = new FakeHardwareTelemetryProvider(gpuTempSupported: true);
        telemetry.Publish(new HardwareTelemetrySnapshot(
            GpuTemperatureC: 68.0,
            GpuLoadPercent: 72.0,
            CpuLoadPercent: 34.0,
            VramUsagePercent: 64.0,
            RamUsagePercent: 51.0,
            TimestampUtc: DateTimeOffset.UtcNow,
            GpuTemperatureSource: "NVIDIA NVML"));

        await using var ui = UiHarness.Create(UiTests.DemoConfig(), telemetryProvider: telemetry);
        ui.ShowPage(AppPage.Ambient);

        var vm = ui.Main.AmbientPage;
        vm.IsHardwareMode = true;
        await vm.ToggleAmbientCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && vm.IsAmbientActive, Timeout));
        Assert.Equal(LightingMode.HardwareMetric, ui.Host.Config.Lighting.Mode);
        Assert.True(vm.IsHardwareMode);
        Assert.Equal("68°C", vm.HardwareLiveValueText);
        Assert.Equal("GPU Temperature", vm.HardwareMetricDisplayName);
        Assert.False(vm.HasHardwareUnavailableNote);
        Assert.Equal(5, vm.HardwareMetrics.Count);
        Assert.All(vm.HardwareMetrics, m => Assert.True(m.IsAvailable));

        // Switch to Level gauge for visual verification matching the approved mockup.
        vm.IsHardwareLevelGauge = true;
        vm.HardwareCriticalPulse = true;
        UiHarness.Pump();
        Assert.Equal(HardwareDisplayStyle.LevelGauge, ui.Host.Config.Lighting.HardwareMetric.DisplayStyle);
        Assert.True(ui.Host.Config.Lighting.HardwareMetric.CriticalPulse);

        ui.Screenshot("ambient-hardware");

        // Toggle back to Whole light.
        vm.IsHardwareWholeLight = true;
        UiHarness.Pump();
        Assert.Equal(HardwareDisplayStyle.WholeLight, ui.Host.Config.Lighting.HardwareMetric.DisplayStyle);

        // Apply Coolant and Stealth presets.
        vm.HardwareRampPresets[1].SelectCommand.Execute(null); // Coolant
        UiHarness.Pump();
        Assert.Equal(HardwareMetricRenderer.RampPresets[1].Stops[0].Color, ui.Host.Config.Lighting.HardwareMetric.ColorRamp[0].Color);

        vm.HardwareRampPresets[2].SelectCommand.Execute(null); // Stealth
        UiHarness.Pump();
        Assert.Equal(HardwareMetricRenderer.RampPresets[2].Stops[0].Color, ui.Host.Config.Lighting.HardwareMetric.ColorRamp[0].Color);

        // Threshold sliders clamp Low < High.
        vm.HardwareLowThreshold = 80;
        vm.HardwareHighThreshold = 82;
        UiHarness.Pump();
        Assert.True(ui.Host.Config.Lighting.HardwareMetric.HighThreshold > ui.Host.Config.Lighting.HardwareMetric.LowThreshold);

        // Switch sensor to CPU Load and verify live readout updates.
        vm.HardwareMetrics.Single(m => m.Metric == HardwareMetricKind.CpuLoad).SelectCommand.Execute(null);
        UiHarness.Pump();
        Assert.Equal(HardwareMetricKind.CpuLoad, ui.Host.Config.Lighting.HardwareMetric.Metric);
        Assert.Equal("34%", vm.HardwareLiveValueText);

        // Live telemetry push updates readout.
        telemetry.Publish(new HardwareTelemetrySnapshot(71, 80, 58, 66, 54, DateTimeOffset.UtcNow, "NVIDIA NVML"));
        Assert.True(await UiHarness.WaitUntilAsync(() => vm.HardwareLiveValueText == "58%", Timeout));

        // Verify visible UI text and zero binding errors.
        var texts = ui.VisibleTexts().ToList();
        Assert.Contains("Hardware", texts);
        Assert.Contains("Whole light", texts);
        Assert.Contains("Level gauge", texts);
        Assert.Contains("Metric colour ramp", texts);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task HardwareMode_UnavailableGpuTemp_DisablesPill_ShowsNote_AndAutoFallsBackToCpuLoad()
    {
        var telemetry = new FakeHardwareTelemetryProvider(
            gpuTempSupported: false,
            gpuTempUnavailableReason: "GPU temperature requires an NVIDIA or AMD GPU driver.");
        telemetry.Publish(new HardwareTelemetrySnapshot(
            GpuTemperatureC: null,
            GpuLoadPercent: 41.0,
            CpuLoadPercent: 27.0,
            VramUsagePercent: 38.0,
            RamUsagePercent: 49.0,
            TimestampUtc: DateTimeOffset.UtcNow));

        await using var ui = UiHarness.Create(UiTests.DemoConfig(), telemetryProvider: telemetry);
        ui.ShowPage(AppPage.Ambient);

        var vm = ui.Main.AmbientPage;
        vm.IsHardwareMode = true;
        UiHarness.Pump();

        Assert.Equal(HardwareMetricKind.CpuLoad, ui.Host.Config.Lighting.HardwareMetric.Metric);
        Assert.Equal("27%", vm.HardwareLiveValueText);
        Assert.True(vm.HasHardwareUnavailableNote);
        Assert.Contains("NVIDIA or AMD", vm.HardwareUnavailableNote);

        var gpuTempOption = vm.HardwareMetrics.Single(m => m.Metric == HardwareMetricKind.GpuTemperature);
        Assert.False(gpuTempOption.IsAvailable);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task HardwareMode_PerDeviceOverride_RespectsApplyToSelection()
    {
        var telemetry = new FakeHardwareTelemetryProvider(gpuTempSupported: true);
        telemetry.Publish(new HardwareTelemetrySnapshot(62, 55, 29, 44, 52, DateTimeOffset.UtcNow, "NVIDIA NVML"));

        await using var ui = UiHarness.Create(UiTests.DemoConfig(), telemetryProvider: telemetry);
        ui.ShowPage(AppPage.Ambient);

        var vm = ui.Main.AmbientPage;
        // Start global solid colour.
        vm.ColorSwatches[0].SelectCommand.Execute(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing, Timeout));
        Assert.Equal(LightingMode.SolidColor, ui.Host.Config.Lighting.Mode);

        // Select a single light in "Apply to" and switch it to Hardware mode.
        var deviceTarget = vm.Targets.First(t => t.Device is not null);
        vm.SelectedTarget = deviceTarget;
        UiHarness.Pump();

        vm.IsHardwareMode = true;
        UiHarness.Pump();

        var deviceCfg = ui.Host.Config.Devices.Single(d => d.Id == deviceTarget.Device!.Id);
        Assert.NotNull(deviceCfg.LightingOverride);
        Assert.Equal(LightingMode.HardwareMetric, deviceCfg.LightingOverride.Mode);
        Assert.Equal(LightingMode.SolidColor, ui.Host.Config.Lighting.Mode);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task HardwareMode_RampEditor_SupportsAddMoveRemove_AndClampsStopBounds()
    {
        var telemetry = new FakeHardwareTelemetryProvider(gpuTempSupported: true);
        telemetry.Publish(new HardwareTelemetrySnapshot(64, 50, 30, 40, 45, DateTimeOffset.UtcNow, "NVIDIA NVML"));

        await using var ui = UiHarness.Create(UiTests.DemoConfig(), telemetryProvider: telemetry);
        ui.ShowPage(AppPage.Ambient);

        var vm = ui.Main.AmbientPage;
        vm.IsHardwareMode = true;
        UiHarness.Pump();

        var addBtn = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "AddHardwareRampStopButton");
        var removeBtn = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "RemoveHardwareRampStopButton");
        var instructionText = ui.Window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "HardwareRampInstructionText");

        Assert.True(instructionText.IsEffectivelyVisible);
        Assert.Equal("Click bar to add stop, drag handles to blend", instructionText.Text);
        Assert.True(addBtn.IsEffectivelyVisible);
        Assert.True(removeBtn.IsEffectivelyVisible);

        var initialCount = vm.HardwareRampStops.Count;
        Assert.True(vm.CanAddHardwareRampStop);
        Assert.True(vm.CanRemoveHardwareRampStop);

        // Add stops up to MaxGradientStops (8) and verify + Add stop disables at 8.
        while (vm.HardwareRampStops.Count < LightingSettings.MaxGradientStops)
        {
            Assert.True(vm.AddHardwareRampStopCommand.CanExecute(null));
            vm.AddHardwareRampStopCommand.Execute(null);
            UiHarness.Pump();
        }

        Assert.Equal(LightingSettings.MaxGradientStops, vm.HardwareRampStops.Count);
        Assert.False(vm.CanAddHardwareRampStop);
        Assert.False(vm.AddHardwareRampStopCommand.CanExecute(null));
        Assert.False(addBtn.IsEnabled);

        // Move a middle stop across neighbours and verify sorted position and selected index update.
        var movedIdx = vm.MoveHardwareRampStop(1, 0.92);
        UiHarness.Pump();
        Assert.Equal(movedIdx, vm.SelectedHardwareRampStopIndex);
        Assert.Equal(0.92, vm.HardwareRampStops[movedIdx].Position, 2);
        for (var i = 0; i < vm.HardwareRampStops.Count - 1; i++)
        {
            Assert.True(vm.HardwareRampStops[i].Position <= vm.HardwareRampStops[i + 1].Position);
        }

        // Remove stops down to MinGradientStops (2) and verify Remove stop disables at 2.
        while (vm.HardwareRampStops.Count > LightingSettings.MinGradientStops)
        {
            Assert.True(vm.RemoveSelectedHardwareRampStopCommand.CanExecute(null));
            vm.RemoveSelectedHardwareRampStopCommand.Execute(null);
            UiHarness.Pump();
        }

        Assert.Equal(LightingSettings.MinGradientStops, vm.HardwareRampStops.Count);
        Assert.False(vm.CanRemoveHardwareRampStop);
        Assert.False(vm.RemoveSelectedHardwareRampStopCommand.CanExecute(null));
        Assert.False(removeBtn.IsEnabled);
        Assert.True(vm.CanAddHardwareRampStop);
        Assert.True(addBtn.IsEnabled);

        // Adding a stop from 2 stops inserts into the midpoint of the largest gap.
        var s0 = vm.HardwareRampStops[0].Position;
        var s1 = vm.HardwareRampStops[1].Position;
        var expectedPos = s0 >= (s1 - s0) && s0 >= (1.0 - s1)
            ? s0 * 0.5
            : (s1 - s0) >= (1.0 - s1)
                ? (s0 + s1) * 0.5
                : s1 + ((1.0 - s1) * 0.5);
        vm.AddHardwareRampStopCommand.Execute(null);
        UiHarness.Pump();
        Assert.Equal(3, vm.HardwareRampStops.Count);
        Assert.Equal(expectedPos, vm.HardwareRampStops[vm.SelectedHardwareRampStopIndex].Position, 2);
        Assert.True(initialCount >= LightingSettings.MinGradientStops);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task HardwareMode_RampEditor_HueSaturationAndHexValidation_UpdateSelectedStop()
    {
        var telemetry = new FakeHardwareTelemetryProvider(gpuTempSupported: true);
        telemetry.Publish(new HardwareTelemetrySnapshot(64, 50, 30, 40, 45, DateTimeOffset.UtcNow, "NVIDIA NVML"));

        await using var ui = UiHarness.Create(UiTests.DemoConfig(), telemetryProvider: telemetry);
        ui.ShowPage(AppPage.Ambient);

        var vm = ui.Main.AmbientPage;
        vm.IsHardwareMode = true;
        UiHarness.Pump();

        var errorText = ui.Window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "HardwareStopHexErrorText");
        var hueSlider = ui.Window.GetVisualDescendants().OfType<Slider>().Single(s => s.Name == "HardwareStopHueSlider");
        var satSlider = ui.Window.GetVisualDescendants().OfType<Slider>().Single(s => s.Name == "HardwareStopSaturationSlider");

        Assert.True(hueSlider.IsEffectivelyVisible);
        Assert.True(satSlider.IsEffectivelyVisible);
        Assert.False(errorText.IsVisible);

        vm.SelectHardwareRampStop(1);
        UiHarness.Pump();

        // Adjusting Hue and Saturation updates selected stop, swatch, and hex input in real time.
        vm.HardwareStopHue = 120;
        vm.HardwareStopSaturationPercent = 100;
        UiHarness.Pump();

        Assert.Equal("#00FF00", vm.HardwareStopHexColor);
        Assert.Equal(new Sparkie.Core.Color.Rgb(0, 255, 0), vm.HardwareRampStops[1].Color);
        Assert.False(vm.IsHardwareStopHexInvalid);
        Assert.False(errorText.IsVisible);

        // Typing invalid hex displays inline error hint.
        vm.HardwareStopHexColor = "#ZZZZZZ";
        UiHarness.Pump();
        Assert.True(vm.IsHardwareStopHexInvalid);
        Assert.Equal("Invalid hex — use #RRGGBB", vm.HardwareStopHexHint);
        Assert.True(errorText.IsVisible);
        Assert.Equal("Invalid hex — use #RRGGBB", errorText.Text);
        Assert.Contains("error", errorText.Classes);

        // Typing a valid hex updates stop colour, Hue/Saturation, and clears error hint.
        vm.HardwareStopHexColor = "#ff9b3d";
        UiHarness.Pump();
        Assert.False(vm.IsHardwareStopHexInvalid);
        Assert.False(errorText.IsVisible);
        Assert.Equal(new Sparkie.Core.Color.Rgb(0xFF, 0x9B, 0x3D), vm.HardwareRampStops[1].Color);
        Assert.InRange(vm.HardwareStopHue, 25, 35);
        Assert.InRange(vm.HardwareStopSaturationPercent, 70, 80);

        // Commit canonicalizes lowercase hex to uppercase.
        vm.CommitOrRevertHardwareStopHex();
        Assert.Equal("#FF9B3D", vm.HardwareStopHexColor);

        // Invalid hex reverts on commit/blur.
        vm.HardwareStopHexColor = "bad";
        Assert.True(vm.IsHardwareStopHexInvalid);
        vm.CommitOrRevertHardwareStopHex();
        Assert.False(vm.IsHardwareStopHexInvalid);
        Assert.Equal("#FF9B3D", vm.HardwareStopHexColor);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task HardwareMode_EmptyOrInactiveRoomTarget_HidesEffectiveBrightnessText()
    {
        var telemetry = new FakeHardwareTelemetryProvider(gpuTempSupported: true);
        telemetry.Publish(new HardwareTelemetrySnapshot(64, 50, 30, 40, 45, DateTimeOffset.UtcNow, "NVIDIA NVML"));

        var cfg = UiTests.DemoConfig();
        cfg.Devices[0].Room = "Office";
        cfg.Devices[0].Enabled = false;
        cfg.Devices[1].Room = "Living Room";
        cfg.Devices[1].Enabled = true;

        await using var ui = UiHarness.Create(cfg, telemetryProvider: telemetry);
        ui.ShowPage(AppPage.Ambient);

        var vm = ui.Main.AmbientPage;
        vm.IsHardwareMode = true;
        UiHarness.Pump();

        // Select the room with only an inactive/disabled device.
        var inactiveRoomTarget = vm.Targets.Single(t => t.IsRoom && t.RoomName == "Office");
        vm.SelectedTarget = inactiveRoomTarget;
        UiHarness.Pump();

        var effectiveText = ui.Window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "HardwareEffectiveBrightnessText");
        Assert.False(vm.HasEffectiveBrightnessText);
        Assert.False(effectiveText.IsVisible);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task HardwareMode_DraggingThresholdsAndRampStops_WhileSyncing_DebouncesEngineUpdatesAndSkipsLayerRebuilds()
    {
        var telemetry = new FakeHardwareTelemetryProvider(gpuTempSupported: true);
        telemetry.Publish(new HardwareTelemetrySnapshot(64, 50, 30, 40, 45, DateTimeOffset.UtcNow, "NVIDIA NVML"));

        await using var ui = UiHarness.Create(UiTests.DemoConfig(), telemetryProvider: telemetry);
        ui.ShowPage(AppPage.Ambient);

        var vm = ui.Main.AmbientPage;
        vm.IsHardwareMode = true;
        await vm.ToggleAmbientCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && vm.IsAmbientActive && ui.Host.Config.Lighting.Mode == LightingMode.HardwareMetric, Timeout));
        await Task.Delay(120);
        UiHarness.Pump();

        var layersBefore = ui.Main.Preview.Layers;
        var engineUpdatesBefore = ui.Host.Engine.ConfigUpdateCount;

        // Drag low threshold, high threshold, ramp stop handle, and stop Hue rapidly.
        for (var i = 0; i < 20; i++)
        {
            vm.HardwareLowThreshold = 25 + i;
        }

        for (var i = 0; i < 20; i++)
        {
            vm.HardwareHighThreshold = 70 + i;
        }

        var stopIndex = 1;
        for (var i = 1; i <= 20; i++)
        {
            stopIndex = vm.MoveHardwareRampStop(stopIndex, 0.20 + (i * 0.025));
        }

        for (var i = 1; i <= 20; i++)
        {
            vm.HardwareStopHue = i * 12.0;
        }

        // No synchronous engine pushes or preview layer rebuilds during the drags.
        Assert.Equal(engineUpdatesBefore, ui.Host.Engine.ConfigUpdateCount);
        Assert.Same(layersBefore, ui.Main.Preview.Layers);
        Assert.Equal(44, vm.HardwareLowThreshold);
        Assert.Equal(89, vm.HardwareHighThreshold);
        Assert.Equal(0.70, vm.HardwareRampStops[stopIndex].Position, 2);
        Assert.True(ui.Main.HasPendingSave);

        // Once the debounce timer fires, a single coalesced engine update is pushed.
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Host.Engine.ConfigUpdateCount > engineUpdatesBefore, Timeout));
        Assert.Equal(engineUpdatesBefore + 1, ui.Host.Engine.ConfigUpdateCount);

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }

    private sealed class FakeHardwareTelemetryProvider(
        bool gpuTempSupported,
        string? gpuTempUnavailableReason = null) : IHardwareTelemetryProvider
    {
        private volatile HardwareTelemetrySnapshot _current = HardwareTelemetrySnapshot.Unavailable;

        public HardwareTelemetrySnapshot Current => _current;

        public event Action<HardwareTelemetrySnapshot>? Updated;

        public bool IsMetricSupported(HardwareMetricKind metric) =>
            metric != HardwareMetricKind.GpuTemperature || gpuTempSupported;

        public string? GetUnavailableReason(HardwareMetricKind metric) =>
            metric == HardwareMetricKind.GpuTemperature && !gpuTempSupported
                ? gpuTempUnavailableReason ?? "GPU temperature unavailable."
                : null;

        public void Publish(HardwareTelemetrySnapshot snapshot)
        {
            _current = snapshot;
            Updated?.Invoke(snapshot);
        }

        public void Dispose()
        {
        }
    }
}
