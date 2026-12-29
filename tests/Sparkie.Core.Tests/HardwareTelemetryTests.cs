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
    public async Task DemandGatedTelemetryPoller_DoesNotInitOrPollWithoutLeases_AndRefCountsConcurrently()
    {
        var ct = TestContext.Current.CancellationToken;
        var initCalls = 0;
        var pollCalls = 0;
        var cleanupCalls = 0;
        using var firstSnapshotReady = new ManualResetEventSlim(false);

        using var poller = new DemandGatedTelemetryPoller(
            NullLog.Instance,
            initializeLocked: () => Interlocked.Increment(ref initCalls),
            pollLocked: _ =>
            {
                var n = Interlocked.Increment(ref pollCalls);
                return new TelemetryPollResult(
                    new HardwareTelemetrySnapshot(55, 25, n, 40, 50, DateTimeOffset.UtcNow),
                    NeedsPrimingFollowUp: false);
            },
            cleanupLocked: () => Interlocked.Increment(ref cleanupCalls),
            pollInterval: TimeSpan.FromMilliseconds(40),
            primingFollowUpDelay: TimeSpan.FromMilliseconds(15));

        poller.Updated += _ => firstSnapshotReady.Set();

        // Idle window with zero leases: no init, no ticks.
        await Task.Delay(120, ct);
        Assert.False(poller.IsInitialized);
        Assert.Equal(0, Volatile.Read(ref initCalls));
        Assert.Equal(0, Volatile.Read(ref pollCalls));
        Assert.Equal(0, poller.ActiveLeaseCount);

        // Concurrent lease acquisition from multiple threads.
        const int consumerCount = 8;
        var leases = await Task.WhenAll(Enumerable.Range(0, consumerCount).Select(_ =>
            Task.Run(() => poller.AcquireLease(), ct)));

        Assert.Equal(consumerCount, poller.ActiveLeaseCount);
        Assert.True(firstSnapshotReady.Wait(TimeSpan.FromSeconds(5), ct));
        Assert.True(poller.IsInitialized);
        Assert.Equal(1, Volatile.Read(ref initCalls));
        Assert.True(Volatile.Read(ref pollCalls) >= 1);

        // Idempotent disposal on one lease must only decrement once.
        leases[0].Dispose();
        leases[0].Dispose();
        leases[0].Dispose();
        Assert.Equal(consumerCount - 1, poller.ActiveLeaseCount);

        // Release remaining leases concurrently.
        await Task.WhenAll(leases.Skip(1).Select(l => Task.Run(l.Dispose, ct)));
        Assert.Equal(0, poller.ActiveLeaseCount);

        // Wait briefly for any in-flight tick to finish, then confirm timer stays paused.
        await Task.Delay(80, ct);
        var pollsAfterPause = Volatile.Read(ref pollCalls);
        await Task.Delay(150, ct);
        Assert.Equal(pollsAfterPause, Volatile.Read(ref pollCalls));

        poller.Dispose();
        Assert.Equal(1, Volatile.Read(ref cleanupCalls));

        // Acquiring after Dispose returns a no-op lease and does not throw or poll.
        using var postDisposeLease = poller.AcquireLease();
        Assert.Equal(0, poller.ActiveLeaseCount);
    }

    [Fact]
    public async Task DemandGatedTelemetryPoller_SchedulesSinglePrimingFollowUp_WhenFirstTickNeedsPriming()
    {
        var ct = TestContext.Current.CancellationToken;
        var pollCalls = 0;
        var updatesReceived = 0;
        using var secondUpdateReady = new ManualResetEventSlim(false);

        using var poller = new DemandGatedTelemetryPoller(
            NullLog.Instance,
            initializeLocked: () => { },
            pollLocked: justInitialized =>
            {
                var n = Interlocked.Increment(ref pollCalls);
                var cpu = justInitialized ? (double?)null : 42.0;
                return new TelemetryPollResult(
                    new HardwareTelemetrySnapshot(60, null, cpu, 30, 50, DateTimeOffset.UtcNow),
                    NeedsPrimingFollowUp: justInitialized && cpu is null);
            },
            cleanupLocked: () => { },
            pollInterval: TimeSpan.FromSeconds(30),
            primingFollowUpDelay: TimeSpan.FromMilliseconds(50));

        poller.Updated += _ =>
        {
            if (Interlocked.Increment(ref updatesReceived) >= 2)
            {
                secondUpdateReady.Set();
            }
        };

        using var lease = poller.AcquireLease();

        // Even though pollInterval is 30 s, the 50 ms priming follow-up must deliver the second reading promptly.
        Assert.True(secondUpdateReady.Wait(TimeSpan.FromSeconds(5), ct));
        Assert.Equal(42.0, poller.Current.CpuLoadPercent);
        Assert.Equal(2, Volatile.Read(ref pollCalls));

        // Confirm it resumed the long pollInterval and did not keep firing at 50 ms.
        await Task.Delay(150, ct);
        Assert.Equal(2, Volatile.Read(ref pollCalls));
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

    private sealed class FakeHardwareTelemetryProvider : IHardwareTelemetryProvider
    {
        private volatile HardwareTelemetrySnapshot _current = HardwareTelemetrySnapshot.Unavailable;

        public bool ThrowOnRead { get; set; }

        public HardwareTelemetrySnapshot Current =>
            ThrowOnRead ? throw new InvalidOperationException("Simulated telemetry failure") : _current;

        public event Action<HardwareTelemetrySnapshot>? Updated;

        public bool IsMetricSupported(HardwareMetricKind metric) => true;

        public string? GetUnavailableReason(HardwareMetricKind metric) => null;

        public void Publish(HardwareTelemetrySnapshot snapshot)
        {
            _current = snapshot;
            Updated?.Invoke(snapshot);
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
