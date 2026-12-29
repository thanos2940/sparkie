using System.Numerics;
using Sparkie.Core.Capture;
using Sparkie.Core.Color;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Engine;
using Sparkie.Core.Lan;
using Sparkie.Core.Lighting;
using Sparkie.Core.Logging;
using Sparkie.Core.Telemetry;
using Sparkie.Core.Tests.Fakes;
using Xunit;

namespace Sparkie.Core.Tests;

public sealed class HardwareTelemetryTests
{
    [Fact]
    public void HardwareMetricSettings_JsonRoundTrip_Normalization_And_Cloning()
    {
        var config = new AppConfig();
        config.Lighting.Mode = LightingMode.HardwareMetric;
        config.Lighting.HardwareMetric = new HardwareMetricSettings
        {
            Metric = HardwareMetricKind.GpuLoad,
            DisplayStyle = HardwareDisplayStyle.LevelGauge,
            LowThreshold = 15,
            HighThreshold = 90,
            CriticalPulse = true,
            ColorRamp =
            [
                new GradientStop(0.0, new Rgb(10, 20, 250)),
                new GradientStop(0.6, new Rgb(250, 180, 10)),
                new GradientStop(1.0, new Rgb(240, 40, 40)),
            ],
        };

        var device = new DeviceConfig
        {
            Id = "dev-hw-1",
            Name = "Desk Strip",
            SegmentCount = 15,
            LightingOverride = new LightingSettings
            {
                Mode = LightingMode.HardwareMetric,
                HardwareMetric = new HardwareMetricSettings
                {
                    Metric = HardwareMetricKind.VramUsage,
                    DisplayStyle = HardwareDisplayStyle.WholeLight,
                    LowThreshold = 20,
                    HighThreshold = 95,
                    CriticalPulse = false,
                },
            },
        };
        config.Devices.Add(device);

        var json = ConfigStore.Serialize(config);
        var loaded = ConfigStore.Deserialize(json);

        Assert.Equal(LightingMode.HardwareMetric, loaded.Lighting.Mode);
        Assert.Equal(HardwareMetricKind.GpuLoad, loaded.Lighting.HardwareMetric.Metric);
        Assert.Equal(HardwareDisplayStyle.LevelGauge, loaded.Lighting.HardwareMetric.DisplayStyle);
        Assert.Equal(15, loaded.Lighting.HardwareMetric.LowThreshold);
        Assert.Equal(90, loaded.Lighting.HardwareMetric.HighThreshold);
        Assert.True(loaded.Lighting.HardwareMetric.CriticalPulse);
        Assert.Equal(3, loaded.Lighting.HardwareMetric.ColorRamp.Count);
        Assert.Equal(new Rgb(250, 180, 10), loaded.Lighting.HardwareMetric.ColorRamp[1].Color);

        var loadedOverride = loaded.Devices[0].LightingOverride;
        Assert.NotNull(loadedOverride);
        Assert.Equal(LightingMode.HardwareMetric, loadedOverride.Mode);
        Assert.Equal(HardwareMetricKind.VramUsage, loadedOverride.HardwareMetric.Metric);

        // Normalization clamps out-of-range thresholds, enforces High > Low, and repairs empty ramps.
        var bad = new HardwareMetricSettings
        {
            Metric = HardwareMetricKind.CpuLoad,
            LowThreshold = 98,
            HighThreshold = 10,
            ColorRamp = [],
        };
        bad.Normalize();
        Assert.True(bad.LowThreshold >= 0 && bad.LowThreshold <= 100);
        Assert.True(bad.HighThreshold > bad.LowThreshold);
        Assert.True(bad.ColorRamp.Count >= 2);

        // Deep clone & MatchesForActiveMode.
        var cloned = loaded.Lighting.Clone();
        Assert.True(loaded.Lighting.MatchesForActiveMode(cloned));
        cloned.HardwareMetric.HighThreshold = 80;
        Assert.False(loaded.Lighting.MatchesForActiveMode(cloned));
        cloned.HardwareMetric.HighThreshold = 90;
        cloned.HardwareMetric.ColorRamp[0] = new GradientStop(0.0, new Rgb(1, 2, 3));
        Assert.False(loaded.Lighting.MatchesForActiveMode(cloned));
    }

    [Fact]
    public void HardwareMetricRenderer_WholeLight_MapsThroughOklabRamp_AndClampsThresholds()
    {
        var settings = new HardwareMetricSettings
        {
            Metric = HardwareMetricKind.GpuTemperature,
            DisplayStyle = HardwareDisplayStyle.WholeLight,
            LowThreshold = 40,
            HighThreshold = 85,
            CriticalPulse = false,
            ColorRamp =
            [
                new GradientStop(0.0, new Rgb(0, 128, 255)),
                new GradientStop(1.0, new Rgb(255, 32, 32)),
            ],
        };

        var low = new Vector3[6];
        var belowLow = new Vector3[6];
        var mid = new Vector3[6];
        var high = new Vector3[6];
        var aboveHigh = new Vector3[6];

        HardwareMetricRenderer.Render(low, settings, 40, 0);
        HardwareMetricRenderer.Render(belowLow, settings, 15, 0);
        HardwareMetricRenderer.Render(mid, settings, 62.5, 0);
        HardwareMetricRenderer.Render(high, settings, 85, 0);
        HardwareMetricRenderer.Render(aboveHigh, settings, 105, 0);

        // Clamping at boundaries
        Assert.Equal(low[0], belowLow[0]);
        Assert.Equal(high[0], aboveHigh[0]);

        // WholeLight fills all segments uniformly
        for (var i = 1; i < low.Length; i++)
        {
            Assert.Equal(low[0], low[i]);
            Assert.Equal(mid[0], mid[i]);
            Assert.Equal(high[0], high[i]);
        }

        // Low is blue-dominant, high is red-dominant, mid is distinct from both
        Assert.True(low[0].Z > low[0].X);
        Assert.True(high[0].X > high[0].Z);
        Assert.True(Vector3.Distance(mid[0], low[0]) > 0.05f);
        Assert.True(Vector3.Distance(mid[0], high[0]) > 0.05f);
    }

    [Fact]
    public void HardwareMetricRenderer_LevelGauge_FillsSegmentsProportionally_AndScalesSingleSegmentBulb()
    {
        var settings = new HardwareMetricSettings
        {
            Metric = HardwareMetricKind.CpuLoad,
            DisplayStyle = HardwareDisplayStyle.LevelGauge,
            LowThreshold = 0,
            HighThreshold = 100,
            CriticalPulse = false,
        };

        var strip = new Vector3[10];
        HardwareMetricRenderer.Render(strip, settings, 50, 0);

        for (var i = 0; i < 5; i++)
        {
            Assert.True(strip[i].Length() > 0.01f, $"Segment {i} should be lit at 50% fill.");
        }

        for (var i = 5; i < 10; i++)
        {
            Assert.Equal(Vector3.Zero, strip[i]);
        }

        // Partial tip segment at 35% fill (3 full segments + 50% on index 3)
        var partial = new Vector3[10];
        HardwareMetricRenderer.Render(partial, settings, 35, 0);
        var fullAt3 = new Vector3[10];
        HardwareMetricRenderer.Render(fullAt3, settings, 40, 0);
        Assert.True(partial[3].Length() > 0.001f);
        Assert.InRange(partial[3].Length() / fullAt3[3].Length(), 0.45f, 0.55f);
        Assert.Equal(Vector3.Zero, partial[4]);

        // 1-segment bulb degrades cleanly to single-colour ramp scaling (non-black at 50%)
        var bulb = new Vector3[1];
        HardwareMetricRenderer.Render(bulb, settings, 50, 0);
        Assert.True(bulb[0].Length() > 0.05f);
    }

    [Fact]
    public void HardwareMetricRenderer_CriticalPulse_ModulatesBrightnessOnlyAtOrAboveHighThreshold()
    {
        Assert.Equal(1.0f, HardwareMetricRenderer.ComputePulseScale(true, 84.9, 85.0, 0.6));
        Assert.Equal(1.0f, HardwareMetricRenderer.ComputePulseScale(false, 95.0, 85.0, 0.6));

        var peak = HardwareMetricRenderer.ComputePulseScale(true, 85.0, 85.0, 0.2);
        var trough = HardwareMetricRenderer.ComputePulseScale(true, 85.0, 85.0, 0.6);
        Assert.InRange(peak, 0.99f, 1.0f);
        Assert.InRange(trough, HardwareMetricRenderer.CriticalPulseMinScale, HardwareMetricRenderer.CriticalPulseMinScale + 0.02f);
    }

    [Fact]
    public void DeviceSlot_HardwareMetric_HoldsLastGoodReadingForFiveSeconds_ThenFallsBackAndLogsOnce()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var log = new RecordingLog();
        var provider = new FakeHardwareTelemetryProvider();

        var device = new DeviceConfig
        {
            Id = "dev-1",
            Name = "Desk Lamp",
            SegmentCount = 1,
            Brightness = 1.0,
        };

        var lighting = new LightingSettings
        {
            Mode = LightingMode.HardwareMetric,
            HardwareMetric = new HardwareMetricSettings
            {
                Metric = HardwareMetricKind.GpuTemperature,
                DisplayStyle = HardwareDisplayStyle.WholeLight,
                LowThreshold = 40,
                HighThreshold = 85,
                CriticalPulse = false,
                ColorRamp =
                [
                    new GradientStop(0.0, new Rgb(0, 128, 255)),
                    new GradientStop(1.0, new Rgb(255, 0, 0)),
                ],
            },
        };

        var output = new RecordingLightOutput(device);
        var slot = new SyncEngine.DeviceSlot(device, output, "dev-1", ["dev-1"]);
        var slotConfig = SyncEngine.DeviceSlot.SlotConfig.For(device, null, lighting, null);
        long count = 0;

        // Fresh hot reading (85C -> red); ProcessLighting returns false (not static ambient idle)
        provider.Publish(new HardwareTelemetrySnapshot(85.0, 90.0, 40.0, 70.0, 50.0, clock.GetUtcNow()));
        Assert.False(slot.ProcessLighting(slotConfig, 1.0 / 30.0, 0.0, 0.0, null, null, provider, clock, log, null, ref count));
        var frame1 = output.LastFrame;
        Assert.Single(frame1);
        Assert.True(frame1[0].R > 200 && frame1[0].B < 30, $"Expected red at 85C, got {frame1[0]}");

        // Sensor stops returning values: hold last good reading for < 5s
        provider.Publish(HardwareTelemetrySnapshot.Unavailable);
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.False(slot.ProcessLighting(slotConfig, 1.0 / 30.0, 4.0, 4.0, null, null, provider, clock, log, null, ref count));
        var frameHeld = output.LastFrame;
        Assert.True(frameHeld[0].R > 200 && frameHeld[0].B < 30, $"Expected held red at 4s stale, got {frameHeld[0]}");
        Assert.DoesNotContain(log.Warnings, w => w.Contains("Hardware sensor", StringComparison.OrdinalIgnoreCase));

        // Past 5 seconds: fall back to low-threshold colour (blue) and log a single throttled warning
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.False(slot.ProcessLighting(slotConfig, 5.0, 6.0, 6.0, null, null, provider, clock, log, null, ref count));
        var frameFallback1 = output.LastFrame;
        Assert.False(slot.ProcessLighting(slotConfig, 5.0, 6.1, 6.1, null, null, provider, clock, log, null, ref count));
        var frameFallback2 = output.LastFrame;
        Assert.True(frameFallback1[0].B > 200 && frameFallback1[0].R < 30, $"Expected low-threshold blue fallback, got {frameFallback1[0]}");
        Assert.Equal(frameFallback1[0], frameFallback2[0]);
        Assert.Single(log.Warnings, w => w.Contains("Hardware sensor", StringComparison.OrdinalIgnoreCase));

        // Provider throwing an exception must not crash the render loop
        provider.ThrowOnRead = true;
        Assert.False(slot.ProcessLighting(slotConfig, 1.0 / 30.0, 6.2, 6.2, null, null, provider, clock, log, null, ref count));
        Assert.Single(output.LastFrame);
    }

    [Fact]
    public async Task SyncEngine_HardwareMetric_UpdatesLiveWithoutStaticIdleFreeze_AndSupportsMixedModes()
    {
        using var lightHw = new FakeGoveeLanDevice(0, "H6008");

        var config = new AppConfig
        {
            Lighting = new LightingSettings
            {
                Mode = LightingMode.SolidColor,
                SolidColor = new Rgb(0, 255, 0),
                Brightness = 1.0,
            },
            Devices =
            [
                new DeviceConfig
                {
                    Id = "hw-light",
                    Name = "GPU Strip",
                    Address = "127.0.0.1",
                    Transport = TransportKind.Lan,
                    LanMode = LanStreamMode.ColorWc,
                    SegmentCount = 1,
                    Brightness = 1.0,
                    Enabled = true,
                    LightingOverride = new LightingSettings
                    {
                        Mode = LightingMode.HardwareMetric,
                        Brightness = 1.0,
                        HardwareMetric = new HardwareMetricSettings
                        {
                            Metric = HardwareMetricKind.CpuLoad,
                            DisplayStyle = HardwareDisplayStyle.WholeLight,
                            LowThreshold = 0,
                            HighThreshold = 100,
                            CriticalPulse = false,
                            ColorRamp =
                            [
                                new GradientStop(0.0, new Rgb(0, 0, 255)),
                                new GradientStop(1.0, new Rgb(255, 0, 0)),
                            ],
                        },
                    },
                },
            ],
        };

        var telemetry = new FakeHardwareTelemetryProvider();
        telemetry.Publish(new HardwareTelemetrySnapshot(45, 20, 5, 30, 40, DateTimeOffset.UtcNow));

        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            CommandPort = lightHw.CommandPort,
            ScanPort = lightHw.ScanPort,
            ListenPort = 0,
            UseMulticast = false,
            UseBroadcast = false,
            CommandSpacing = TimeSpan.Zero,
        });
        lan.Start();

        var capture = new PortableCaptureProvider();
        await using var engine = new SyncEngine(
            capture,
            new LightOutputFactory(lan, null, NullLog.Instance),
            NullLog.Instance,
            telemetry: telemetry);

        engine.Start(config);

        // Wait for initial blue-ish colour (CPU at 5%)
        Assert.True(await WaitUntilAsync(
            () => lightHw.ColorWcFrames.Any(f => f.Color.B > 180 && f.Color.R < 80),
            TimeSpan.FromSeconds(5)));

        // Raise CPU load to 95% — must update live (not frozen by static ambient idle)
        var countBefore = lightHw.ColorWcFrames.Count;
        telemetry.Publish(new HardwareTelemetrySnapshot(45, 20, 95, 30, 40, DateTimeOffset.UtcNow));
        Assert.True(await WaitUntilAsync(
            () => lightHw.ColorWcFrames.Skip(countBefore).Any(f => f.Color.R > 180 && f.Color.B < 80),
            TimeSpan.FromSeconds(5)));

        await engine.StopAsync();
    }

    [Fact]
    public async Task SyncEngine_HardwareMetric_SteadyStateSixDevices128Segments_ParksAndReleasesPrecisionTiming()
    {
        var devices = Enumerable.Range(1, 6).Select(i => new DeviceConfig
        {
            Id = $"hw-strip-{i}",
            Name = $"Strip {i}",
            Address = $"127.0.0.{i}",
            Transport = TransportKind.Lan,
            LanMode = LanStreamMode.Razer,
            SegmentCount = 128,
            MaxFps = 60,
            Brightness = 1.0,
            Enabled = true,
        }).ToList();

        var config = new AppConfig
        {
            Capture = new CaptureSettings { TargetFps = 60 },
            Lighting = new LightingSettings
            {
                Mode = LightingMode.HardwareMetric,
                Brightness = 1.0,
                HardwareMetric = new HardwareMetricSettings
                {
                    Metric = HardwareMetricKind.GpuTemperature,
                    DisplayStyle = HardwareDisplayStyle.LevelGauge,
                    LowThreshold = 40,
                    HighThreshold = 85,
                    CriticalPulse = true,
                },
            },
            Devices = devices,
        };

        var telemetry = new FakeHardwareTelemetryProvider();
        telemetry.Publish(new HardwareTelemetrySnapshot(55.0, 40.0, 25.0, 50.0, 45.0, DateTimeOffset.UtcNow));

        var timing = new CountingPrecisionTiming();
        var outputs = new Dictionary<string, RecordingLightOutput>();
        await using var engine = new SyncEngine(
            new PortableCaptureProvider(),
            d =>
            {
                var output = new RecordingLightOutput(d);
                outputs[d.Id] = output;
                return output;
            },
            NullLog.Instance,
            timing,
            telemetry);

        engine.Start(config);

        Assert.True(await WaitUntilAsync(() => timing.ActiveCount == 0, TimeSpan.FromSeconds(5)));
        Assert.All(outputs.Values, o => Assert.Equal(128, o.LastFrame.Length));

        // Sample over 1 second while parked: ~4 loops/s (250 ms HiddenSnapshotInterval) and 0 ProcessLinear calls.
        var loopsAtPark = engine.LoopIterationCount;
        var processLinearAtPark = engine.LightingProcessLinearCount;
        await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        var loopsDelta = engine.LoopIterationCount - loopsAtPark;
        var processLinearDelta = engine.LightingProcessLinearCount - processLinearAtPark;

        Assert.Equal(0, timing.ActiveCount);
        Assert.Equal(0, processLinearDelta);
        Assert.InRange(loopsDelta, 2, 6);

        await engine.StopAsync();
        Assert.Equal(0, telemetry.SubscriberCount);
    }

    [Fact]
    public async Task SyncEngine_HardwareMetric_WakesOnUpdated_BlendsToSettle_ThenParksAgain()
    {
        var config = CreateSingleDeviceHardwareMetricConfig(
            HardwareMetricKind.GpuTemperature,
            lowThreshold: 40,
            highThreshold: 85,
            criticalPulse: false);

        var telemetry = new FakeHardwareTelemetryProvider();
        telemetry.Publish(new HardwareTelemetrySnapshot(40.0, 10.0, 10.0, 20.0, 20.0, DateTimeOffset.UtcNow));

        var timing = new CountingPrecisionTiming();
        RecordingLightOutput? output = null;
        await using var engine = new SyncEngine(
            new PortableCaptureProvider(),
            d => output = new RecordingLightOutput(d),
            NullLog.Instance,
            timing,
            telemetry);

        engine.Start(config);
        Assert.Equal(1, telemetry.SubscriberCount);

        // Initial blue reading settles and parks.
        Assert.True(await WaitUntilAsync(
            () => timing.ActiveCount == 0 && output is { LastFrame: [{ B: > 200, R: < 30 }] },
            TimeSpan.FromSeconds(5)));

        var beginCountBeforeWake = timing.BeginCount;
        var processLinearBeforeWake = engine.LightingProcessLinearCount;

        // Publish hot reading via Updated: wakes immediately, reacquires precision timing, blends to red, and re-parks.
        telemetry.Publish(new HardwareTelemetrySnapshot(85.0, 90.0, 50.0, 60.0, 50.0, DateTimeOffset.UtcNow));

        Assert.True(await WaitUntilAsync(
            () => output is { LastFrame: [{ R: > 200, B: < 30 }] },
            TimeSpan.FromSeconds(5)));
        Assert.True(timing.BeginCount > beginCountBeforeWake);
        Assert.True(engine.LightingProcessLinearCount > processLinearBeforeWake);

        // Settles and releases precision timing again.
        Assert.True(await WaitUntilAsync(() => timing.ActiveCount == 0, TimeSpan.FromSeconds(5)));
        var processLinearAfterRepark = engine.LightingProcessLinearCount;
        await Task.Delay(TimeSpan.FromMilliseconds(400), TestContext.Current.CancellationToken);
        Assert.Equal(0, timing.ActiveCount);
        Assert.Equal(processLinearAfterRepark, engine.LightingProcessLinearCount);

        await engine.StopAsync();
        Assert.Equal(0, telemetry.SubscriberCount);
    }

    [Fact]
    public async Task SyncEngine_HardwareMetric_CriticalPulse_StaysUnparkedAtOrAboveHighThreshold_AndParksWhenCleared()
    {
        var config = CreateSingleDeviceHardwareMetricConfig(
            HardwareMetricKind.GpuTemperature,
            lowThreshold: 40,
            highThreshold: 85,
            criticalPulse: true);

        var telemetry = new FakeHardwareTelemetryProvider();
        telemetry.Publish(new HardwareTelemetrySnapshot(50.0, 20.0, 20.0, 20.0, 20.0, DateTimeOffset.UtcNow));

        var timing = new CountingPrecisionTiming();
        await using var engine = new SyncEngine(
            new PortableCaptureProvider(),
            d => new RecordingLightOutput(d),
            NullLog.Instance,
            timing,
            telemetry);

        engine.Start(config);

        // Below HighThreshold: parks cleanly.
        Assert.True(await WaitUntilAsync(() => timing.ActiveCount == 0, TimeSpan.FromSeconds(5)));

        // Cross HighThreshold with CriticalPulse enabled: wakes and stays unparked with continuous animation.
        telemetry.Publish(new HardwareTelemetrySnapshot(86.0, 95.0, 60.0, 70.0, 50.0, DateTimeOffset.UtcNow));
        Assert.True(await WaitUntilAsync(() => timing.ActiveCount == 1, TimeSpan.FromSeconds(5)));

        var processLinearDuringPulse = engine.LightingProcessLinearCount;
        Assert.True(await WaitUntilAsync(
            () => engine.LightingProcessLinearCount >= processLinearDuringPulse + 6,
            TimeSpan.FromSeconds(2)));
        Assert.Equal(1, timing.ActiveCount);

        // Drop below HighThreshold: blends back and parks again.
        telemetry.Publish(new HardwareTelemetrySnapshot(60.0, 40.0, 30.0, 40.0, 40.0, DateTimeOffset.UtcNow));
        Assert.True(await WaitUntilAsync(() => timing.ActiveCount == 0, TimeSpan.FromSeconds(5)));

        // Re-enter CriticalPulse, then disable CriticalPulse via UpdateConfig: must park again.
        telemetry.Publish(new HardwareTelemetrySnapshot(90.0, 99.0, 70.0, 80.0, 60.0, DateTimeOffset.UtcNow));
        Assert.True(await WaitUntilAsync(() => timing.ActiveCount == 1, TimeSpan.FromSeconds(5)));

        var updated = config.Clone();
        updated.Lighting.HardwareMetric.CriticalPulse = false;
        engine.UpdateConfig(updated);
        Assert.True(await WaitUntilAsync(() => timing.ActiveCount == 0, TimeSpan.FromSeconds(5)));

        await engine.StopAsync();
    }

    [Fact]
    public async Task SyncEngine_HardwareMetric_UpdateConfigWhileParked_InvalidatesCacheAndRendersImmediately()
    {
        var config = CreateSingleDeviceHardwareMetricConfig(
            HardwareMetricKind.GpuTemperature,
            lowThreshold: 40,
            highThreshold: 85,
            criticalPulse: false);

        var telemetry = new FakeHardwareTelemetryProvider();
        telemetry.Publish(new HardwareTelemetrySnapshot(62.5, 40.0, 30.0, 40.0, 40.0, DateTimeOffset.UtcNow));

        var timing = new CountingPrecisionTiming();
        RecordingLightOutput? output = null;
        await using var engine = new SyncEngine(
            new PortableCaptureProvider(),
            d => output = new RecordingLightOutput(d),
            NullLog.Instance,
            timing,
            telemetry);

        engine.Start(config);
        Assert.True(await WaitUntilAsync(() => timing.ActiveCount == 0 && output is { LastFrame.Length: 1 }, TimeSpan.FromSeconds(5)));
        var midColor = output!.LastFrame[0];

        // Change thresholds via UpdateConfig so 62.5C is now at HighThreshold (red) and brightness is updated.
        var updated = config.Clone();
        updated.Lighting.HardwareMetric.LowThreshold = 20;
        updated.Lighting.HardwareMetric.HighThreshold = 60;
        updated.Lighting.Brightness = 0.8;
        engine.UpdateConfig(updated);

        Assert.True(await WaitUntilAsync(
            () => output.LastFrame.Length == 1 && output.LastFrame[0] != midColor && output.LastFrame[0].R > 150 && output.LastFrame[0].B < 30,
            TimeSpan.FromSeconds(5)));
        Assert.True(await WaitUntilAsync(() => timing.ActiveCount == 0, TimeSpan.FromSeconds(5)));

        await engine.StopAsync();
    }

    [Fact]
    public async Task SyncEngine_HardwareMetric_SilentCurrentUpdateWithoutEvent_DetectedOnParkedWake()
    {
        var config = CreateSingleDeviceHardwareMetricConfig(
            HardwareMetricKind.CpuLoad,
            lowThreshold: 0,
            highThreshold: 100,
            criticalPulse: false);

        var telemetry = new FakeHardwareTelemetryProvider();
        telemetry.Publish(new HardwareTelemetrySnapshot(45.0, 20.0, 5.0, 30.0, 40.0, DateTimeOffset.UtcNow));

        var timing = new CountingPrecisionTiming();
        RecordingLightOutput? output = null;
        await using var engine = new SyncEngine(
            new PortableCaptureProvider(),
            d => output = new RecordingLightOutput(d),
            NullLog.Instance,
            timing,
            telemetry);

        engine.Start(config);
        Assert.True(await WaitUntilAsync(
            () => timing.ActiveCount == 0 && output is { LastFrame: [{ B: > 180, R: < 80 }] },
            TimeSpan.FromSeconds(5)));

        // Update Current without raising Updated: the 250 ms parked wake must detect the new snapshot reference.
        telemetry.SetCurrentWithoutEvent(new HardwareTelemetrySnapshot(45.0, 20.0, 95.0, 30.0, 40.0, DateTimeOffset.UtcNow));

        Assert.True(await WaitUntilAsync(
            () => output is { LastFrame: [{ R: > 180, B: < 80 }] },
            TimeSpan.FromSeconds(5)));
        Assert.True(await WaitUntilAsync(() => timing.ActiveCount == 0, TimeSpan.FromSeconds(5)));

        await engine.StopAsync();
    }

    [Fact]
    public async Task SyncEngine_HardwareMetric_DisconnectedTelemetry_HoldsUnparkedThenFallsBackAndParks()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var log = new RecordingLog();
        var config = CreateSingleDeviceHardwareMetricConfig(
            HardwareMetricKind.GpuTemperature,
            lowThreshold: 40,
            highThreshold: 85,
            criticalPulse: false);

        var telemetry = new FakeHardwareTelemetryProvider();
        telemetry.Publish(new HardwareTelemetrySnapshot(85.0, 90.0, 40.0, 70.0, 50.0, clock.GetUtcNow()));

        var timing = new CountingPrecisionTiming();
        RecordingLightOutput? output = null;
        await using var engine = new SyncEngine(
            new PortableCaptureProvider(),
            d => output = new RecordingLightOutput(d),
            log,
            timing,
            telemetry)
        {
            TimeProvider = clock,
            Sleep = _ => Thread.Sleep(5),
        };

        engine.Start(config);

        // Advance manual clock slightly while settling initial red reading so ColorProcessor settles and parks.
        Assert.True(await WaitUntilAsync(() =>
        {
            clock.Advance(TimeSpan.FromMilliseconds(50));
            return timing.ActiveCount == 0 && output is { LastFrame: [{ R: > 200, B: < 30 }] };
        }, TimeSpan.FromSeconds(5)));

        // Disconnect telemetry: must wake, hold red for <= 5 s, and stay unparked during the hold.
        telemetry.Publish(HardwareTelemetrySnapshot.Unavailable);
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.True(await WaitUntilAsync(() => timing.ActiveCount == 1, TimeSpan.FromSeconds(5)));
        Assert.True(output is { LastFrame: [{ R: > 200, B: < 30 }] });
        Assert.DoesNotContain(log.Warnings, w => w.Contains("Hardware sensor", StringComparison.OrdinalIgnoreCase));

        // Advance past 5-second hold: falls back to LowThreshold (blue), logs once, settles, and parks again.
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.True(await WaitUntilAsync(() =>
        {
            clock.Advance(TimeSpan.FromMilliseconds(100));
            return timing.ActiveCount == 0 && output is { LastFrame: [{ B: > 200, R: < 30 }] };
        }, TimeSpan.FromSeconds(5)));

        Assert.Single(log.Warnings, w => w.Contains("Hardware sensor", StringComparison.OrdinalIgnoreCase));

        await engine.StopAsync();
    }

    private static AppConfig CreateSingleDeviceHardwareMetricConfig(
        HardwareMetricKind metric,
        double lowThreshold,
        double highThreshold,
        bool criticalPulse) =>
        new()
        {
            Capture = new CaptureSettings { TargetFps = 60 },
            Lighting = new LightingSettings
            {
                Mode = LightingMode.HardwareMetric,
                Brightness = 1.0,
                HardwareMetric = new HardwareMetricSettings
                {
                    Metric = metric,
                    DisplayStyle = HardwareDisplayStyle.WholeLight,
                    LowThreshold = lowThreshold,
                    HighThreshold = highThreshold,
                    CriticalPulse = criticalPulse,
                    ColorRamp =
                    [
                        new GradientStop(0.0, new Rgb(0, 128, 255)),
                        new GradientStop(1.0, new Rgb(255, 0, 0)),
                    ],
                },
            },
            Devices =
            [
                new DeviceConfig
                {
                    Id = "hw-dev-1",
                    Name = "Desk Lamp",
                    Address = "127.0.0.1",
                    Transport = TransportKind.Lan,
                    LanMode = LanStreamMode.ColorWc,
                    SegmentCount = 1,
                    MaxFps = 60,
                    Brightness = 1.0,
                    Enabled = true,
                },
            ],
        };

    private static async Task<bool> WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (predicate())
            {
                return true;
            }

            await Task.Delay(25);
        }

        return predicate();
    }

    private sealed class CountingPrecisionTiming : IPrecisionTiming
    {
        private int _beginCount;
        private int _activeCount;

        public int BeginCount => Volatile.Read(ref _beginCount);

        public int ActiveCount => Volatile.Read(ref _activeCount);

        public IDisposable Begin()
        {
            Interlocked.Increment(ref _beginCount);
            Interlocked.Increment(ref _activeCount);
            return new Period(this);
        }

        private sealed class Period(CountingPrecisionTiming owner) : IDisposable
        {
            private int _disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    Interlocked.Decrement(ref owner._activeCount);
                }
            }
        }
    }

    private sealed class FakeHardwareTelemetryProvider : IHardwareTelemetryProvider
    {
        private volatile HardwareTelemetrySnapshot _current = HardwareTelemetrySnapshot.Unavailable;
        private Action<HardwareTelemetrySnapshot>? _updated;
        private int _subscriberCount;

        public bool ThrowOnRead { get; set; }

        public int SubscriberCount => Volatile.Read(ref _subscriberCount);

        public HardwareTelemetrySnapshot Current =>
            ThrowOnRead ? throw new InvalidOperationException("Simulated telemetry failure") : _current;

        public event Action<HardwareTelemetrySnapshot>? Updated
        {
            add
            {
                _updated += value;
                if (value is not null)
                {
                    Interlocked.Increment(ref _subscriberCount);
                }
            }
            remove
            {
                _updated -= value;
                if (value is not null)
                {
                    Interlocked.Decrement(ref _subscriberCount);
                }
            }
        }

        public bool IsMetricSupported(HardwareMetricKind metric) => true;

        public string? GetUnavailableReason(HardwareMetricKind metric) => null;

        public void Publish(HardwareTelemetrySnapshot snapshot)
        {
            _current = snapshot;
            _updated?.Invoke(snapshot);
        }

        public void SetCurrentWithoutEvent(HardwareTelemetrySnapshot snapshot)
        {
            _current = snapshot;
        }

        public void Dispose()
        {
        }
    }

    private sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public void Advance(TimeSpan delta) => _now += delta;

        public override DateTimeOffset GetUtcNow() => _now;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _now.UtcTicks;
    }

    private sealed class RecordingLog : ILog
    {
        public List<string> Warnings { get; } = [];

        public void Write(LogLevel level, string category, string message, Exception? error = null)
        {
            if (level == LogLevel.Warning)
            {
                Warnings.Add($"[{category}] {message}");
            }
        }
    }

    private sealed class RecordingLightOutput(DeviceConfig device) : ILightOutput
    {
        public Rgb[] LastFrame { get; private set; } = [];

        public DeviceConfig Device => device;

        public OutputState State => OutputState.Running;

        public string Status => "Running";

        public double FramesPerSecond => 30;

        public double PacketsPerSecond => 30;

        public event EventHandler<string>? AddressChanged
        {
            add { }
            remove { }
        }

        public void Start()
        {
        }

        public void Submit(ReadOnlySpan<Rgb> colors, int kelvin = 0, int brightnessPercent = 0)
        {
            LastFrame = colors.ToArray();
        }

        public void UpdateSettings(DeviceConfig updated)
        {
        }

        public Task StopAsync() => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
