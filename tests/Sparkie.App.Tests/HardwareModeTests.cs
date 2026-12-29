using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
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
        Assert.Equal("Live", vm.HardwareLiveStatusText);
        Assert.Equal("GPU Temperature", vm.HardwareMetricDisplayName);
        Assert.False(vm.HasHardwareUnavailableNote);
        Assert.False(vm.ShowRetryHardwareSensors);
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
    public async Task HardwareMode_UnavailableGpuTemp_HidesBannerOnCpuOrRam_AndUsesPlainLanguageTooltips()
    {
        var telemetry = new FakeHardwareTelemetryProvider(
            gpuTempSupported: false,
            gpuTempUnavailableReason: "GPU temperature requires a supported NVIDIA or AMD graphics driver.");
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
        Assert.Equal("Live", vm.HardwareLiveStatusText);
        Assert.False(vm.HasHardwareUnavailableNote);
        Assert.Equal(string.Empty, vm.HardwareUnavailableNote);

        // Selecting RAM Usage also keeps the warning banner hidden and shows Live status.
        vm.HardwareMetrics.Single(m => m.Metric == HardwareMetricKind.RamUsage).SelectCommand.Execute(null);
        UiHarness.Pump();
        Assert.Equal("49%", vm.HardwareLiveValueText);
        Assert.Equal("Live", vm.HardwareLiveStatusText);
        Assert.False(vm.HasHardwareUnavailableNote);

        // Disabled GPU Temp pill has plain-language tooltip with zero raw driver acronyms.
        var gpuTempOption = vm.HardwareMetrics.Single(m => m.Metric == HardwareMetricKind.GpuTemperature);
        Assert.False(gpuTempOption.IsAvailable);
        Assert.NotNull(gpuTempOption.ToolTip);
        Assert.Contains("NVIDIA or AMD", gpuTempOption.ToolTip);
        AssertNoRawDriverAcronyms(gpuTempOption.ToolTip);
        Assert.All(vm.HardwareMetrics, m => AssertNoRawDriverAcronyms(m.ToolTip));
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task HardwareMode_StalledSensor_ShowsWarningBadge_Banner_AndReprobesOffUiThread()
    {
        var reprobeStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReprobe = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reprobeCount = 0;

        var telemetry = new FakeHardwareTelemetryProvider(
            gpuTempSupported: false,
            vramSupported: false,
            gpuTempUnavailableReason: "GPU temperature requires a supported NVIDIA or AMD graphics driver.",
            vramUnavailableReason: "Video memory monitoring isn't available on this graphics adapter.");

        telemetry.OnReprobe = () =>
        {
            Interlocked.Increment(ref reprobeCount);
            reprobeStarted.TrySetResult(!Dispatcher.UIThread.CheckAccess());
            releaseReprobe.Task.GetAwaiter().GetResult();
            telemetry.SetHealthOverride(HardwareMetricKind.GpuLoad, null);
            telemetry.Publish(new HardwareTelemetrySnapshot(
                GpuTemperatureC: null,
                GpuLoadPercent: 48.0,
                CpuLoadPercent: 28.0,
                VramUsagePercent: null,
                RamUsagePercent: 54.0,
                TimestampUtc: DateTimeOffset.UtcNow));
        };

        // Initial warming-up state for GPU Load (null reading, <= 5s)
        telemetry.Publish(new HardwareTelemetrySnapshot(
            GpuTemperatureC: null,
            GpuLoadPercent: null,
            CpuLoadPercent: 28.0,
            VramUsagePercent: null,
            RamUsagePercent: 54.0,
            TimestampUtc: DateTimeOffset.UtcNow));

        await using var ui = UiHarness.Create(UiTests.DemoConfig(), telemetryProvider: telemetry);
        ui.ShowPage(AppPage.Ambient);

        var vm = ui.Main.AmbientPage;
        vm.IsHardwareMode = true;
        vm.HardwareMetrics.Single(m => m.Metric == HardwareMetricKind.GpuLoad).SelectCommand.Execute(null);
        UiHarness.Pump();

        Assert.Equal("Waiting…", vm.HardwareLiveStatusText);
        Assert.False(vm.IsHardwareSensorStalled);
        Assert.False(vm.HasHardwareUnavailableNote);
        Assert.False(vm.ShowRetryHardwareSensors);

        // Transition past 5-second stall threshold
        telemetry.SetHealthOverride(HardwareMetricKind.GpuLoad, HardwareMetricHealth.Stalled);
        telemetry.Publish(new HardwareTelemetrySnapshot(
            GpuTemperatureC: null,
            GpuLoadPercent: null,
            CpuLoadPercent: 28.0,
            VramUsagePercent: null,
            RamUsagePercent: 54.0,
            TimestampUtc: DateTimeOffset.UtcNow));
        Assert.True(await UiHarness.WaitUntilAsync(() => vm.IsHardwareSensorStalled, Timeout));
        UiHarness.Pump();

        Assert.Equal("Stalled · Holding low colour", vm.HardwareLiveStatusText);
        Assert.True(vm.ShowRetryHardwareSensors);
        Assert.True(vm.HasHardwareUnavailableNote);
        Assert.Contains("over 5 seconds", vm.HardwareUnavailableNote);
        AssertNoRawDriverAcronyms(vm.HardwareUnavailableNote);

        var retryBtn = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "RetryHardwareSensorsButton");
        Assert.True(retryBtn.IsVisible);
        Assert.True(retryBtn.IsEnabled);

        ui.Screenshot("ambient-hardware-stalled");

        // Trigger Retry sensors and verify busy state + off-UI-thread execution
        var retryTask = vm.RetryHardwareSensorsCommand.ExecuteAsync(null);
        var ranOffUiThread = await reprobeStarted.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
        UiHarness.Pump();

        Assert.True(ranOffUiThread);
        Assert.True(vm.IsReprobingHardwareSensors);
        Assert.False(retryBtn.IsEnabled);
        Assert.Contains("busy", retryBtn.Classes);

        // Release re-probe and verify recovery to Live status
        releaseReprobe.TrySetResult(true);
        await retryTask;
        UiHarness.Pump();

        Assert.Equal(1, reprobeCount);
        Assert.False(vm.IsReprobingHardwareSensors);
        Assert.Equal(HardwareMetricHealth.Live, vm.ActiveHardwareMetricHealth);
        Assert.Equal("Live", vm.HardwareLiveStatusText);
        Assert.Equal("48%", vm.HardwareLiveValueText);
        Assert.False(vm.IsHardwareSensorStalled);
        Assert.False(vm.HasHardwareUnavailableNote);
        Assert.False(vm.ShowRetryHardwareSensors);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task HardwareMode_ZeroSensors_ShowsEmptyState_HidesControls_AndPreventsActivation()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig(), telemetryProvider: NullHardwareTelemetryProvider.Instance);
        ui.ShowPage(AppPage.Ambient);

        var vm = ui.Main.AmbientPage;
        Assert.False(vm.HasAnySupportedHardwareMetric);
        Assert.True(vm.HasNoSupportedHardwareMetrics);

        var initialMode = ui.Host.Config.Lighting.Mode;
        vm.IsHardwareMode = true;
        UiHarness.Pump();

        // Hardware tab shows empty state, hides ramp/threshold controls, and never activates HardwareMetric.
        Assert.True(vm.IsHardwareMode);
        Assert.NotEqual(LightingMode.HardwareMetric, ui.Host.Config.Lighting.Mode);
        Assert.Equal(initialMode, ui.Host.Config.Lighting.Mode);

        var emptyBanner = ui.Window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "HardwareEmptyStateBanner");
        var activePanel = ui.Window.GetVisualDescendants().OfType<StackPanel>().Single(p => p.Name == "HardwareActiveControlsPanel");
        Assert.True(emptyBanner.IsVisible);
        Assert.False(activePanel.IsVisible);

        var texts = ui.VisibleTexts().ToList();
        Assert.Contains("No hardware sensors available", texts);
        Assert.Contains("Retry sensors", texts);
        Assert.Contains("Switch to Solid colour", texts);
        AssertNoRawDriverAcronyms(vm.HardwareEmptyStateDescription);
        AssertNoRawDriverAcronyms(vm.HardwareUnavailableNote);

        ui.Screenshot("ambient-hardware-empty");

        // Attempting to edit display style, thresholds, or toggle ambient must not activate LightingMode.HardwareMetric.
        vm.SetHardwareDisplayStyle(HardwareDisplayStyle.LevelGauge);
        vm.HardwareLowThreshold = 30;
        await vm.ToggleAmbientCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.NotEqual(LightingMode.HardwareMetric, ui.Host.Config.Lighting.Mode);
        Assert.False(ui.Main.IsSyncing);

        // Clicking Switch to Solid colour leaves the empty state cleanly.
        vm.SwitchToSolidColorCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(vm.IsSolidMode);
        Assert.False(vm.IsHardwareMode);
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

    private static void AssertNoRawDriverAcronyms(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        Assert.DoesNotContain("NVML", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ADL", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DXGI", text, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class FakeHardwareTelemetryProvider(
        bool gpuTempSupported,
        bool vramSupported = true,
        string? gpuTempUnavailableReason = null,
        string? vramUnavailableReason = null) : IHardwareTelemetryProvider
    {
        private readonly Dictionary<HardwareMetricKind, HardwareMetricHealth> _healthOverrides = [];
        private volatile HardwareTelemetrySnapshot _current = HardwareTelemetrySnapshot.Unavailable;

        public Action? OnReprobe { get; set; }

        public HardwareTelemetrySnapshot Current => _current;

        public event Action<HardwareTelemetrySnapshot>? Updated;

        public void SetHealthOverride(HardwareMetricKind metric, HardwareMetricHealth? health)
        {
            lock (_healthOverrides)
            {
                if (health is { } h)
                {
                    _healthOverrides[metric] = h;
                }
                else
                {
                    _healthOverrides.Remove(metric);
                }
            }
        }

        public bool IsMetricSupported(HardwareMetricKind metric) =>
            metric switch
            {
                HardwareMetricKind.GpuTemperature => gpuTempSupported,
                HardwareMetricKind.VramUsage => vramSupported,
                _ => true,
            };

        public HardwareMetricHealth GetMetricHealth(HardwareMetricKind metric)
        {
            if (!IsMetricSupported(metric))
            {
                return HardwareMetricHealth.Unavailable;
            }

            lock (_healthOverrides)
            {
                if (_healthOverrides.TryGetValue(metric, out var overridden))
                {
                    return overridden;
                }
            }

            return _current.HasValidValue(metric)
                ? HardwareMetricHealth.Live
                : HardwareMetricHealth.WarmingUp;
        }

        public string? GetUnavailableReason(HardwareMetricKind metric) =>
            metric switch
            {
                HardwareMetricKind.GpuTemperature when !gpuTempSupported =>
                    gpuTempUnavailableReason ?? "GPU temperature requires a supported NVIDIA or AMD graphics driver.",
                HardwareMetricKind.VramUsage when !vramSupported =>
                    vramUnavailableReason ?? "Video memory monitoring isn't available on this graphics adapter.",
                _ => null,
            };

        public void Reprobe() => OnReprobe?.Invoke();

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
