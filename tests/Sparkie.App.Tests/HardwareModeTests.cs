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
    public async Task HardwareMode_InactiveWindowPageOrTab_SkipsTelemetryUpdates_AndRefreshesOnReentry()
    {
        var telemetry = new FakeHardwareTelemetryProvider(gpuTempSupported: true);
        telemetry.Publish(new HardwareTelemetrySnapshot(60, 50, 25, 40, 45, DateTimeOffset.UtcNow, "NVIDIA NVML"));

        await using var ui = UiHarness.Create(UiTests.DemoConfig(), telemetryProvider: telemetry);
        var vm = ui.Main.AmbientPage;

        // Starts on AppPage.Sync: telemetry UI updates must be unsubscribed.
        Assert.Equal(AppPage.Sync, ui.Main.CurrentPage);
        Assert.Equal(0, telemetry.SubscriberCount);

        var vmChanged = 0;
        var pillChanged = 0;
        vm.PropertyChanged += (_, _) => vmChanged++;
        foreach (var pill in vm.HardwareMetrics)
        {
            pill.PropertyChanged += (_, _) => pillChanged++;
        }

        // Publishing on AppPage.Sync (UI thread and background thread) must not fire PropertyChanged or dispatch updates.
        telemetry.Publish(new HardwareTelemetrySnapshot(65, 55, 30, 42, 48, DateTimeOffset.UtcNow, "NVIDIA NVML"));
        await Task.Run(() => telemetry.Publish(new HardwareTelemetrySnapshot(67, 58, 32, 43, 49, DateTimeOffset.UtcNow, "NVIDIA NVML")), TestContext.Current.CancellationToken);
        UiHarness.Pump();
        Assert.Equal(0, vmChanged);
        Assert.Equal(0, pillChanged);
        Assert.Equal(0, telemetry.SubscriberCount);

        // Switching to Ambient Solid tab keeps telemetry unsubscribed.
        ui.ShowPage(AppPage.Ambient);
        Assert.False(vm.IsHardwareMode);
        Assert.Equal(0, telemetry.SubscriberCount);
        vmChanged = 0;
        pillChanged = 0;
        telemetry.Publish(new HardwareTelemetrySnapshot(70, 62, 35, 45, 50, DateTimeOffset.UtcNow, "NVIDIA NVML"));
        await Task.Run(() => telemetry.Publish(new HardwareTelemetrySnapshot(72, 64, 37, 46, 51, DateTimeOffset.UtcNow, "NVIDIA NVML")), TestContext.Current.CancellationToken);
        UiHarness.Pump();
        Assert.Equal(0, vmChanged);
        Assert.Equal(0, pillChanged);
        Assert.Equal(0, telemetry.SubscriberCount);

        // Activating Hardware tab subscribes and immediately reflects Telemetry.Current.
        vm.IsHardwareMode = true;
        UiHarness.Pump();
        Assert.Equal(1, telemetry.SubscriberCount);
        Assert.Equal("72°C", vm.HardwareLiveValueText);

        // Hiding the window unsubscribes and ignores new telemetry until visible again.
        ui.Main.IsWindowVisible = false;
        UiHarness.Pump();
        Assert.Equal(0, telemetry.SubscriberCount);
        vmChanged = 0;
        pillChanged = 0;
        telemetry.Publish(new HardwareTelemetrySnapshot(83, 79, 55, 61, 58, DateTimeOffset.UtcNow, "NVIDIA NVML"));
        await Task.Run(() => telemetry.Publish(new HardwareTelemetrySnapshot(84, 80, 56, 62, 59, DateTimeOffset.UtcNow, "NVIDIA NVML")), TestContext.Current.CancellationToken);
        UiHarness.Pump();
        Assert.Equal(0, vmChanged);
        Assert.Equal(0, pillChanged);
        Assert.Equal("72°C", vm.HardwareLiveValueText);

        // Restoring window visibility immediately applies the latest Telemetry.Current reading.
        ui.Main.IsWindowVisible = true;
        UiHarness.Pump();
        Assert.Equal(1, telemetry.SubscriberCount);
        Assert.Equal("84°C", vm.HardwareLiveValueText);

        // Leaving to AppPage.Sync unsubscribes; returning to AppPage.Ambient immediately catches up.
        ui.ShowPage(AppPage.Sync);
        Assert.Equal(0, telemetry.SubscriberCount);
        vmChanged = 0;
        pillChanged = 0;
        telemetry.Publish(new HardwareTelemetrySnapshot(91, 88, 70, 74, 65, DateTimeOffset.UtcNow, "NVIDIA NVML"));
        UiHarness.Pump();
        Assert.Equal(0, vmChanged);
        Assert.Equal(0, pillChanged);

        ui.ShowPage(AppPage.Ambient);
        Assert.Equal(1, telemetry.SubscriberCount);
        Assert.Equal("91°C", vm.HardwareLiveValueText);

        // Disposing while inactive must be safe and idempotent.
        ui.ShowPage(AppPage.Sync);
        Assert.Equal(0, telemetry.SubscriberCount);
        vm.Dispose();
        vm.Dispose();
        Assert.Equal(0, telemetry.SubscriberCount);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task HardwareMode_IdenticalSnapshotWhileActive_RaisesZeroPropertyChangedEvents()
    {
        var telemetry = new FakeHardwareTelemetryProvider(gpuTempSupported: true);
        telemetry.Publish(new HardwareTelemetrySnapshot(68, 72, 34, 64, 51, DateTimeOffset.UtcNow, "NVIDIA NVML"));

        await using var ui = UiHarness.Create(UiTests.DemoConfig(), telemetryProvider: telemetry);
        ui.ShowPage(AppPage.Ambient);
        var vm = ui.Main.AmbientPage;
        vm.IsHardwareMode = true;
        UiHarness.Pump();

        Assert.Equal("68°C", vm.HardwareLiveValueText);
        Assert.Equal(1, telemetry.SubscriberCount);

        var vmChangedProps = new List<string?>();
        var pillChangedProps = new List<string?>();
        vm.PropertyChanged += (_, e) => vmChangedProps.Add(e.PropertyName);
        foreach (var pill in vm.HardwareMetrics)
        {
            pill.PropertyChanged += (_, e) => pillChangedProps.Add(e.PropertyName);
        }

        // Publishing an identical reading must raise zero PropertyChanged events.
        telemetry.Publish(new HardwareTelemetrySnapshot(68, 72, 34, 64, 51, DateTimeOffset.UtcNow.AddSeconds(1), "NVIDIA NVML"));
        UiHarness.Pump();
        Assert.Empty(vmChangedProps);
        Assert.Empty(pillChangedProps);

        // Publishing a changed GPU temperature only notifies the properties that actually changed.
        telemetry.Publish(new HardwareTelemetrySnapshot(76, 72, 34, 64, 51, DateTimeOffset.UtcNow.AddSeconds(2), "NVIDIA NVML"));
        UiHarness.Pump();
        Assert.Equal("76°C", vm.HardwareLiveValueText);
        Assert.Contains(nameof(AmbientPageViewModel.HardwareLiveValueText), vmChangedProps);
        Assert.DoesNotContain(nameof(AmbientPageViewModel.IsHardwareSensorLive), vmChangedProps);
        Assert.DoesNotContain(nameof(AmbientPageViewModel.HardwareLiveStatusText), vmChangedProps);
        Assert.DoesNotContain(nameof(AmbientPageViewModel.HasHardwareUnavailableNote), vmChangedProps);
        Assert.DoesNotContain(nameof(AmbientPageViewModel.HardwareUnavailableNote), vmChangedProps);
        Assert.Empty(pillChangedProps);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task HardwareMode_OffTabTelemetryTicks_AllocateZeroBytesPerTick()
    {
        var telemetry = new FakeHardwareTelemetryProvider(gpuTempSupported: true);
        var snapA = new HardwareTelemetrySnapshot(64, 52, 28, 41, 47, DateTimeOffset.UtcNow, "NVIDIA NVML");
        var snapB = new HardwareTelemetrySnapshot(69, 61, 37, 48, 53, DateTimeOffset.UtcNow.AddSeconds(1), "NVIDIA NVML");
        telemetry.Publish(snapA);

        await using var ui = UiHarness.Create(UiTests.DemoConfig(), telemetryProvider: telemetry);
        var vm = ui.Main.AmbientPage;

        // Visit Hardware tab once, then leave to AppPage.Sync to ensure cleanup on deactivation.
        ui.ShowPage(AppPage.Ambient);
        vm.IsHardwareMode = true;
        UiHarness.Pump();
        Assert.Equal(1, telemetry.SubscriberCount);

        ui.ShowPage(AppPage.Sync);
        UiHarness.Pump();
        Assert.Equal(0, telemetry.SubscriberCount);

        var propertyChangedCount = 0;
        vm.PropertyChanged += (_, _) => propertyChangedCount++;
        foreach (var pill in vm.HardwareMetrics)
        {
            pill.PropertyChanged += (_, _) => propertyChangedCount++;
        }

        // Warmup before allocation measurement.
        for (var i = 0; i < 10; i++)
        {
            telemetry.Publish((i & 1) == 0 ? snapA : snapB);
        }

        const int ticks = 1000;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < ticks; i++)
        {
            telemetry.Publish((i & 1) == 0 ? snapA : snapB);
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, propertyChangedCount);
        Assert.Equal(0L, allocated / ticks);
    }

    private sealed class FakeHardwareTelemetryProvider(
        bool gpuTempSupported,
        string? gpuTempUnavailableReason = null) : IHardwareTelemetryProvider
    {
        private volatile HardwareTelemetrySnapshot _current = HardwareTelemetrySnapshot.Unavailable;
        private Action<HardwareTelemetrySnapshot>? _updated;
        private int _subscriberCount;

        public HardwareTelemetrySnapshot Current => _current;

        public int SubscriberCount => Volatile.Read(ref _subscriberCount);

        public event Action<HardwareTelemetrySnapshot>? Updated
        {
            add
            {
                if (value is not null)
                {
                    _updated += value;
                    Interlocked.Increment(ref _subscriberCount);
                }
            }
            remove
            {
                if (value is not null)
                {
                    _updated -= value;
                    Interlocked.Decrement(ref _subscriberCount);
                }
            }
        }

        public bool IsMetricSupported(HardwareMetricKind metric) =>
            metric != HardwareMetricKind.GpuTemperature || gpuTempSupported;

        public string? GetUnavailableReason(HardwareMetricKind metric) =>
            metric == HardwareMetricKind.GpuTemperature && !gpuTempSupported
                ? gpuTempUnavailableReason ?? "GPU temperature unavailable."
                : null;

        public void Publish(HardwareTelemetrySnapshot snapshot)
        {
            _current = snapshot;
            _updated?.Invoke(snapshot);
        }

        public void Dispose()
        {
        }
    }
}
