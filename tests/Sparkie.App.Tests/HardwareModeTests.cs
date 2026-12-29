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
    public async Task AmbientPageViewModel_AcquiresTelemetryLeaseOnlyWhenVisibleOnHardwareTab_AndReleasesOnNavigationTabHideDispose()
    {
        var telemetry = new LeaseTrackingTelemetryProvider(gpuTempSupported: true);
        await using var ui = UiHarness.Create(UiTests.DemoConfig(), telemetryProvider: telemetry);

        // Default startup opens on Sync page — zero telemetry leases held.
        Assert.Equal(0, telemetry.ActiveLeaseCount);
        Assert.Equal(0, telemetry.AcquireCount);

        // Navigating to Ambient page on default Solid tab still holds zero leases.
        ui.ShowPage(AppPage.Ambient);
        Assert.Equal(0, telemetry.ActiveLeaseCount);

        // Switching to Hardware tab while Ambient page is visible acquires one lease.
        var vm = ui.Main.AmbientPage;
        vm.IsHardwareMode = true;
        UiHarness.Pump();
        Assert.Equal(1, telemetry.ActiveLeaseCount);
        Assert.Equal(1, telemetry.AcquireCount);

        // Switching away to Solid tab releases the lease.
        vm.IsSolidMode = true;
        UiHarness.Pump();
        Assert.Equal(0, telemetry.ActiveLeaseCount);

        // Switching back to Hardware tab re-acquires a lease.
        vm.IsHardwareMode = true;
        UiHarness.Pump();
        Assert.Equal(1, telemetry.ActiveLeaseCount);

        // Navigating away from Ambient page releases the lease.
        ui.ShowPage(AppPage.Sync);
        Assert.Equal(0, telemetry.ActiveLeaseCount);

        // Navigating back to Ambient page (still on Hardware tab) re-acquires the lease.
        ui.ShowPage(AppPage.Ambient);
        Assert.Equal(1, telemetry.ActiveLeaseCount);

        // Hiding the window to the tray releases the lease; showing it again re-acquires it.
        ui.Main.IsWindowVisible = false;
        UiHarness.Pump();
        Assert.Equal(0, telemetry.ActiveLeaseCount);

        ui.Main.IsWindowVisible = true;
        UiHarness.Pump();
        Assert.Equal(1, telemetry.ActiveLeaseCount);

        // Disposing releases the lease.
        vm.Dispose();
        Assert.Equal(0, telemetry.ActiveLeaseCount);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task HardwareMode_LazyInit_ShowsWaitingBeforeProbe_ThenFallsBackToCpuLoadOnFirstSnapshot()
    {
        var telemetry = new LazyProbeTelemetryProvider();
        await using var ui = UiHarness.Create(UiTests.DemoConfig(), telemetryProvider: telemetry);

        ui.ShowPage(AppPage.Ambient);
        var vm = ui.Main.AmbientPage;
        vm.IsHardwareMode = true;
        UiHarness.Pump();

        // Before native probe completes, GPU Temperature reports supported -> UI shows "Waiting…" without premature fallback.
        Assert.Equal(1, telemetry.ActiveLeaseCount);
        Assert.Equal(HardwareMetricKind.GpuTemperature, vm.ActiveHardwareMetric);
        Assert.Equal("Waiting…", vm.HardwareLiveStatusText);
        Assert.False(vm.HasHardwareUnavailableNote);

        // Probe completes: GPU temperature is unsupported, CPU load is 33%.
        telemetry.CompleteProbe(
            gpuTempSupported: false,
            snapshot: new HardwareTelemetrySnapshot(
                GpuTemperatureC: null,
                GpuLoadPercent: 45.0,
                CpuLoadPercent: 33.0,
                VramUsagePercent: 40.0,
                RamUsagePercent: 52.0,
                TimestampUtc: DateTimeOffset.UtcNow));

        Assert.True(await UiHarness.WaitUntilAsync(() => vm.ActiveHardwareMetric == HardwareMetricKind.CpuLoad, Timeout));
        Assert.Equal("33%", vm.HardwareLiveValueText);
        Assert.Equal("Live", vm.HardwareLiveStatusText);
        Assert.True(vm.HasHardwareUnavailableNote);
        Assert.False(vm.HardwareMetrics.Single(m => m.Metric == HardwareMetricKind.GpuTemperature).IsAvailable);
        Assert.Empty(ui.BindingErrors);
    }

    private sealed class LeaseTrackingTelemetryProvider(bool gpuTempSupported) : IHardwareTelemetryProvider
    {
        private int _activeLeases;
        private int _acquireCount;

        public int ActiveLeaseCount => Volatile.Read(ref _activeLeases);

        public int AcquireCount => Volatile.Read(ref _acquireCount);

        public HardwareTelemetrySnapshot Current => HardwareTelemetrySnapshot.Unavailable;

        public event Action<HardwareTelemetrySnapshot>? Updated
        {
            add { }
            remove { }
        }

        public bool IsMetricSupported(HardwareMetricKind metric) =>
            metric != HardwareMetricKind.GpuTemperature || gpuTempSupported;

        public string? GetUnavailableReason(HardwareMetricKind metric) =>
            metric == HardwareMetricKind.GpuTemperature && !gpuTempSupported
                ? "GPU temperature unavailable."
                : null;

        public IDisposable AcquireLease()
        {
            Interlocked.Increment(ref _acquireCount);
            Interlocked.Increment(ref _activeLeases);
            return new Lease(this);
        }

        public void Dispose()
        {
        }

        private sealed class Lease(LeaseTrackingTelemetryProvider owner) : IDisposable
        {
            private int _disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    Interlocked.Decrement(ref owner._activeLeases);
                }
            }
        }
    }

    private sealed class LazyProbeTelemetryProvider : IHardwareTelemetryProvider
    {
        private volatile bool _probed;
        private volatile bool _gpuTempSupported;
        private volatile HardwareTelemetrySnapshot _current = HardwareTelemetrySnapshot.Unavailable;
        private int _activeLeases;

        public int ActiveLeaseCount => Volatile.Read(ref _activeLeases);

        public HardwareTelemetrySnapshot Current => _current;

        public event Action<HardwareTelemetrySnapshot>? Updated;

        public bool IsMetricSupported(HardwareMetricKind metric) =>
            !_probed || metric != HardwareMetricKind.GpuTemperature || _gpuTempSupported;

        public string? GetUnavailableReason(HardwareMetricKind metric) =>
            _probed && metric == HardwareMetricKind.GpuTemperature && !_gpuTempSupported
                ? "No supported NVIDIA (NVML) or AMD (ADL) GPU temperature driver detected."
                : null;

        public IDisposable AcquireLease()
        {
            Interlocked.Increment(ref _activeLeases);
            return new Lease(this);
        }

        public void CompleteProbe(bool gpuTempSupported, HardwareTelemetrySnapshot snapshot)
        {
            _gpuTempSupported = gpuTempSupported;
            _probed = true;
            _current = snapshot;
            Updated?.Invoke(snapshot);
        }

        public void Dispose()
        {
        }

        private sealed class Lease(LazyProbeTelemetryProvider owner) : IDisposable
        {
            private int _disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    Interlocked.Decrement(ref owner._activeLeases);
                }
            }
        }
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
