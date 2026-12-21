using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using Sparkie.Core.Ble;
using Sparkie.Core.Capture;
using Sparkie.Core.Color;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Engine;
using Sparkie.Core.Lan;
using Sparkie.Core.Layout;
using Sparkie.Core.Lighting;
using Sparkie.Core.Logging;
using Sparkie.Core.Protocol;
using Sparkie.Core.Tests.Fakes;
using Xunit;

namespace Sparkie.Core.Tests;

public class LightingTests
{
    [Fact]
    public void AllScenes_RenderValidLinearRgb_ForSingleAndMultiSegmentLights_AndAnimate()
    {
        Assert.Equal(10, LightingScenes.All.Count);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        Span<Vector3> singleA = stackalloc Vector3[1];
        Span<Vector3> singleB = stackalloc Vector3[1];
        foreach (var scene in LightingScenes.All)
        {
            Assert.True(ids.Add(scene.Id), $"Duplicate scene id: {scene.Id}");
            Assert.False(string.IsNullOrWhiteSpace(scene.Name));
            Assert.False(string.IsNullOrWhiteSpace(scene.Category));
            Assert.False(string.IsNullOrWhiteSpace(scene.Description));
            Assert.NotEmpty(scene.PreviewColors);

            // 1-segment bulb
            scene.RenderLinear(singleA, 0.2);
            scene.RenderLinear(singleB, 2.7);
            AssertValidLinear(singleA[0], scene.Id);
            AssertValidLinear(singleB[0], scene.Id);
            Assert.True(Vector3.Distance(singleA[0], singleB[0]) > 1e-4f, $"Scene {scene.Id} did not animate on 1-seg light.");

            // 20-segment strip
            var multiA = new Vector3[20];
            var multiB = new Vector3[20];
            scene.RenderLinear(multiA, 0.5);
            scene.RenderLinear(multiB, 3.0);
            for (var i = 0; i < 20; i++)
            {
                AssertValidLinear(multiA[i], scene.Id);
                AssertValidLinear(multiB[i], scene.Id);
            }
        }

        Assert.Equal("aurora", LightingScenes.Find(null).Id);
        Assert.Equal("aurora", LightingScenes.Find("unknown").Id);
        Assert.Equal("cyberpunk", LightingScenes.Find("CYBERPUNK").Id);
    }

    [Fact]
    public void ConfigStore_NormalizesAndRoundTripsLightingSettings_WithLegacyBackwardsCompat()
    {
        var legacy = ConfigStore.Deserialize("{\"schemaVersion\":1}");
        Assert.NotNull(legacy.Lighting);
        Assert.Equal(LightingMode.ScreenSync, legacy.Lighting.Mode);
        Assert.Equal("aurora", legacy.Lighting.SceneId);

        var cfg = new AppConfig
        {
            Lighting = new LightingSettings
            {
                Mode = LightingMode.Scene,
                SolidColor = new Rgb(10, 200, 150),
                Brightness = 9.0,
                SceneId = "nonexistent",
                SceneSpeed = -5.0,
            },
        };

        ConfigStore.Normalize(cfg);
        Assert.Equal(LightingMode.Scene, cfg.Lighting.Mode);
        Assert.Equal(LightingSettings.MaxBrightness, cfg.Lighting.Brightness, 4);
        Assert.Equal(LightingSettings.MinSceneSpeed, cfg.Lighting.SceneSpeed, 4);
        Assert.Equal("aurora", cfg.Lighting.SceneId);

        var roundTripped = ConfigStore.Deserialize(ConfigStore.Serialize(cfg));
        Assert.Equal(LightingMode.Scene, roundTripped.Lighting.Mode);
        Assert.Equal(new Rgb(10, 200, 150), roundTripped.Lighting.SolidColor);
    }

    [Fact]
    public async Task SyncEngine_DrivesSolidColorAndSceneModes_WithoutScreenCapture_AndSwitchesLive()
    {
        var replyPort = LanTransportTests.FreeUdpPort();
        using var device = new FakeGoveeLanDevice(replyPort, "H6056");
        using var client = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            CommandPort = device.CommandPort,
            ScanPort = device.ScanPort,
            ListenPort = replyPort,
            UseMulticast = false,
            UseBroadcast = false,
            CommandSpacing = TimeSpan.Zero,
        });
        client.Start();

        var capture = new CountingCaptureProvider(new Rgb(0, 255, 0));
        await using var engine = new SyncEngine(capture, new LightOutputFactory(client, null, NullLog.Instance), NullLog.Instance);

        var config = new AppConfig
        {
            Lighting = new LightingSettings
            {
                Mode = LightingMode.SolidColor,
                SolidColor = new Rgb(255, 100, 20),
                Brightness = 1.0,
            },
            Devices =
            [
                new DeviceConfig
                {
                    Id = "dev1",
                    Name = "Test Bars",
                    Transport = TransportKind.Lan,
                    LanMode = LanStreamMode.Razer,
                    Address = "127.0.0.1",
                    SegmentCount = 4,
                    RazerStartDelayMs = 0,
                    Runs = [new SegmentRun { Start = 0, Count = 4, Edge = EdgePreset.FullScreen }],
                },
            ],
        };

        engine.Start(config);

        // Wait for Razer frame matching SolidColor (never invoking screen capture).
        var ct = TestContext.Current.CancellationToken;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        Rgb[]? latest = null;
        while (DateTime.UtcNow < deadline)
        {
            latest = device.RazerFrames.LastOrDefault();
            if (latest is { Length: 4 } && latest[0].DistanceTo(new Rgb(255, 100, 20)) <= 4)
            {
                break;
            }

            await Task.Delay(20, ct);
        }

        Assert.Equal(0, capture.CreateCount);
        Assert.NotNull(latest);
        Assert.InRange(latest![0].DistanceTo(new Rgb(255, 100, 20)), 0, 4);

        // Switch live to Scene mode â€” still zero screen capture.
        config.Lighting.Mode = LightingMode.Scene;
        config.Lighting.SceneId = "ocean";
        engine.UpdateConfig(config);
        await Task.Delay(150, ct);
        Assert.Equal(0, capture.CreateCount);

        // Switch live to ScreenSync â€” now screen capture starts.
        config.Lighting.Mode = LightingMode.ScreenSync;
        engine.UpdateConfig(config);
        deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline && capture.CreateCount == 0)
        {
            await Task.Delay(20, ct);
        }

        Assert.True(capture.CreateCount > 0);
        await engine.StopAsync();
    }

    [Theory]
    [InlineData(1.1)]
    [InlineData(2.5)]
    public void AdvanceSceneTime_SpeedChangeAfterLongUptime_AdvancesBySingleFrameWithoutPaletteJump(double newSpeed)
    {
        const double dt = 1.0 / 30.0;
        const int initialTicks = 600 * 30; // 600 seconds at 30 Hz

        var phase = 0.0;
        for (var i = 0; i < initialTicks; i++)
        {
            phase = SyncEngine.AdvanceSceneTime(phase, dt, 1.0);
        }

        Assert.Equal(600.0, phase, precision: 6);

        var nextPhase = SyncEngine.AdvanceSceneTime(phase, dt, newSpeed);
        Assert.Equal(phase + (dt * newSpeed), nextPhase, precision: 12);

        // Verify every scene transitions smoothly on the speed-change tick rather than jumping across the palette.
        var before = new Vector3[20];
        var after = new Vector3[20];
        foreach (var scene in LightingScenes.All)
        {
            scene.RenderLinear(before, phase);
            scene.RenderLinear(after, nextPhase);

            var maxSegmentDelta = 0f;
            for (var i = 0; i < before.Length; i++)
            {
                AssertValidLinear(before[i], scene.Id);
                AssertValidLinear(after[i], scene.Id);
                maxSegmentDelta = Math.Max(maxSegmentDelta, Vector3.Distance(before[i], after[i]));
            }

            Assert.True(
                maxSegmentDelta < 0.25f,
                $"Scene {scene.Id} jumped by {maxSegmentDelta:F4} on speed change from 1.0x to {newSpeed}x at t={phase:F1}s.");
        }
    }

    [Fact]
    public void AdvanceSceneTime_ClampsOutOfRangeSpeed_AndHandlesNegativeOrNonFiniteInputs()
    {
        const double start = 42.5;
        const double dt = 0.1;

        // Out-of-range speed clamps to [MinSceneSpeed, MaxSceneSpeed].
        Assert.Equal(start + (dt * LightingSettings.MinSceneSpeed), SyncEngine.AdvanceSceneTime(start, dt, 0.0), precision: 12);
        Assert.Equal(start + (dt * LightingSettings.MinSceneSpeed), SyncEngine.AdvanceSceneTime(start, dt, -3.0), precision: 12);
        Assert.Equal(start + (dt * LightingSettings.MaxSceneSpeed), SyncEngine.AdvanceSceneTime(start, dt, 10.0), precision: 12);

        // Negative or zero dt does not move phase backward.
        Assert.Equal(start, SyncEngine.AdvanceSceneTime(start, 0.0, 1.0), precision: 12);
        Assert.Equal(start, SyncEngine.AdvanceSceneTime(start, -0.5, 1.5), precision: 12);

        // Non-finite dt leaves phase unchanged and finite.
        Assert.Equal(start, SyncEngine.AdvanceSceneTime(start, double.NaN, 1.0), precision: 12);
        Assert.Equal(start, SyncEngine.AdvanceSceneTime(start, double.PositiveInfinity, 1.0), precision: 12);
        Assert.Equal(start, SyncEngine.AdvanceSceneTime(start, double.NegativeInfinity, 1.0), precision: 12);

        // Non-finite speed falls back to finite monotonic progression.
        foreach (var badSpeed in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            var next = SyncEngine.AdvanceSceneTime(start, dt, badSpeed);
            Assert.True(double.IsFinite(next), $"Expected finite phase for speed={badSpeed}, got {next}.");
            Assert.True(next >= start, $"Expected monotonic phase >= {start} for speed={badSpeed}, got {next}.");
            Assert.Equal(start + dt, next, precision: 12);
        }

        // Non-finite currentPhase recovers to a finite monotonic value.
        foreach (var badPhase in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            var next = SyncEngine.AdvanceSceneTime(badPhase, dt, 1.0);
            Assert.True(double.IsFinite(next), $"Expected finite phase for currentPhase={badPhase}, got {next}.");
            Assert.Equal(dt, next, precision: 12);
        }
    }

    [Fact]
    public async Task SyncEngine_AmbientModes_HonorStaticFrameAndTestPatternOverrides_WithoutScreenCapture()
    {
        var ct = TestContext.Current.CancellationToken;
        var replyPort = LanTransportTests.FreeUdpPort();
        using var device = new FakeGoveeLanDevice(replyPort, "H6054");
        using var client = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            CommandPort = device.CommandPort,
            ScanPort = device.ScanPort,
            ListenPort = replyPort,
            UseMulticast = false,
            UseBroadcast = false,
            CommandSpacing = TimeSpan.Zero,
        });
        client.Start();

        var capture = new CountingCaptureProvider(new Rgb(0, 255, 0));
        await using var engine = new SyncEngine(capture, new LightOutputFactory(client, null, NullLog.Instance), NullLog.Instance);

        DeviceSnapshot? latestSnapshot = null;
        engine.SnapshotReady += snap =>
        {
            if (snap.Devices.Count > 0)
            {
                Volatile.Write(ref latestSnapshot, snap.Devices[0]);
            }
        };

        var solidTarget = new Rgb(255, 100, 20);
        var config = new AppConfig
        {
            Lighting = new LightingSettings
            {
                Mode = LightingMode.SolidColor,
                SolidColor = solidTarget,
                Brightness = 1.0,
            },
            Devices =
            [
                new DeviceConfig
                {
                    Id = "dev1",
                    Name = "Calibrated Bars",
                    Transport = TransportKind.Lan,
                    LanMode = LanStreamMode.Razer,
                    Address = "127.0.0.1",
                    SegmentCount = 4,
                    RazerStartDelayMs = 0,
                    Runs = [new SegmentRun { Start = 0, Count = 4, Edge = EdgePreset.FullScreen }],
                    Calibration = new SegmentCalibration { VisualToHardware = [3, 2, 1, 0] },
                },
            ],
        };

        engine.Start(config);

        // Wait for initial SolidColor output in ambient mode without invoking screen capture.
        await device.WaitForRazerFrameAsync(
            f => f.Length == 4 && f.All(c => c.DistanceTo(solidTarget) <= 4),
            TimeSpan.FromSeconds(5));
        Assert.Equal(0, capture.CreateCount);

        // SetStaticFrame outputs exact hardware-order colors and reverse-maps them into VisualColors for previews.
        Rgb[] staticFrame = [new(255, 0, 0), new(0, 255, 0), new(0, 0, 255), new(255, 255, 0)];
        Rgb[] expectedVisual = [staticFrame[3], staticFrame[2], staticFrame[1], staticFrame[0]];
        engine.SetStaticFrame("dev1", staticFrame);
        var shownStatic = await device.WaitForRazerFrameAsync(f => f.SequenceEqual(staticFrame), TimeSpan.FromSeconds(5));
        Assert.Equal(staticFrame, shownStatic);

        var snapDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        DeviceSnapshot? snap = null;
        while (DateTime.UtcNow < snapDeadline)
        {
            snap = Volatile.Read(ref latestSnapshot);
            if (snap is not null && snap.Colors.SequenceEqual(staticFrame) && snap.VisualColors.SequenceEqual(expectedVisual))
            {
                break;
            }

            await Task.Delay(20, ct);
        }

        Assert.NotNull(snap);
        Assert.Equal(staticFrame, snap!.Colors);
        Assert.Equal(expectedVisual, snap.VisualColors);

        // Static frame takes precedence over TestPattern in ambient mode.
        engine.SetTestPattern("dev1", TestPattern.Green);
        await Task.Delay(150, ct);
        Assert.Equal(staticFrame, device.RazerFrames.Last());

        // Clearing static frame lets TestPattern take over.
        engine.ClearStaticFrame("dev1");
        var shownGreen = await device.WaitForRazerFrameAsync(
            f => f.Length == 4 && f.All(c => c == new Rgb(0, 255, 0)),
            TimeSpan.FromSeconds(5));
        Assert.All(shownGreen, c => Assert.Equal(new Rgb(0, 255, 0), c));

        // A non-uniform TestPattern maps visual order through VisualToHardware onto the wire.
        engine.SetTestPattern("dev1", TestPattern.Rainbow);
        snapDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        DeviceSnapshot? rainbowSnap = null;
        while (DateTime.UtcNow < snapDeadline)
        {
            var candidate = Volatile.Read(ref latestSnapshot);
            if (candidate is { Colors.Count: 4, VisualColors.Count: 4 } &&
                candidate.Colors.Any(c => c != new Rgb(0, 255, 0)) &&
                candidate.Colors[3] == candidate.VisualColors[0] &&
                candidate.Colors[2] == candidate.VisualColors[1] &&
                candidate.Colors[1] == candidate.VisualColors[2] &&
                candidate.Colors[0] == candidate.VisualColors[3])
            {
                rainbowSnap = candidate;
                break;
            }

            await Task.Delay(20, ct);
        }

        Assert.NotNull(rainbowSnap);

        // Clearing TestPattern recovers back to SolidColor output.
        engine.SetTestPattern("dev1", null);
        await device.WaitForRazerFrameAsync(
            f => f.Length == 4 && f.All(c => c.DistanceTo(solidTarget) <= 4),
            TimeSpan.FromSeconds(5));

        // Switch live to Scene mode and verify overrides, precedence, and recovery back to Scene output.
        config.Lighting.Mode = LightingMode.Scene;
        config.Lighting.SceneId = "ocean";
        engine.UpdateConfig(config);
        await device.WaitForRazerFrameAsync(
            f => f.Length == 4 && f.Any(c => c.DistanceTo(solidTarget) > 20),
            TimeSpan.FromSeconds(5));

        engine.SetStaticFrame("dev1", staticFrame);
        await device.WaitForRazerFrameAsync(f => f.SequenceEqual(staticFrame), TimeSpan.FromSeconds(5));

        engine.SetTestPattern("dev1", TestPattern.Blue);
        await Task.Delay(150, ct);
        Assert.Equal(staticFrame, device.RazerFrames.Last());

        engine.ClearStaticFrame("dev1");
        await device.WaitForRazerFrameAsync(
            f => f.Length == 4 && f.All(c => c == new Rgb(0, 0, 255)),
            TimeSpan.FromSeconds(5));

        engine.SetTestPattern("dev1", null);
        await device.WaitForRazerFrameAsync(
            f => f.Length == 4 && f.Any(c => c != new Rgb(0, 0, 255)) && !f.SequenceEqual(staticFrame),
            TimeSpan.FromSeconds(5));

        Assert.Equal(0, capture.CreateCount);
        await engine.StopAsync();
    }

    [Fact]
    public async Task SyncEngine_RazerSpatialDither_MatchesAcrossAmbientAndScreenSync()
    {
        var replyPort = LanTransportTests.FreeUdpPort();
        using var device16 = new FakeGoveeLanDevice(replyPort, "H6199");
        using var client = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            CommandPort = device16.CommandPort,
            ScanPort = device16.ScanPort,
            ListenPort = replyPort,
            UseMulticast = false,
            UseBroadcast = false,
            CommandSpacing = TimeSpan.Zero,
        });
        client.Start();

        // Rgb(30, 30, 30) at Brightness 0.05 produces 1.5 per channel in 8-bit space,
        // which dithers across adjacent 1 and 2 values when spatialDither is enabled (>= 16 Razer segments).
        var dimGray = new Rgb(30, 30, 30);
        var capture = new CountingCaptureProvider(dimGray);
        await using var engine = new SyncEngine(capture, new LightOutputFactory(client, null, NullLog.Instance), NullLog.Instance);

        var config = new AppConfig
        {
            Lighting = new LightingSettings
            {
                Mode = LightingMode.SolidColor,
                SolidColor = dimGray,
                Brightness = LightingSettings.MinBrightness,
            },
            Color = new ColorSettings
            {
                Brightness = LightingSettings.MinBrightness,
                Saturation = 1.0,
                Gamma = 1.0,
                BlackThreshold = 0,
                MinBrightness = 0f,
                RelativeBrightness = 0f,
                SmoothingMs = 0,
            },
            Devices =
            [
                new DeviceConfig
                {
                    Id = "razer16",
                    Name = "Strip 16",
                    Transport = TransportKind.Lan,
                    LanMode = LanStreamMode.Razer,
                    Address = "127.0.0.1",
                    SegmentCount = 16,
                    RazerStartDelayMs = 0,
                    Runs = [new SegmentRun { Start = 0, Count = 16, Edge = EdgePreset.FullScreen }],
                },
            ],
        };

        engine.Start(config);

        var ambientFrame = await device16.WaitForRazerFrameAsync(
            f => f.Length == 16 && f.Any(c => c.R == 1) && f.Any(c => c.R == 2),
            TimeSpan.FromSeconds(5));
        Assert.Equal(0, capture.CreateCount);

        // Switching to ScreenSync with the same dim uniform color must produce the exact same dithered frame.
        config.Lighting.Mode = LightingMode.ScreenSync;
        engine.UpdateConfig(config);

        var syncFrame = await device16.WaitForRazerFrameAsync(
            f => capture.CreateCount > 0 && f.SequenceEqual(ambientFrame),
            TimeSpan.FromSeconds(5));
        Assert.Equal(ambientFrame, syncFrame);

        // Reducing segment count below 16 disables spatial dithering (all channels quantize uniformly to 2).
        config.Lighting.Mode = LightingMode.SolidColor;
        config.Devices[0].SegmentCount = 8;
        config.Devices[0].Runs = [new SegmentRun { Start = 0, Count = 8, Edge = EdgePreset.FullScreen }];
        engine.UpdateConfig(config);

        var unditheredFrame = await device16.WaitForRazerFrameAsync(
            f => f.Length == 8 && f.All(c => c == new Rgb(2, 2, 2)),
            TimeSpan.FromSeconds(5));
        Assert.All(unditheredFrame, c => Assert.Equal(new Rgb(2, 2, 2), c));

        await engine.StopAsync();
    }

    [Fact]
    public async Task SyncEngine_SolidColorSettled_ParksLoop_ReleasesPrecisionTiming_AndWakesImmediatelyOnChanges()
    {
        var ct = TestContext.Current.CancellationToken;
        var replyPort = LanTransportTests.FreeUdpPort();
        using var device = new FakeGoveeLanDevice(replyPort, "H6056");
        using var client = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            CommandPort = device.CommandPort,
            ScanPort = device.ScanPort,
            ListenPort = replyPort,
            UseMulticast = false,
            UseBroadcast = false,
            CommandSpacing = TimeSpan.Zero,
        });
        client.Start();

        var capture = new CountingCaptureProvider(new Rgb(0, 255, 0));
        var timing = new CountingPrecisionTiming();
        await using var engine = new SyncEngine(capture, new LightOutputFactory(client, null, NullLog.Instance), NullLog.Instance, timing);

        var initialColor = new Rgb(255, 100, 20);
        var config = new AppConfig
        {
            Lighting = new LightingSettings
            {
                Mode = LightingMode.SolidColor,
                SolidColor = initialColor,
                Brightness = 1.0,
            },
            Devices =
            [
                new DeviceConfig
                {
                    Id = "dev1",
                    Name = "Test Bars",
                    Transport = TransportKind.Lan,
                    LanMode = LanStreamMode.Razer,
                    Address = "127.0.0.1",
                    SegmentCount = 4,
                    MaxFps = 60,
                    RazerStartDelayMs = 0,
                    Runs = [new SegmentRun { Start = 0, Count = 4, Edge = EdgePreset.FullScreen }],
                },
            ],
        };

        engine.Start(config);

        // Converges to solid color, completes UnchangedRepeats, parks loop, and releases precision timing.
        await device.WaitForRazerFrameAsync(
            f => f.Length == 4 && f.All(c => c.DistanceTo(initialColor) <= 4),
            TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => timing.ActiveCount == 0, TimeSpan.FromSeconds(5), ct);

        Assert.Equal(1, timing.BeginCount);
        Assert.Equal(1, timing.DisposeCount);
        Assert.Equal(0, timing.ActiveCount);
        Assert.Equal(0, capture.CreateCount);

        // While parked in settled SolidColor mode, ProcessLinear must not run, wakeup cadence drops to ~4 Hz,
        // and precision timing must not flap on 250 ms idle wakeups.
        var loopsBefore = engine.LoopIterationCount;
        var processLinearBefore = engine.LightingProcessLinearCount;
        await Task.Delay(650, ct);
        var loopsDuringIdle = engine.LoopIterationCount - loopsBefore;
        var processLinearDuringIdle = engine.LightingProcessLinearCount - processLinearBefore;

        Assert.Equal(0, processLinearDuringIdle);
        Assert.InRange(loopsDuringIdle, 1, 8);
        Assert.Equal(1, timing.BeginCount);
        Assert.Equal(0, timing.ActiveCount);

        // Color change wakes loop immediately, re-acquires precision timing, transitions, and parks again.
        var nextColor = new Rgb(20, 120, 255);
        var framesBeforeColor = device.RazerFrames.Count;
        config.Lighting.SolidColor = nextColor;
        engine.UpdateConfig(config);

        await WaitUntilAsync(
            () => device.RazerFrames.Skip(framesBeforeColor).Any(f => f.Length == 4 && f.All(c => c.DistanceTo(nextColor) <= 4)),
            TimeSpan.FromSeconds(5),
            ct);
        await WaitUntilAsync(() => timing.BeginCount >= 2 && timing.ActiveCount == 0, TimeSpan.FromSeconds(5), ct);
        Assert.Equal(2, timing.BeginCount);
        Assert.Equal(2, timing.DisposeCount);
        Assert.True(engine.LightingProcessLinearCount > processLinearBefore);

        // Brightness change wakes loop, applies dimmed color, and parks again.
        var framesBeforeBrightness = device.RazerFrames.Count;
        config.Lighting.Brightness = 0.25;
        engine.UpdateConfig(config);

        await WaitUntilAsync(
            () => device.RazerFrames.Skip(framesBeforeBrightness).Any(f => f.Length == 4 && f.All(c => c.B is > 10 and < 120)),
            TimeSpan.FromSeconds(5),
            ct);
        await WaitUntilAsync(() => timing.BeginCount >= 3 && timing.ActiveCount == 0, TimeSpan.FromSeconds(5), ct);
        Assert.Equal(3, timing.BeginCount);
        Assert.Equal(3, timing.DisposeCount);

        // Static frame override wakes loop and keeps precision timing active until cleared.
        Rgb[] staticFrame = [new(255, 0, 0), new(0, 255, 0), new(0, 0, 255), new(255, 255, 0)];
        var framesBeforeStatic = device.RazerFrames.Count;
        engine.SetStaticFrame("dev1", staticFrame);
        await WaitUntilAsync(
            () => device.RazerFrames.Skip(framesBeforeStatic).Any(f => f.SequenceEqual(staticFrame)),
            TimeSpan.FromSeconds(5),
            ct);
        Assert.Equal(1, timing.ActiveCount);
        Assert.Equal(4, timing.BeginCount);

        var framesBeforeClearStatic = device.RazerFrames.Count;
        engine.ClearStaticFrame("dev1");
        await WaitUntilAsync(
            () => device.RazerFrames.Skip(framesBeforeClearStatic).Any(f => f.Length == 4 && !f.SequenceEqual(staticFrame) && f.All(c => c.B is > 10 and < 120)),
            TimeSpan.FromSeconds(5),
            ct);
        await WaitUntilAsync(() => timing.ActiveCount == 0, TimeSpan.FromSeconds(5), ct);
        Assert.Equal(4, timing.DisposeCount);

        // TestPattern override wakes loop and keeps precision timing active until cleared.
        var framesBeforeTestPattern = device.RazerFrames.Count;
        engine.SetTestPattern("dev1", TestPattern.Green);
        await WaitUntilAsync(
            () => device.RazerFrames.Skip(framesBeforeTestPattern).Any(f => f.Length == 4 && f.All(c => c == new Rgb(0, 255, 0))),
            TimeSpan.FromSeconds(5),
            ct);
        Assert.Equal(1, timing.ActiveCount);
        Assert.Equal(5, timing.BeginCount);

        var framesBeforeClearTest = device.RazerFrames.Count;
        engine.SetTestPattern("dev1", null);
        await WaitUntilAsync(
            () => device.RazerFrames.Skip(framesBeforeClearTest).Any(f => f.Length == 4 && f.All(c => c != new Rgb(0, 255, 0) && c.B is > 10 and < 120)),
            TimeSpan.FromSeconds(5),
            ct);
        await WaitUntilAsync(() => timing.ActiveCount == 0, TimeSpan.FromSeconds(5), ct);
        Assert.Equal(5, timing.DisposeCount);

        // Switching to Scene mode wakes loop and holds precision timing active.
        config.Lighting.Mode = LightingMode.Scene;
        config.Lighting.SceneId = "ocean";
        engine.UpdateConfig(config);
        await WaitUntilAsync(() => timing.ActiveCount == 1, TimeSpan.FromSeconds(5), ct);
        await Task.Delay(150, ct);
        Assert.Equal(1, timing.ActiveCount);
        Assert.Equal(0, capture.CreateCount);

        // Switching to ScreenSync keeps precision timing active and starts screen capture.
        config.Lighting.Mode = LightingMode.ScreenSync;
        engine.UpdateConfig(config);
        await WaitUntilAsync(() => capture.CreateCount > 0, TimeSpan.FromSeconds(5), ct);
        Assert.Equal(1, timing.ActiveCount);

        // StopAsync exits cleanly and releases precision timing; Start can restart cleanly.
        await engine.StopAsync();
        Assert.Equal(0, timing.ActiveCount);

        var framesBeforeRestart = device.RazerFrames.Count;
        config.Lighting.Mode = LightingMode.SolidColor;
        config.Lighting.SolidColor = initialColor;
        config.Lighting.Brightness = 1.0;
        engine.Start(config);
        await WaitUntilAsync(
            () => device.RazerFrames.Skip(framesBeforeRestart).Any(f => f.Length == 4 && f.All(c => c.DistanceTo(initialColor) <= 4)),
            TimeSpan.FromSeconds(5),
            ct);
        await WaitUntilAsync(() => timing.BeginCount >= 7 && timing.ActiveCount == 0, TimeSpan.FromSeconds(5), ct);

        var stopSw = Stopwatch.StartNew();
        await engine.StopAsync();
        stopSw.Stop();
        Assert.Equal(0, timing.ActiveCount);
        Assert.True(stopSw.Elapsed < TimeSpan.FromSeconds(2), $"StopAsync took {stopSw.Elapsed} while parked.");
    }

    [Fact]
    public async Task SyncEngine_SolidColorZeroDevices_ParksImmediatelyAndReleasesPrecisionTiming()
    {
        var ct = TestContext.Current.CancellationToken;
        var replyPort = LanTransportTests.FreeUdpPort();
        using var client = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            ListenPort = replyPort,
            UseMulticast = false,
            UseBroadcast = false,
            CommandSpacing = TimeSpan.Zero,
        });
        client.Start();

        var capture = new CountingCaptureProvider(new Rgb(0, 255, 0));
        var timing = new CountingPrecisionTiming();
        await using var engine = new SyncEngine(capture, new LightOutputFactory(client, null, NullLog.Instance), NullLog.Instance, timing);

        var config = new AppConfig
        {
            Lighting = new LightingSettings
            {
                Mode = LightingMode.SolidColor,
                SolidColor = new Rgb(180, 90, 40),
                Brightness = 0.8,
            },
            Devices = [],
        };

        engine.Start(config);

        await WaitUntilAsync(() => timing.ActiveCount == 0, TimeSpan.FromSeconds(5), ct);
        Assert.Equal(1, timing.BeginCount);
        Assert.Equal(1, timing.DisposeCount);
        Assert.Equal(0, engine.LightingProcessLinearCount);

        var loopsBefore = engine.LoopIterationCount;
        await Task.Delay(600, ct);
        var loopsDuringIdle = engine.LoopIterationCount - loopsBefore;
        Assert.InRange(loopsDuringIdle, 1, 8);
        Assert.Equal(0, timing.ActiveCount);
        Assert.Equal(1, timing.BeginCount);

        await engine.StopAsync();
        Assert.Equal(0, timing.ActiveCount);
    }

    [Fact]
    public async Task SyncEngine_SolidColorParked_PreservesBleAndLanKeepAlives()
    {
        var ct = TestContext.Current.CancellationToken;
        var replyPort = LanTransportTests.FreeUdpPort();
        using var lanDevice = new FakeGoveeLanDevice(replyPort, "H6056");
        using var client = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            CommandPort = lanDevice.CommandPort,
            ScanPort = lanDevice.ScanPort,
            ListenPort = replyPort,
            UseMulticast = false,
            UseBroadcast = false,
            CommandSpacing = TimeSpan.Zero,
        });
        client.Start();

        var bleLink = new FakeBleLink { Sku = "H6199", EchoKeepAlives = true };
        var capture = new CountingCaptureProvider(new Rgb(0, 255, 0));
        var timing = new CountingPrecisionTiming();
        await using var engine = new SyncEngine(
            capture,
            new LightOutputFactory(client, new SingleLinkBluetoothPlatform(bleLink), NullLog.Instance),
            NullLog.Instance,
            timing);

        var targetColor = new Rgb(255, 80, 40);
        var config = new AppConfig
        {
            Lighting = new LightingSettings
            {
                Mode = LightingMode.SolidColor,
                SolidColor = targetColor,
                Brightness = 1.0,
            },
            Devices =
            [
                new DeviceConfig
                {
                    Id = "lan1",
                    Name = "LAN Bars",
                    Transport = TransportKind.Lan,
                    LanMode = LanStreamMode.Razer,
                    Address = "127.0.0.1",
                    SegmentCount = 4,
                    MaxFps = 60,
                    RazerStartDelayMs = 0,
                    Runs = [new SegmentRun { Start = 0, Count = 4, Edge = EdgePreset.FullScreen }],
                },
                new DeviceConfig
                {
                    Id = "ble1",
                    Name = "BLE Strip",
                    Transport = TransportKind.Ble,
                    Address = "A4:C1:38:11:22:33",
                    SegmentCount = 4,
                    MaxFps = 30,
                    Runs = [new SegmentRun { Start = 0, Count = 4, Edge = EdgePreset.FullScreen }],
                },
            ],
        };

        engine.Start(config);

        await lanDevice.WaitForRazerFrameAsync(
            f => f.Length == 4 && f.All(c => c.DistanceTo(targetColor) <= 4),
            TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => timing.ActiveCount == 0 && bleLink.Connects > 0, TimeSpan.FromSeconds(5), ct);

        // Snapshot counts after parking, then confirm independent BLE AA 01 keep-alives and
        // LAN Razer keep-alive frames continue arriving while SyncEngine stays parked.
        var lanFramesAtPark = lanDevice.RazerFrames.Count;
        var bleKeepAlivesAtPark = bleLink.Frames.Count(f => f.Length >= 2 && f[0] == GoveeBle.HeadQuery && f[1] == GoveeBle.CmdKeepAlive);
        var processLinearAtPark = engine.LightingProcessLinearCount;

        await WaitUntilAsync(
            () => lanDevice.RazerFrames.Count > lanFramesAtPark &&
                  bleLink.Frames.Count(f => f.Length >= 2 && f[0] == GoveeBle.HeadQuery && f[1] == GoveeBle.CmdKeepAlive) > bleKeepAlivesAtPark,
            TimeSpan.FromSeconds(5),
            ct);

        Assert.Equal(0, timing.ActiveCount);
        Assert.Equal(1, timing.BeginCount);
        Assert.Equal(processLinearAtPark, engine.LightingProcessLinearCount);

        await engine.StopAsync();
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (predicate())
            {
                return;
            }

            await Task.Delay(20, ct);
        }

        Assert.True(predicate(), $"Condition was not met within {timeout}.");
    }

    private sealed class CountingPrecisionTiming : IPrecisionTiming
    {
        private int _beginCount;
        private int _disposeCount;
        private int _activeCount;

        public int BeginCount => Volatile.Read(ref _beginCount);

        public int DisposeCount => Volatile.Read(ref _disposeCount);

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
                    Interlocked.Increment(ref owner._disposeCount);
                    Interlocked.Decrement(ref owner._activeCount);
                }
            }
        }
    }

    private sealed class SingleLinkBluetoothPlatform(IBleLinkFactory links) : IBluetoothPlatform
    {
        public IBleLinkFactory Links => links;

        public IBleScanner CreateScanner() => throw new NotSupportedException();

        public Task<string?> CheckAvailabilityAsync() => Task.FromResult<string?>(null);
    }

    [Fact]
    public async Task SyncEngine_AmbientLighting_IgnoresDeviceRelativeBrightness_WhilePreservingOtherAdjustments()
    {
        var ct = TestContext.Current.CancellationToken;
        var replyPort = LanTransportTests.FreeUdpPort();
        using var device = new FakeGoveeLanDevice(replyPort, "H6199");
        using var client = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            CommandPort = device.CommandPort,
            ScanPort = device.ScanPort,
            ListenPort = replyPort,
            UseMulticast = false,
            UseBroadcast = false,
            CommandSpacing = TimeSpan.Zero,
        });
        client.Start();

        var darkGrey = new Rgb(64, 64, 64);
        var capture = new CountingCaptureProvider(darkGrey);
        await using var engine = new SyncEngine(capture, new LightOutputFactory(client, null, NullLog.Instance), NullLog.Instance);

        EngineSnapshot? latestSnapshot = null;
        engine.SnapshotReady += snap => Volatile.Write(ref latestSnapshot, snap);

        DeviceConfig MakeDevice(string id, float relativeBrightness) => new()
        {
            Id = id,
            Name = id,
            Transport = TransportKind.Lan,
            LanMode = LanStreamMode.Razer,
            Address = "127.0.0.1",
            SegmentCount = 4,
            RazerStartDelayMs = 0,
            Brightness = 1.0,
            RedGain = 0.8,
            GreenGain = 1.0,
            BlueGain = 0.9,
            Gamma = 1.2f,
            RelativeBrightness = relativeBrightness,
            Runs = [new SegmentRun { Start = 0, Count = 4, Edge = EdgePreset.FullScreen }],
        };

        var zeroDevice = MakeDevice("zero", 0f);
        var boostedDevice = MakeDevice("boosted", 0.8f);

        var config = new AppConfig
        {
            Lighting = new LightingSettings
            {
                Mode = LightingMode.SolidColor,
                SolidColor = darkGrey,
                Brightness = 1.0,
            },
            Color = new ColorSettings
            {
                Brightness = 1.0,
                Saturation = 1.0,
                Gamma = 1.0,
                BlackThreshold = 0,
                MinBrightness = 0f,
                RelativeBrightness = 0f,
                SmoothingMs = 0,
            },
            Devices = [zeroDevice, boostedDevice],
        };

        // Compute the expected neutral-boost output (preserving RedGain/GreenGain/BlueGain/Gamma).
        var expectedProcessor = new ColorProcessor();
        var expectedLinear = new Vector3((float)Srgb.ToLinear(darkGrey.R), (float)Srgb.ToLinear(darkGrey.G), (float)Srgb.ToLinear(darkGrey.B));
        var expectedOut = new Rgb[1];
        expectedProcessor.ProcessLinear(
            [expectedLinear],
            expectedOut,
            new ColorSettings { Brightness = 1.0, Saturation = 1.0, Gamma = 1.0, BlackThreshold = 0, MinBrightness = 0f, RelativeBrightness = 0f, SmoothingMs = 0 },
            zeroDevice.ColorAdjust,
            0);
        var expectedSolid = expectedOut[0];
        Assert.True(expectedSolid.R < expectedSolid.G, "Expected RedGain=0.8 to remain applied.");

        engine.Start(config);

        async Task<(DeviceSnapshot Zero, DeviceSnapshot Boosted)> WaitForPairAsync(Func<DeviceSnapshot, DeviceSnapshot, bool> predicate)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                var snap = Volatile.Read(ref latestSnapshot);
                if (snap is not null)
                {
                    var z = snap.Devices.FirstOrDefault(d => d.DeviceId == "zero");
                    var b = snap.Devices.FirstOrDefault(d => d.DeviceId == "boosted");
                    if (z is { Colors.Count: 4 } && b is { Colors.Count: 4 } && predicate(z, b))
                    {
                        return (z, b);
                    }
                }

                await Task.Delay(20, ct);
            }

            throw new TimeoutException("Timed out waiting for matching device snapshots.");
        }

        // 1. Ambient SolidColor ignores per-device RelativeBrightness while keeping other device adjustments.
        var (solidZero, solidBoosted) = await WaitForPairAsync((z, b) =>
            z.Colors.All(c => c == expectedSolid) && b.Colors.SequenceEqual(z.Colors));
        Assert.All(solidZero.Colors, c => Assert.Equal(expectedSolid, c));
        Assert.Equal(solidZero.Colors, solidBoosted.Colors);
        Assert.Equal(0, capture.CreateCount);

        // 2. Ambient Scene playback also ignores per-device RelativeBrightness.
        config.Lighting.Mode = LightingMode.Scene;
        config.Lighting.SceneId = "ocean";
        engine.UpdateConfig(config);

        var (sceneZero, sceneBoosted) = await WaitForPairAsync((z, b) =>
            z.Colors.Any(c => c.DistanceTo(expectedSolid) > 10) && b.Colors.SequenceEqual(z.Colors));
        Assert.Equal(sceneZero.Colors, sceneBoosted.Colors);
        Assert.Equal(0, capture.CreateCount);

        // 3. Live ScreenSync still applies per-device RelativeBrightness.
        config.Lighting.Mode = LightingMode.ScreenSync;
        engine.UpdateConfig(config);

        var (syncZero, syncBoosted) = await WaitForPairAsync((z, b) =>
            capture.CreateCount > 0 &&
            z.Colors.All(c => c == expectedSolid) &&
            b.Colors.All(c => c.R > z.Colors[0].R + 20 && c.G > z.Colors[0].G + 20 && c.B > z.Colors[0].B + 20));
        Assert.True(syncBoosted.Colors[0].R > syncZero.Colors[0].R + 20);

        await engine.StopAsync();
    }

    private static void AssertValidLinear(Vector3 v, string sceneId)
    {
        Assert.True(float.IsFinite(v.X) && v.X is >= 0f and <= 1f, $"{sceneId} R out of range: {v.X}");
        Assert.True(float.IsFinite(v.Y) && v.Y is >= 0f and <= 1f, $"{sceneId} G out of range: {v.Y}");
        Assert.True(float.IsFinite(v.Z) && v.Z is >= 0f and <= 1f, $"{sceneId} B out of range: {v.Z}");
        Assert.True(v.X + v.Y + v.Z > 0.001f, $"{sceneId} rendered pure black.");
    }

    private sealed class CountingCaptureProvider(Rgb color) : IScreenCaptureProvider
    {
        public int CreateCount { get; private set; }

        public IReadOnlyList<CaptureBackendKind> SupportedBackends { get; } = [CaptureBackendKind.TestRainbow];

        public IReadOnlyList<MonitorDescriptor> GetMonitors() => [new("m1", "Monitor", 16, 9, true)];

        public IScreenCapture Create(CaptureSettings settings)
        {
            CreateCount++;
            return new SolidScreenCapture(color);
        }

        private sealed class SolidScreenCapture(Rgb color) : IScreenCapture
        {
            private long _seq;
            public string Description => "Solid";

            public ScreenFrame? CaptureFrame(int timeoutMs)
            {
                var bgra = new byte[16 * 9 * 4];
                for (var i = 0; i < bgra.Length; i += 4)
                {
                    bgra[i] = color.B;
                    bgra[i + 1] = color.G;
                    bgra[i + 2] = color.R;
                    bgra[i + 3] = 255;
                }

                return new ScreenFrame(16, 9, bgra, ++_seq);
            }

            public void Dispose()
            {
            }
        }
    }
}
