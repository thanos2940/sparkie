using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Sparkie.App.ViewModels;
using Sparkie.Core.Color;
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
        Assert.False(vm.ShowHardwareRetryButton);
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
        Assert.True(vm.HasHardwareUnavailableNote);
        Assert.Contains("NVIDIA or AMD", vm.HardwareUnavailableNote);
        AssertNoRawDriverAcronyms(vm.HardwareUnavailableNote);

        // Disabled GPU Temp pill has plain-language tooltip with zero raw driver acronyms.
        var gpuTempOption = vm.HardwareMetrics.Single(m => m.Metric == HardwareMetricKind.GpuTemperature);
        Assert.False(gpuTempOption.IsAvailable);
        Assert.NotNull(gpuTempOption.ToolTip);
        Assert.Contains("NVIDIA or AMD", gpuTempOption.ToolTip);
        Assert.All(vm.HardwareMetrics, m => AssertNoRawDriverAcronyms(m.ToolTip));
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task HardwareMode_ZeroSensors_ShowsEmptyState_HidesControls_AndPreventsActivation()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig(), telemetryProvider: NullHardwareTelemetryProvider.Instance);
        ui.ShowPage(AppPage.Ambient);

        var vm = ui.Main.AmbientPage;
        Assert.False(vm.HasAnyAvailableHardwareMetric);
        Assert.True(vm.HasNoSupportedHardwareMetrics);

        var initialMode = ui.Host.Config.Lighting.Mode;
        vm.IsHardwareMode = true;
        UiHarness.Pump();

        // Hardware tab shows empty state, hides ramp/threshold controls, and never activates HardwareMetric.
        Assert.True(vm.IsHardwareMode);
        Assert.NotEqual(LightingMode.HardwareMetric, ui.Host.Config.Lighting.Mode);
        Assert.Equal(initialMode, ui.Host.Config.Lighting.Mode);

        var emptyBanner = ui.Window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "HardwareEmptyStateBanner");
        var controlsPanel = ui.Window.GetVisualDescendants().OfType<StackPanel>().Single(p => p.Name == "HardwareControlsPanel");
        Assert.True(emptyBanner.IsVisible);
        Assert.False(controlsPanel.IsVisible);

        var texts = ui.VisibleTexts().ToList();
        Assert.Contains("No hardware sensors available", texts);
        Assert.Contains("Retry sensors", texts);
        Assert.Contains("Switch to Solid colour", texts);
        AssertNoRawDriverAcronyms(vm.HardwareEmptyStateDescription);
        AssertNoRawDriverAcronyms(vm.HardwareUnavailableNote);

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

        // Before native probe completes, GPU Temperature reports supported -> UI shows "Waiting for first reading…" without premature fallback.
        Assert.Equal(1, telemetry.ActiveLeaseCount);
        Assert.Equal(HardwareMetricKind.GpuTemperature, vm.ActiveHardwareMetric);
        Assert.Equal("Waiting for first reading…", vm.HardwareLiveStatusText);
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
        await Task.Delay(120, TestContext.Current.CancellationToken);
        UiHarness.Pump();

        var layersBefore = ui.Main.Preview.Layers;
        var engineUpdatesBefore = ui.Host.Engine.ConfigUpdateCount;

        // Drag low threshold, high threshold, ramp stop handle, and stop colour rapidly.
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
            vm.HardwareSelectedStopColor = new Rgb((byte)(i * 12), 128, 64);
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

    [AvaloniaFact]
    public async Task HardwareMode_StopColourPickerAndHex_StayInStep_AndInvalidHexReverts()
    {
        var telemetry = new FakeHardwareTelemetryProvider(gpuTempSupported: true);
        await using var ui = UiHarness.Create(UiTests.DemoConfig(), telemetryProvider: telemetry);
        ui.ShowPage(AppPage.Ambient);
        var vm = ui.Main.AmbientPage;
        vm.IsHardwareMode = true;
        vm.SelectHardwareRampStop(1);
        UiHarness.Pump();
        var errorText = ui.Window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "HardwareStopHexErrorText");

        vm.HardwareSelectedStopColor = new Rgb(0, 255, 0);
        UiHarness.Pump();
        Assert.Equal("#00FF00", vm.HardwareStopHexColor);
        Assert.Equal(new Rgb(0, 255, 0), vm.HardwareRampStops[1].Color);
        Assert.False(errorText.IsVisible);

        vm.HardwareStopHexColor = "#ZZZZZZ";
        UiHarness.Pump();
        Assert.True(vm.IsHardwareStopHexInvalid);
        Assert.True(errorText.IsVisible);

        vm.HardwareStopHexColor = "#ff9b3d";
        UiHarness.Pump();
        Assert.False(errorText.IsVisible);
        Assert.Equal(new Rgb(0xFF, 0x9B, 0x3D), vm.HardwareSelectedStopColor);

        vm.HardwareStopHexColor = "bad";
        vm.CommitOrRevertHardwareStopHex();
        Assert.False(vm.IsHardwareStopHexInvalid);
        Assert.Equal("#FF9B3D", vm.HardwareStopHexColor);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task HardwareMode_QuietSensor_ShowsPaused_AndTryAgainReopensSensorsOffTheUiThread()
    {
        using var release = new ManualResetEventSlim();
        var onUiThread = true;
        var telemetry = new FakeHardwareTelemetryProvider(gpuTempSupported: true);
        telemetry.OnReprobe = () =>
        {
            onUiThread = Dispatcher.UIThread.CheckAccess();
            release.Wait(Timeout);
            telemetry.Stalled = null;
            telemetry.Publish(new HardwareTelemetrySnapshot(48, 10, 10, 10, 10, DateTimeOffset.UnixEpoch));
        };
        var quiet = new HardwareTelemetrySnapshot(null, 50, 25, 40, 45, DateTimeOffset.UnixEpoch);
        telemetry.Publish(quiet);

        await using var ui = UiHarness.Create(UiTests.DemoConfig(), telemetryProvider: telemetry);
        ui.ShowPage(AppPage.Ambient);
        var vm = ui.Main.AmbientPage;
        vm.IsHardwareMode = true;
        Assert.Equal("Waiting for first reading…", vm.HardwareLiveStatusText);
        Assert.False(vm.ShowHardwareRetryButton);

        telemetry.Stalled = HardwareMetricKind.GpuTemperature;
        telemetry.Publish(quiet with { RamUsagePercent = 46 });
        UiHarness.Pump();
        Assert.True(vm.IsHardwareSensorStalled);
        Assert.Equal("Paused", vm.HardwareLiveStatusText);
        Assert.Contains("low-threshold colour", vm.HardwareUnavailableNote);
        var retry = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "HardwareRetrySensorButton");
        Assert.True(retry.IsEffectivelyVisible);

        var retrying = vm.RetryHardwareSensorCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.True(vm.IsReprobingHardwareSensors);
        Assert.Equal("Retrying…", vm.HardwareLiveStatusText);
        Assert.False(retry.IsEffectivelyEnabled);

        release.Set();
        await retrying.WaitAsync(Timeout, TestContext.Current.CancellationToken);
        UiHarness.Pump();
        Assert.False(onUiThread);
        Assert.Equal("Live", vm.HardwareLiveStatusText);
        Assert.Equal("48°C", vm.HardwareLiveValueText);
        Assert.False(vm.ShowHardwareRetryButton);
        Assert.False(vm.HasHardwareUnavailableNote);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task HardwareMode_SnapshotsStopArriving_TurnsPaused_AndRetryWithoutNewReadingStaysPaused()
    {
        var telemetry = new FakeHardwareTelemetryProvider(gpuTempSupported: true);
        telemetry.Publish(new HardwareTelemetrySnapshot(60, 50, 25, 40, 45, DateTimeOffset.UnixEpoch));
        await using var ui = UiHarness.Create(UiTests.DemoConfig(), telemetryProvider: telemetry);
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        ui.Main.UtcNow = () => now;
        ui.ShowPage(AppPage.Ambient);
        var vm = ui.Main.AmbientPage;
        vm.IsHardwareMode = true;
        Assert.Equal("Live", vm.HardwareLiveStatusText);

        now += HardwareTelemetrySnapshot.StallThreshold;
        Assert.Equal("Paused", vm.HardwareLiveStatusText);
        Assert.Contains("holding the last colour", vm.HardwareUnavailableNote);

        await vm.RetryHardwareSensorCommand.ExecuteAsync(null);
        Assert.Equal("Paused", vm.HardwareLiveStatusText);

        // Coming back to the page gives the sensor a new chance.
        ui.ShowPage(AppPage.Sync);
        Assert.False(vm.IsHardwareSensorStalled);
        ui.ShowPage(AppPage.Ambient);
        Assert.Equal("Live", vm.HardwareLiveStatusText);
    }

    [AvaloniaFact]
    public async Task HardwareMode_OpenedBeforeSensorsAnswered_SwitchesLightsOnlyOnceTheSensorWorks()
    {
        var telemetry = new LazyProbeTelemetryProvider();
        await using var ui = UiHarness.Create(UiTests.DemoConfig(), telemetryProvider: telemetry);
        ui.ShowPage(AppPage.Ambient);
        var vm = ui.Main.AmbientPage;
        var target = vm.Targets.First(t => t.Device is not null);
        vm.SelectedTarget = target;
        var device = ui.Host.Config.Devices.Single(d => d.Id == target.Device!.Id);
        device.LightingOverride = new LightingSettings { Mode = LightingMode.SolidColor };
        vm.SyncControlsFromTarget();

        vm.IsHardwareMode = true;
        UiHarness.Pump();
        Assert.Equal(LightingMode.SolidColor, device.LightingOverride.Mode);

        telemetry.CompleteProbe(gpuTempSupported: true, new HardwareTelemetrySnapshot(50, 40, 30, 20, 10, DateTimeOffset.UnixEpoch));
        UiHarness.Pump();
        Assert.Equal(LightingMode.HardwareMetric, device.LightingOverride.Mode);
        Assert.True(vm.IsHardwareMode);
        Assert.Equal("50°C", vm.HardwareLiveValueText);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task HardwareMode_ProbeFindsSensorMissing_ChangesSharedLightingOnly_AndKeepsTheLightsOwnChoice()
    {
        var telemetry = new LazyProbeTelemetryProvider();
        await using var ui = UiHarness.Create(UiTests.DemoConfig(), telemetryProvider: telemetry);
        ui.ShowPage(AppPage.Ambient);
        var vm = ui.Main.AmbientPage;
        var target = vm.Targets.First(t => t.Device is not null);
        vm.SelectedTarget = target;
        var device = ui.Host.Config.Devices.Single(d => d.Id == target.Device!.Id);
        device.LightingOverride = new LightingSettings { Mode = LightingMode.SolidColor };
        vm.SyncControlsFromTarget();

        vm.IsHardwareMode = true;
        telemetry.CompleteProbe(gpuTempSupported: false, new HardwareTelemetrySnapshot(null, 40, 30, 20, 10, DateTimeOffset.UnixEpoch));
        UiHarness.Pump();

        Assert.Equal(HardwareMetricKind.CpuLoad, ui.Host.Config.Lighting.HardwareMetric.Metric);
        Assert.Equal(HardwareMetricKind.GpuTemperature, device.LightingOverride.HardwareMetric.Metric);
        Assert.Equal(LightingMode.SolidColor, device.LightingOverride.Mode);
        Assert.Equal("Unavailable", vm.HardwareLiveStatusText);
        Assert.Equal(1, telemetry.ActiveLeaseCount);
    }

    [AvaloniaFact]
    public async Task HardwareMode_LeftBeforeSensorsAnswered_ForgetsTheSwitch_AndStopsReadingSensors()
    {
        var telemetry = new LazyProbeTelemetryProvider();
        await using var ui = UiHarness.Create(UiTests.DemoConfig(), telemetryProvider: telemetry);
        ui.ShowPage(AppPage.Ambient);
        var vm = ui.Main.AmbientPage;
        vm.IsHardwareMode = true;
        Assert.Equal(1, telemetry.ActiveLeaseCount);
        vm.IsSceneMode = true;
        UiHarness.Pump();
        Assert.Equal(0, telemetry.ActiveLeaseCount);

        var mode = ui.Host.Config.Lighting.Mode;
        telemetry.CompleteProbe(gpuTempSupported: true, new HardwareTelemetrySnapshot(50, 40, 30, 20, 10, DateTimeOffset.UnixEpoch));
        UiHarness.Pump();
        Assert.Equal(mode, ui.Host.Config.Lighting.Mode);
        Assert.True(vm.IsSceneMode);
    }

    [AvaloniaFact]
    public async Task Tray_ReadsSensorsOnlyWhileOpenInHardwareMode_AndShowsNewReadings()
    {
        var telemetry = new FakeHardwareTelemetryProvider(gpuTempSupported: true);
        telemetry.Publish(new HardwareTelemetrySnapshot(60, 50, 25, 40, 45, DateTimeOffset.UnixEpoch));
        var config = UiTests.DemoConfig();
        config.Lighting.Mode = LightingMode.HardwareMetric;
        await using var ui = UiHarness.Create(config, telemetryProvider: telemetry);
        Assert.Equal(0, telemetry.SubscriberCount);

        using var tray = new TrayFlyoutViewModel(ui.Main, () => { }, () => { });
        Assert.Equal(1, telemetry.SubscriberCount);
        var changed = new List<string?>();
        tray.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        telemetry.Publish(new HardwareTelemetrySnapshot(77, 50, 25, 40, 45, DateTimeOffset.UnixEpoch));
        Assert.Contains(nameof(TrayFlyoutViewModel.HardwareSummaryText), changed);
        Assert.Contains("77°C", tray.HardwareSummaryText);

        tray.SetActive(false);
        Assert.Equal(0, telemetry.SubscriberCount);
        tray.SetActive(true);
        Assert.Equal(1, telemetry.SubscriberCount);
        tray.Dispose();
        Assert.Equal(0, telemetry.SubscriberCount);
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

        public bool IsProbed => _probed;

        public HardwareTelemetrySnapshot Current => _current;

        public event Action<HardwareTelemetrySnapshot>? Updated;

        public bool IsMetricSupported(HardwareMetricKind metric) =>
            !_probed || metric != HardwareMetricKind.GpuTemperature || _gpuTempSupported;

        public string? GetUnavailableReason(HardwareMetricKind metric) =>
            _probed && metric == HardwareMetricKind.GpuTemperature && !_gpuTempSupported
                ? "GPU temperature requires a supported NVIDIA or AMD graphics driver."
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
        bool vramSupported = true,
        string? gpuTempUnavailableReason = null,
        string? vramUnavailableReason = null) : IHardwareTelemetryProvider
    {
        private volatile HardwareTelemetrySnapshot _current = HardwareTelemetrySnapshot.Unavailable;
        private Action<HardwareTelemetrySnapshot>? _updated;

        public HardwareTelemetrySnapshot Current => _current;

        public Action? OnReprobe { get; set; }

        /// <summary>A sensor the provider itself reports as stalled.</summary>
        public HardwareMetricKind? Stalled { get; set; }

        public int SubscriberCount => _updated?.GetInvocationList().Length ?? 0;

        public event Action<HardwareTelemetrySnapshot>? Updated
        {
            add => _updated += value;
            remove => _updated -= value;
        }

        public bool IsMetricSupported(HardwareMetricKind metric) =>
            metric switch
            {
                HardwareMetricKind.GpuTemperature => gpuTempSupported,
                HardwareMetricKind.VramUsage => vramSupported,
                _ => true,
            };

        public HardwareMetricHealth GetMetricHealth(HardwareMetricKind metric) =>
            !IsMetricSupported(metric) ? HardwareMetricHealth.Unavailable
            : metric == Stalled ? HardwareMetricHealth.Stalled
            : _current.HasValidValue(metric) ? HardwareMetricHealth.Live
            : HardwareMetricHealth.WarmingUp;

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
            _updated?.Invoke(snapshot);
        }

        public void Dispose()
        {
        }
    }
}
