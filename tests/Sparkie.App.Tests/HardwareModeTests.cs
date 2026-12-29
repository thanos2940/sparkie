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
    public async Task Dragging_hardware_thresholds_while_syncing_debounces_engine_updates_skips_layer_rebuilds_and_preserves_ramp_cache()
    {
        var telemetry = new FakeHardwareTelemetryProvider(gpuTempSupported: true);
        telemetry.Publish(new HardwareTelemetrySnapshot(64, 55, 29, 44, 52, DateTimeOffset.UtcNow, "NVIDIA NVML"));

        var cfg = UiTests.DemoConfig();
        cfg.Devices[0].Room = "Desk";
        cfg.Devices[1].Room = "Desk";
        cfg.Devices[2].Room = "Wall";

        await using var ui = UiHarness.Create(cfg, telemetryProvider: telemetry);
        ui.ShowPage(AppPage.Ambient);
        var vm = ui.Main.AmbientPage;

        vm.IsHardwareMode = true;
        await vm.ToggleAmbientCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && vm.IsAmbientActive && ui.Host.Config.Lighting.Mode == LightingMode.HardwareMetric, Timeout));
        await Task.Delay(120, TestContext.Current.CancellationToken);
        UiHarness.Pump();

        string[] overrideProps =
        [
            nameof(AmbientPageViewModel.SelectedTargetHasOverride),
            nameof(AmbientPageViewModel.HasAnyOverrides),
            nameof(AmbientPageViewModel.ShowResetAllOverrides),
            nameof(AmbientPageViewModel.ResetAllOverridesText),
            nameof(AmbientPageViewModel.ShowAmbientAllButton),
            nameof(AmbientPageViewModel.AmbientAllConfirmationText),
        ];

        var vmProps = new List<string?>();
        vm.PropertyChanged += (_, e) => vmProps.Add(e.PropertyName);

        var deviceProps = new Dictionary<string, List<string?>>();
        foreach (var d in ui.Main.Devices)
        {
            var list = new List<string?>();
            deviceProps[d.Id] = list;
            d.PropertyChanged += (_, e) => list.Add(e.PropertyName);
        }

        // 1. All lights target: 0 synchronous engine updates, unchanged Preview.Layers, no override/device notifications, cached ramp untouched.
        var cachedStopsBefore = vm.HardwareRampStops;
        var layersBeforeAll = ui.Main.Preview.Layers;
        var engineUpdatesBeforeAll = ui.Host.Engine.ConfigUpdateCount;
        vmProps.Clear();
        foreach (var list in deviceProps.Values)
        {
            list.Clear();
        }

        for (var i = 0; i < 30; i++)
        {
            vm.HardwareLowThreshold = 25 + i;
        }

        for (var i = 0; i < 20; i++)
        {
            vm.HardwareHighThreshold = 80 + i;
        }

        Assert.Equal(engineUpdatesBeforeAll, ui.Host.Engine.ConfigUpdateCount);
        Assert.Same(layersBeforeAll, ui.Main.Preview.Layers);
        Assert.Same(cachedStopsBefore, vm.HardwareRampStops);
        Assert.Equal(54.0, vm.HardwareLowThreshold);
        Assert.Equal(99.0, vm.HardwareHighThreshold);
        Assert.Equal(54.0, ui.Host.Config.Lighting.HardwareMetric.LowThreshold, 4);
        Assert.Equal(99.0, ui.Host.Config.Lighting.HardwareMetric.HighThreshold, 4);
        Assert.True(ui.Main.HasPendingSave);
        Assert.Contains(nameof(AmbientPageViewModel.HardwareLowThreshold), vmProps);
        Assert.Contains(nameof(AmbientPageViewModel.HardwareHighThreshold), vmProps);
        Assert.All(overrideProps, prop => Assert.DoesNotContain(prop, vmProps));
        Assert.All(deviceProps.Values, list => Assert.Empty(list));

        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Host.Engine.ConfigUpdateCount > engineUpdatesBeforeAll, Timeout));
        Assert.Equal(engineUpdatesBeforeAll + 1, ui.Host.Engine.ConfigUpdateCount);

        // 2. Single-device target: first drag creates override and notifies once; subsequent ticks stay silent on override/device props.
        var singleDevice = ui.Main.Devices[2];
        vm.SelectedTarget = vm.Targets.Single(t => ReferenceEquals(t.Device, singleDevice));
        UiHarness.Pump();

        var engineUpdatesBeforeDevice = ui.Host.Engine.ConfigUpdateCount;
        var layersBeforeDevice = ui.Main.Preview.Layers;
        vmProps.Clear();
        foreach (var list in deviceProps.Values)
        {
            list.Clear();
        }

        vm.HardwareLowThreshold = 35;
        Assert.Equal(engineUpdatesBeforeDevice, ui.Host.Engine.ConfigUpdateCount);
        Assert.Same(layersBeforeDevice, ui.Main.Preview.Layers);
        Assert.Contains(nameof(AmbientPageViewModel.SelectedTargetHasOverride), vmProps);
        Assert.NotEmpty(deviceProps[singleDevice.Id]);

        vmProps.Clear();
        foreach (var list in deviceProps.Values)
        {
            list.Clear();
        }

        for (var i = 1; i <= 15; i++)
        {
            vm.HardwareLowThreshold = 35 + i;
        }

        Assert.Equal(engineUpdatesBeforeDevice, ui.Host.Engine.ConfigUpdateCount);
        Assert.Same(layersBeforeDevice, ui.Main.Preview.Layers);
        Assert.All(overrideProps, prop => Assert.DoesNotContain(prop, vmProps));
        Assert.All(deviceProps.Values, list => Assert.Empty(list));

        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Host.Engine.ConfigUpdateCount > engineUpdatesBeforeDevice, Timeout));
        Assert.Equal(engineUpdatesBeforeDevice + 1, ui.Host.Engine.ConfigUpdateCount);
        Assert.Equal(50.0, ui.Host.Config.Devices[2].LightingOverride!.HardwareMetric.LowThreshold, 4);

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Dragging_hardware_ramp_stop_debounces_engine_updates_and_caches_normalized_stops()
    {
        var telemetry = new FakeHardwareTelemetryProvider(gpuTempSupported: true);
        telemetry.Publish(new HardwareTelemetrySnapshot(64, 55, 29, 44, 52, DateTimeOffset.UtcNow, "NVIDIA NVML"));

        await using var ui = UiHarness.Create(UiTests.DemoConfig(), telemetryProvider: telemetry);
        ui.ShowPage(AppPage.Ambient);
        var vm = ui.Main.AmbientPage;

        vm.IsHardwareMode = true;
        await vm.ToggleAmbientCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && vm.IsAmbientActive && ui.Host.Config.Lighting.Mode == LightingMode.HardwareMetric, Timeout));
        await Task.Delay(120, TestContext.Current.CancellationToken);
        UiHarness.Pump();

        // Repeated reads without mutation return the exact same cached list instance.
        var initialStops = vm.HardwareRampStops;
        Assert.Same(initialStops, vm.HardwareRampStops);

        var rampStopNotifications = 0;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AmbientPageViewModel.HardwareRampStops))
            {
                rampStopNotifications++;
            }
        };

        var layersBefore = ui.Main.Preview.Layers;
        var engineUpdatesBefore = ui.Host.Engine.ConfigUpdateCount;

        var stopIndex = 1;
        for (var i = 1; i <= 50; i++)
        {
            stopIndex = vm.MoveHardwareRampStop(stopIndex, 0.15 + (i * 0.014));
        }

        Assert.Equal(engineUpdatesBefore, ui.Host.Engine.ConfigUpdateCount);
        Assert.Same(layersBefore, ui.Main.Preview.Layers);
        Assert.Equal(50, rampStopNotifications);
        Assert.Equal(0.85, vm.HardwareRampStops[stopIndex].Position, 2);
        Assert.True(ui.Main.HasPendingSave);

        // Cache returns the same instance on repeated reads after drag.
        var afterDragStops = vm.HardwareRampStops;
        Assert.NotSame(initialStops, afterDragStops);
        Assert.Same(afterDragStops, vm.HardwareRampStops);

        // Debounce timer flushes once with the final ramp.
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Host.Engine.ConfigUpdateCount > engineUpdatesBefore, Timeout));
        Assert.Equal(engineUpdatesBefore + 1, ui.Host.Engine.ConfigUpdateCount);

        // Discrete preset selection still applies immediately.
        var engineUpdatesBeforePreset = ui.Host.Engine.ConfigUpdateCount;
        vm.HardwareRampPresets[1].SelectCommand.Execute(null);
        Assert.Equal(engineUpdatesBeforePreset + 1, ui.Host.Engine.ConfigUpdateCount);
        var presetStops = vm.HardwareRampStops;
        Assert.NotSame(afterDragStops, presetStops);
        Assert.Same(presetStops, vm.HardwareRampStops);

        // Cache invalidates on target switch.
        var deviceTarget = vm.Targets.First(t => t.Device is not null);
        vm.SelectedTarget = deviceTarget;
        UiHarness.Pump();
        var deviceStops = vm.HardwareRampStops;
        Assert.NotSame(presetStops, deviceStops);
        Assert.Same(deviceStops, vm.HardwareRampStops);

        // Cache invalidates on config reload.
        vm.ReloadFromConfig();
        UiHarness.Pump();
        var reloadedStops = vm.HardwareRampStops;
        Assert.NotSame(deviceStops, reloadedStops);
        Assert.Same(reloadedStops, vm.HardwareRampStops);

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Dragging_hardware_controls_from_another_mode_activates_hardware_mode_immediately()
    {
        var telemetry = new FakeHardwareTelemetryProvider(gpuTempSupported: true);
        telemetry.Publish(new HardwareTelemetrySnapshot(64, 55, 29, 44, 52, DateTimeOffset.UtcNow, "NVIDIA NVML"));

        await using var ui = UiHarness.Create(UiTests.DemoConfig(), telemetryProvider: telemetry);
        ui.ShowPage(AppPage.Ambient);
        var vm = ui.Main.AmbientPage;

        vm.ColorSwatches[0].SelectCommand.Execute(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && ui.Host.Config.Lighting.Mode == LightingMode.SolidColor, Timeout));

        // Dragging a threshold while in SolidColor activates HardwareMetric immediately.
        vm.HardwareLowThreshold = 35;
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Host.Config.Lighting.Mode == LightingMode.HardwareMetric && vm.IsHardwareMode, Timeout));

        // Switch back to SolidColor, then drag a ramp stop.
        vm.ColorSwatches[1].SelectCommand.Execute(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Host.Config.Lighting.Mode == LightingMode.SolidColor, Timeout));

        vm.MoveHardwareRampStop(1, 0.5);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Host.Config.Lighting.Mode == LightingMode.HardwareMetric && vm.IsHardwareMode, Timeout));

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
