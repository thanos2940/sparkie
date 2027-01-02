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
    public void NullHardwareTelemetryProvider_ReportsUnavailableHealth_PlainLanguageCopy_AndSafeReprobe()
    {
        var provider = NullHardwareTelemetryProvider.Instance;
        Assert.Equal(TimeSpan.FromSeconds(5), HardwareTelemetrySnapshot.StallThreshold);
        foreach (var metric in Enum.GetValues<HardwareMetricKind>())
        {
            Assert.False(provider.IsMetricSupported(metric));
            Assert.Equal(HardwareMetricHealth.Unavailable, provider.GetMetricHealth(metric));
            var reason = provider.GetUnavailableReason(metric);
            Assert.False(string.IsNullOrWhiteSpace(reason));
            Assert.DoesNotContain("NVML", reason, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ADL", reason, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("DXGI", reason, StringComparison.OrdinalIgnoreCase);
        }

        provider.Reprobe();
        Assert.Equal(HardwareTelemetrySnapshot.Unavailable, provider.Current);
    }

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
    public void HardwareMetricRenderer_LevelGauge_MatchesPerSegmentSampleLinearRgbBitForBit()
    {
        List<(string Name, List<GradientStop> Stops)> cases =
        [
            ("empty", []),
            ("single", [new(0.42, new Rgb(120, 210, 60))]),
            (
                "three-stop",
                [
                    new(0.0, new Rgb(255, 0, 0)),
                    new(0.5, new Rgb(0, 255, 0)),
                    new(1.0, new Rgb(0, 0, 255)),
                ]
            ),
            (
                "four-stop",
                [
                    new(0.00, new Rgb(26, 189, 255)),
                    new(0.35, new Rgb(16, 185, 129)),
                    new(0.70, new Rgb(245, 158, 11)),
                    new(1.00, new Rgb(239, 68, 68)),
                ]
            ),
            (
                "six-stop",
                [
                    new(0.00, new Rgb(30, 64, 175)),
                    new(0.20, new Rgb(14, 165, 233)),
                    new(0.40, new Rgb(16, 185, 129)),
                    new(0.60, new Rgb(234, 179, 8)),
                    new(0.80, new Rgb(249, 115, 22)),
                    new(1.00, new Rgb(220, 38, 38)),
                ]
            ),
            (
                "eight-stop",
                [
                    new(0.00, new Rgb(255, 20, 20)),
                    new(0.14, new Rgb(255, 160, 0)),
                    new(0.28, new Rgb(240, 230, 30)),
                    new(0.42, new Rgb(30, 210, 80)),
                    new(0.57, new Rgb(0, 190, 220)),
                    new(0.71, new Rgb(40, 90, 255)),
                    new(0.85, new Rgb(160, 40, 240)),
                    new(1.00, new Rgb(255, 40, 150)),
                ]
            ),
            (
                "over-max-ten-stop",
                [
                    new(0.00, new Rgb(255, 0, 0)),
                    new(0.11, new Rgb(255, 128, 0)),
                    new(0.22, new Rgb(255, 255, 0)),
                    new(0.33, new Rgb(128, 255, 0)),
                    new(0.44, new Rgb(0, 255, 0)),
                    new(0.55, new Rgb(0, 255, 128)),
                    new(0.66, new Rgb(0, 255, 255)),
                    new(0.77, new Rgb(0, 128, 255)),
                    new(0.88, new Rgb(0, 0, 255)),
                    new(1.00, new Rgb(128, 0, 255)),
                ]
            ),
            (
                "unsorted",
                [
                    new(0.85, new Rgb(30, 144, 255)),
                    new(0.10, new Rgb(255, 99, 71)),
                    new(0.50, new Rgb(60, 179, 113)),
                    new(0.30, new Rgb(238, 130, 238)),
                ]
            ),
            (
                "non-finite",
                [
                    new(double.NaN, new Rgb(255, 80, 40)),
                    new(double.PositiveInfinity, new Rgb(40, 200, 120)),
                    new(double.NegativeInfinity, new Rgb(60, 90, 255)),
                ]
            ),
        ];

        foreach (var preset in HardwareMetricRenderer.RampPresets)
        {
            cases.Add((preset.Id, [.. preset.Stops]));
        }

        int[] segmentCounts = [1, 15, 60, 128];
        (string Label, double Reading, bool CriticalPulse, double Elapsed)[] scenarios =
        [
            ("zero-fill", 0.0, false, 0.0),
            ("below-low", -10.0, false, 0.0),
            ("partial-tip", 37.3, false, 0.0),
            ("full-fill", 100.0, false, 0.0),
            ("critical-peak", 100.0, true, 0.2),
            ("critical-trough", 105.0, true, 0.6),
        ];

        var actual = new Vector3[128];

        foreach (var (name, stops) in cases)
        {
            var stopSpan = stops.Count > 0
                ? System.Runtime.InteropServices.CollectionsMarshal.AsSpan(stops)
                : ReadOnlySpan<GradientStop>.Empty;

            foreach (var (label, reading, criticalPulse, elapsed) in scenarios)
            {
                var settings = new HardwareMetricSettings
                {
                    Metric = HardwareMetricKind.CpuLoad,
                    DisplayStyle = HardwareDisplayStyle.LevelGauge,
                    LowThreshold = 0,
                    HighThreshold = 100,
                    CriticalPulse = criticalPulse,
                    ColorRamp = stops,
                };

                // Empty destination must be a safe no-op.
                HardwareMetricRenderer.Render(Span<Vector3>.Empty, settings, reading, elapsed);

                var normalized = HardwareMetricRenderer.NormalizeReading(reading, settings.LowThreshold, settings.HighThreshold);
                var pulse = HardwareMetricRenderer.ComputePulseScale(criticalPulse, reading, settings.HighThreshold, elapsed);

                foreach (var n in segmentCounts)
                {
                    var dst = actual.AsSpan(0, n);
                    dst.Fill(new Vector3(9f, 9f, 9f));
                    HardwareMetricRenderer.Render(dst, settings, reading, elapsed);

                    if (n == 1)
                    {
                        var expected = LightingGradients.SampleLinearRgb(stopSpan, normalized) * pulse;
                        AssertBitIdentical(expected, dst[0], name, label, n, 0);
                        continue;
                    }

                    var fillSegments = normalized * n;
                    var denom = n - 1.0;
                    for (var i = 0; i < n; i++)
                    {
                        var segmentFill = (float)Math.Clamp(fillSegments - i, 0.0, 1.0);
                        var expected = segmentFill <= 0f
                            ? Vector3.Zero
                            : LightingGradients.SampleLinearRgb(stopSpan, i / denom) * (segmentFill * pulse);
                        AssertBitIdentical(expected, dst[i], name, label, n, i);
                    }
                }
            }
        }

        static void AssertBitIdentical(Vector3 expected, Vector3 got, string rampName, string scenario, int segmentCount, int index)
        {
            Assert.True(
                BitConverter.SingleToInt32Bits(expected.X) == BitConverter.SingleToInt32Bits(got.X)
                && BitConverter.SingleToInt32Bits(expected.Y) == BitConverter.SingleToInt32Bits(got.Y)
                && BitConverter.SingleToInt32Bits(expected.Z) == BitConverter.SingleToInt32Bits(got.Z),
                $"Bit mismatch for '{rampName}' ({scenario}, n={segmentCount}, i={index}): got {got}, expected {expected}.");
        }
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
    public async Task DemandGatedTelemetryPoller_DoesNotInitOrPollWithoutLeases_AndRefCountsConcurrently()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new SimulatedClock();
        var initCalls = 0;
        var pollCalls = 0;
        var cleanupCalls = 0;
        var interval = TimeSpan.FromMilliseconds(750);

        using var poller = new DemandGatedTelemetryPoller(
            NullLog.Instance,
            initializeLocked: () => initCalls++,
            pollLocked: _ => new TelemetryPollResult(
                new HardwareTelemetrySnapshot(55, 25, ++pollCalls, 40, 50, DateTimeOffset.UnixEpoch),
                NeedsPrimingFollowUp: false),
            cleanupLocked: () => cleanupCalls++,
            pollInterval: interval,
            primingFollowUpDelay: TimeSpan.FromMilliseconds(200),
            clock);

        // Idle with zero leases: no init, no ticks, no timer armed.
        clock.Move(TimeSpan.FromMinutes(1));
        clock.FireDue();
        Assert.False(poller.IsInitialized);
        Assert.Equal(0, initCalls);
        Assert.Equal(0, pollCalls);
        Assert.Equal(0, clock.Armed);

        // Concurrent lease acquisition from multiple threads.
        const int consumerCount = 8;
        var leases = await Task.WhenAll(Enumerable.Range(0, consumerCount).Select(_ =>
            Task.Run(() => poller.AcquireLease(), ct)));
        Assert.Equal(consumerCount, poller.ActiveLeaseCount);

        // The first poll is due at once, the next ones at the interval.
        clock.FireDue();
        Assert.True(poller.IsInitialized);
        Assert.Equal((1, 1), (initCalls, pollCalls));
        clock.Move(interval - TimeSpan.FromMilliseconds(1));
        clock.FireDue();
        Assert.Equal(1, pollCalls);
        clock.Move(TimeSpan.FromMilliseconds(1));
        clock.FireDue();
        Assert.Equal((1, 2), (initCalls, pollCalls));
        Assert.Equal(2.0, poller.Current.CpuLoadPercent);

        // Idempotent disposal on one lease must only decrement once.
        leases[0].Dispose();
        leases[0].Dispose();
        leases[0].Dispose();
        Assert.Equal(consumerCount - 1, poller.ActiveLeaseCount);

        // Releasing the rest concurrently stops the timer.
        await Task.WhenAll(leases.Skip(1).Select(l => Task.Run(l.Dispose, ct)));
        Assert.Equal(0, poller.ActiveLeaseCount);
        Assert.Equal(0, clock.Armed);
        clock.Move(TimeSpan.FromMinutes(1));
        clock.FireDue();
        Assert.Equal(2, pollCalls);

        // A new lease polls right away without opening the sensors again.
        using (poller.AcquireLease())
        {
            clock.FireDue();
            Assert.Equal((1, 3), (initCalls, pollCalls));
        }

        poller.Dispose();
        Assert.Equal(1, cleanupCalls);

        // Acquiring after Dispose returns a no-op lease and does not throw or poll.
        using var postDisposeLease = poller.AcquireLease();
        Assert.Equal(0, poller.ActiveLeaseCount);
    }

    [Fact]
    public void DemandGatedTelemetryPoller_SchedulesSinglePrimingFollowUp_WhenFirstTickNeedsPriming()
    {
        var clock = new SimulatedClock();
        var pollCalls = 0;
        var updates = 0;

        using var poller = new DemandGatedTelemetryPoller(
            NullLog.Instance,
            initializeLocked: () => { },
            pollLocked: justInitialized =>
            {
                pollCalls++;
                return new TelemetryPollResult(
                    new HardwareTelemetrySnapshot(60, null, justInitialized ? null : 42.0, 30, 50, DateTimeOffset.UnixEpoch),
                    NeedsPrimingFollowUp: justInitialized);
            },
            cleanupLocked: () => { },
            pollInterval: TimeSpan.FromSeconds(30),
            primingFollowUpDelay: TimeSpan.FromMilliseconds(50),
            clock);
        poller.Updated += _ => updates++;

        using var lease = poller.AcquireLease();
        clock.FireDue();
        Assert.Null(poller.Current.CpuLoadPercent);

        // Even though pollInterval is 30 s, the 50 ms priming follow-up must deliver the second reading promptly.
        clock.Move(TimeSpan.FromMilliseconds(50));
        clock.FireDue();
        Assert.Equal(42.0, poller.Current.CpuLoadPercent);
        Assert.Equal((2, 2), (pollCalls, updates));

        // It then goes back to the long interval and does not keep firing at 50 ms.
        clock.Move(TimeSpan.FromSeconds(29));
        clock.FireDue();
        Assert.Equal(2, pollCalls);
        clock.Move(TimeSpan.FromSeconds(1));
        clock.FireDue();
        Assert.Equal(3, pollCalls);
    }

    [Fact]
    public void DemandGatedTelemetryPoller_Reprobe_ReopensSensors_PublishesOnce_AndKeepsPolling()
    {
        var clock = new SimulatedClock();
        var calls = new List<string>();
        var updates = new List<HardwareTelemetrySnapshot>();
        var poller = new DemandGatedTelemetryPoller(
            NullLog.Instance,
            initializeLocked: () => calls.Add("init"),
            pollLocked: first =>
            {
                calls.Add("poll");
                return new TelemetryPollResult(HardwareTelemetrySnapshot.Unavailable with { RamUsagePercent = calls.Count }, first);
            },
            cleanupLocked: () => calls.Add("cleanup"),
            pollInterval: TimeSpan.FromSeconds(1),
            primingFollowUpDelay: TimeSpan.FromMilliseconds(200),
            clock);
        poller.Updated += updates.Add;

        // Without a lease it still answers, but doesn't start polling.
        poller.Reprobe();
        Assert.Equal(["init", "poll"], calls);
        Assert.Equal(0, clock.Armed);

        using var lease = poller.AcquireLease();
        clock.FireDue();
        calls.Clear();
        updates.Clear();
        poller.Reprobe();
        Assert.Equal(["cleanup", "init", "poll"], calls);
        Assert.Same(poller.Current, Assert.Single(updates));

        // The reopened rate counters get their short follow-up again.
        clock.Move(TimeSpan.FromMilliseconds(200));
        clock.FireDue();
        Assert.Equal(["cleanup", "init", "poll", "poll"], calls);

        poller.Dispose();
        calls.Clear();
        poller.Reprobe();
        Assert.Empty(calls);
    }

    [Fact]
    public void HealthTracker_TellsWarmingUpFromStalled_AndForgivesPausedPolling()
    {
        var clock = new SimulatedClock();
        var tracker = new HardwareMetricHealthTracker(clock);
        var ramOnly = HardwareTelemetrySnapshot.Unavailable with { RamUsagePercent = 40 };
        tracker.Reset();

        HardwareMetricHealth Poll(HardwareTelemetrySnapshot snapshot, double seconds)
        {
            clock.Move(TimeSpan.FromSeconds(seconds));
            tracker.Observe(snapshot);
            return tracker.GetHealth(HardwareMetricKind.GpuTemperature, snapshot);
        }

        Assert.Equal(HardwareMetricHealth.WarmingUp, Poll(ramOnly, 2.5));
        Assert.Equal(HardwareMetricHealth.WarmingUp, Poll(ramOnly, 2.5));
        Assert.Equal(HardwareMetricHealth.Stalled, Poll(ramOnly, 1));
        Assert.Equal(HardwareMetricHealth.Live, tracker.GetHealth(HardwareMetricKind.RamUsage, ramOnly));
        Assert.Equal(HardwareMetricHealth.Live, Poll(ramOnly with { GpuTemperatureC = 50 }, 1));
        Assert.Equal(HardwareMetricHealth.WarmingUp, Poll(ramOnly, 4));
        Assert.Equal(HardwareMetricHealth.Stalled, Poll(ramOnly, 4));

        // Nobody polled for an hour: the sensor gets a new chance instead of being reported as stalled.
        Assert.Equal(HardwareMetricHealth.WarmingUp, Poll(ramOnly, 3600));

        // Reopening the sensors does the same.
        Poll(ramOnly, 4);
        Assert.Equal(HardwareMetricHealth.Stalled, Poll(ramOnly, 4));
        tracker.Reset();
        Assert.Equal(HardwareMetricHealth.WarmingUp, tracker.GetHealth(HardwareMetricKind.GpuTemperature, ramOnly));
    }

    [Fact]
    public void GpuEngineLoad_AddsProcessesPerEngine_ButReportsTheBusiestEngineOfOneCard()
    {
        var load = new GpuEngineLoad();
        Assert.Null(load.GetBusiest(null));

        var discrete = GpuEngineLoad.CombineLuid(0, 0xC2E4);
        var integrated = GpuEngineLoad.CombineLuid(0, 0xD001);
        Assert.True(load.Add("pid_10_luid_0x00000000_0x0000C2E4_phys_0_eng_0_engtype_3D", 20));
        Assert.True(load.Add("pid_11_luid_0x00000000_0x0000C2E4_phys_0_eng_0_engtype_3D", 15));
        Assert.True(load.Add("pid_10_luid_0x00000000_0x0000C2E4_phys_0_eng_1_engtype_Copy", 30));
        Assert.True(load.Add("pid_10_luid_0x00000000_0x0000C2E4_phys_0_eng_5_engtype_VideoDecode", 25));
        Assert.True(load.Add("pid_10_luid_0x00000000_0x0000D001_phys_0_eng_0_engtype_3D", 60));
        Assert.False(load.Add("_Total", 100));
        Assert.False(load.Add("pid_10_luid_0x00000000_0x0000C2E4_phys_0_eng_0_engtype_3D", double.NaN));

        Assert.Equal(35.0, load.GetBusiest(discrete));
        Assert.Equal(60.0, load.GetBusiest(integrated));
        Assert.Equal(60.0, load.GetBusiest(null));
        Assert.Equal(60.0, load.GetBusiest(GpuEngineLoad.CombineLuid(0, 0x1)));

        // An idle preferred card is idle, whatever the other one does.
        load.Reset();
        load.Add("pid_10_luid_0x00000000_0x0000C2E4_phys_0_eng_0_engtype_3D", 0);
        load.Add("pid_10_luid_0x00000000_0x0000D001_phys_0_eng_0_engtype_3D", 60);
        Assert.Equal(0.0, load.GetBusiest(discrete));

        // Rounding across processes can add up to slightly more than a full engine; many engines must still fit.
        load.Reset();
        for (var engine = 0; engine < 100; engine++)
        {
            load.Add($"pid_10_luid_0x00000000_0x0000C2E4_phys_0_eng_{engine}_engtype_3D", engine);
            load.Add($"pid_11_luid_0x00000000_0x0000C2E4_phys_0_eng_{engine}_engtype_3D", 2);
        }

        Assert.Equal(100.0, load.GetBusiest(discrete));
    }

    [Theory]
    [InlineData(0u, true)]
    [InlineData(1u, true)]
    [InlineData(0x800007D0u, false)]
    [InlineData(0xC0000BBAu, false)]
    public void PdhCounterStatus_AcceptsValidAndNewData(uint status, bool usable) =>
        Assert.Equal(usable, PdhCounterStatus.IsUsable(status));

    [Fact]
    public void DeviceSlot_HardwareMetric_WaitsForFirstReading_BeforeReportingAMissingSensor()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var log = new RecordingLog();
        var provider = new FakeHardwareTelemetryProvider();
        var config = CreateSingleDeviceHardwareMetricConfig(HardwareMetricKind.GpuTemperature, 40, 85, criticalPulse: false);
        var device = config.Devices[0];
        var slot = new SyncEngine.DeviceSlot(device, new RecordingLightOutput(device), device.Id, [device.Id]);
        var slotConfig = SyncEngine.DeviceSlot.SlotConfig.For(device, null, config.Lighting, null);
        long count = 0;

        // Sensors start with the lights, so the first reading is always a little late. That isn't worth a warning.
        for (var i = 0; i < 5; i++)
        {
            Assert.False(slot.ProcessLighting(slotConfig, 1.0, i, 0.0, null, null, provider, clock, log, null, ref count));
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.Empty(log.Warnings);
        clock.Advance(TimeSpan.FromSeconds(1));
        slot.ProcessLighting(slotConfig, 1.0, 6.0, 0.0, null, null, provider, clock, log, null, ref count);
        slot.ProcessLighting(slotConfig, 1.0, 7.0, 0.0, null, null, provider, clock, log, null, ref count);
        Assert.Single(log.Warnings);
    }

    [Fact]
    public async Task DemandGatedTelemetryPoller_DisposeDuringActiveTick_DoesNotDeadlockAndDoesNotBlockLeases()
    {
        var ct = TestContext.Current.CancellationToken;
        using var tickEnteredNative = new ManualResetEventSlim(false);
        using var allowTickToFinish = new ManualResetEventSlim(false);
        var cleanupStartedWhileInNative = false;
        var inNative = 0;
        var cleanupCalls = 0;

        var poller = new DemandGatedTelemetryPoller(
            NullLog.Instance,
            initializeLocked: () => { },
            pollLocked: _ =>
            {
                Interlocked.Exchange(ref inNative, 1);
                tickEnteredNative.Set();
                allowTickToFinish.Wait(TimeSpan.FromSeconds(5), ct);
                Interlocked.Exchange(ref inNative, 0);
                return new TelemetryPollResult(
                    new HardwareTelemetrySnapshot(61, 40, 30, 20, 50, DateTimeOffset.UtcNow),
                    NeedsPrimingFollowUp: false);
            },
            cleanupLocked: () =>
            {
                if (Volatile.Read(ref inNative) != 0)
                {
                    cleanupStartedWhileInNative = true;
                }

                Interlocked.Increment(ref cleanupCalls);
            },
            pollInterval: TimeSpan.FromMilliseconds(50),
            primingFollowUpDelay: TimeSpan.FromMilliseconds(20));

        var lease1 = poller.AcquireLease();
        Assert.True(tickEnteredNative.Wait(TimeSpan.FromSeconds(5), ct));

        // While _nativeGate is held by OnTimerTick, AcquireLease() and lease.Dispose() must NOT block.
        var lease2 = poller.AcquireLease();
        Assert.Equal(2, poller.ActiveLeaseCount);
        lease2.Dispose();
        Assert.Equal(1, poller.ActiveLeaseCount);

        // Start Dispose() concurrently while OnTimerTick still holds _nativeGate.
        var disposeTask = Task.Run(poller.Dispose, ct);
        await Task.Delay(40, ct);
        Assert.Equal(0, Volatile.Read(ref cleanupCalls));

        // Release native tick; Dispose() should complete cleanly after cleanup runs.
        allowTickToFinish.Set();
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
        lease1.Dispose();

        Assert.False(cleanupStartedWhileInNative);
        Assert.Equal(1, Volatile.Read(ref cleanupCalls));
    }

    [Fact]
    public async Task SyncEngine_AcquiresTelemetryLeaseOnlyForHardwareMetric_AndReleasesOnModeSwitchAndStop()
    {
        using var light = new FakeGoveeLanDevice(0, "H6008");
        var telemetry = new LeaseTrackingHardwareTelemetryProvider();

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
                    Id = "dev-1",
                    Name = "Desk Strip",
                    Address = "127.0.0.1",
                    Transport = TransportKind.Lan,
                    LanMode = LanStreamMode.ColorWc,
                    SegmentCount = 1,
                    Brightness = 1.0,
                    Enabled = true,
                },
            ],
        };

        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            CommandPort = light.CommandPort,
            ScanPort = light.ScanPort,
            ListenPort = 0,
            UseMulticast = false,
            UseBroadcast = false,
            CommandSpacing = TimeSpan.Zero,
        });
        lan.Start();

        await using var engine = new SyncEngine(
            new PortableCaptureProvider(),
            new LightOutputFactory(lan, null, NullLog.Instance),
            NullLog.Instance,
            telemetry: telemetry);

        // Starting in SolidColor must not acquire a telemetry lease.
        engine.Start(config);
        Assert.Equal(0, telemetry.ActiveLeaseCount);
        Assert.Equal(0, telemetry.AcquireCount);

        // Switching to HardwareMetric acquires exactly one lease.
        config.Lighting.Mode = LightingMode.HardwareMetric;
        engine.UpdateConfig(config.Clone());
        Assert.Equal(1, telemetry.ActiveLeaseCount);
        Assert.Equal(1, telemetry.AcquireCount);

        // Redundant config update while still in HardwareMetric keeps the single lease.
        config.Lighting.HardwareMetric.Metric = HardwareMetricKind.CpuLoad;
        engine.UpdateConfig(config.Clone());
        Assert.Equal(1, telemetry.ActiveLeaseCount);
        Assert.Equal(1, telemetry.AcquireCount);

        // Switching back to ScreenSync releases the lease.
        config.Lighting.Mode = LightingMode.ScreenSync;
        engine.UpdateConfig(config.Clone());
        Assert.Equal(0, telemetry.ActiveLeaseCount);

        // Per-device HardwareMetric override acquires a lease, and StopAsync releases it.
        config.Devices[0].LightingOverride = new LightingSettings
        {
            Mode = LightingMode.HardwareMetric,
            Brightness = 1.0,
        };
        engine.UpdateConfig(config.Clone());
        Assert.Equal(1, telemetry.ActiveLeaseCount);

        await engine.StopAsync();
        Assert.Equal(0, telemetry.ActiveLeaseCount);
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

        // Parked loops wait 250 ms each and render nothing. Measured per loop, so a busy test machine only makes it slower.
        var loopsAtPark = engine.LoopIterationCount;
        var processLinearAtPark = engine.LightingProcessLinearCount;
        var parkedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        Assert.True(await WaitUntilAsync(() => engine.LoopIterationCount >= loopsAtPark + 4, TimeSpan.FromSeconds(10)));
        var parkedFor = System.Diagnostics.Stopwatch.GetElapsedTime(parkedAt);

        Assert.Equal(0, timing.ActiveCount);
        Assert.Equal(processLinearAtPark, engine.LightingProcessLinearCount);
        Assert.True(parkedFor > TimeSpan.FromMilliseconds(600), $"Four parked loops took only {parkedFor.TotalMilliseconds:0} ms.");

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
        var loopsAfterRepark = engine.LoopIterationCount;
        Assert.True(await WaitUntilAsync(() => engine.LoopIterationCount >= loopsAfterRepark + 2, TimeSpan.FromSeconds(5)));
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
            TimeSpan.FromSeconds(5)));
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

        public HardwareMetricHealth GetMetricHealth(HardwareMetricKind metric) =>
            _current.HasValidValue(metric) ? HardwareMetricHealth.Live : HardwareMetricHealth.WarmingUp;

        public string? GetUnavailableReason(HardwareMetricKind metric) => null;

        public void Reprobe()
        {
        }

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

    private sealed class LeaseTrackingHardwareTelemetryProvider : IHardwareTelemetryProvider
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

        public bool IsMetricSupported(HardwareMetricKind metric) => true;

        public string? GetUnavailableReason(HardwareMetricKind metric) => null;

        public IDisposable AcquireLease()
        {
            Interlocked.Increment(ref _acquireCount);
            Interlocked.Increment(ref _activeLeases);
            return new TrackedLease(this);
        }

        public void Dispose()
        {
        }

        private sealed class TrackedLease(LeaseTrackingHardwareTelemetryProvider owner) : IDisposable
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
