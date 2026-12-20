using System.Numerics;
using System.Text.Json;
using Sparkie.Core.Capture;
using Sparkie.Core.Color;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Engine;
using Sparkie.Core.Lan;
using Sparkie.Core.Layout;
using Sparkie.Core.Lighting;
using Sparkie.Core.Logging;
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
        Assert.True(legacy.Lighting.SpatialScenes);
        Assert.Equal(0.0, legacy.Lighting.SceneDirectionDegrees, 6);

        var cfg = new AppConfig
        {
            Lighting = new LightingSettings
            {
                Mode = LightingMode.Scene,
                SolidColor = new Rgb(10, 200, 150),
                Brightness = 9.0,
                SceneId = "nonexistent",
                SceneSpeed = -5.0,
                SpatialScenes = false,
                SceneDirectionDegrees = -90.0,
            },
        };

        ConfigStore.Normalize(cfg);
        Assert.Equal(LightingMode.Scene, cfg.Lighting.Mode);
        Assert.Equal(LightingSettings.MaxBrightness, cfg.Lighting.Brightness, 4);
        Assert.Equal(LightingSettings.MinSceneSpeed, cfg.Lighting.SceneSpeed, 4);
        Assert.Equal("aurora", cfg.Lighting.SceneId);
        Assert.False(cfg.Lighting.SpatialScenes);
        Assert.Equal(270.0, cfg.Lighting.SceneDirectionDegrees, 6);

        cfg.Lighting.SceneDirectionDegrees = 450.0;
        ConfigStore.Normalize(cfg);
        Assert.Equal(90.0, cfg.Lighting.SceneDirectionDegrees, 6);

        cfg.Lighting.SceneDirectionDegrees = double.NaN;
        ConfigStore.Normalize(cfg);
        Assert.Equal(0.0, cfg.Lighting.SceneDirectionDegrees, 6);

        cfg.Lighting.SceneDirectionDegrees = 180.0;
        var roundTripped = ConfigStore.Deserialize(ConfigStore.Serialize(cfg));
        Assert.Equal(LightingMode.Scene, roundTripped.Lighting.Mode);
        Assert.Equal(new Rgb(10, 200, 150), roundTripped.Lighting.SolidColor);
        Assert.False(roundTripped.Lighting.SpatialScenes);
        Assert.Equal(180.0, roundTripped.Lighting.SceneDirectionDegrees, 6);
    }

    [Fact]
    public void AllScenes_RenderSpatial_ProducesDistinctPhaseOffsetOutputs_ForLeftAndRightBulbs()
    {
        var leftZone = new RectN(0.0, 0.0, 0.2, 1.0);
        var rightZone = new RectN(0.8, 0.0, 0.2, 1.0);
        var coords = SyncEngine.ResolveSpatialCoordinates(
        [
            ([leftZone], null, 1),
            ([rightZone], null, 1),
        ]);

        Assert.Equal(new Vector2(0.1f, 0.5f), coords[0][0]);
        Assert.Equal(new Vector2(0.9f, 0.5f), coords[1][0]);

        Span<Vector3> leftOut = stackalloc Vector3[1];
        Span<Vector3> rightOut = stackalloc Vector3[1];
        Span<Vector3> linearOut = stackalloc Vector3[1];

        foreach (var scene in LightingScenes.All)
        {
            scene.RenderSpatial(leftOut, coords[0], 1.25, 0f);
            scene.RenderSpatial(rightOut, coords[1], 1.25, 0f);

            AssertValidLinear(leftOut[0], scene.Id);
            AssertValidLinear(rightOut[0], scene.Id);
            Assert.True(
                Vector3.Distance(leftOut[0], rightOut[0]) > 1e-3f,
                $"Scene {scene.Id} did not produce distinct left/right bulb colours in 2D spatial mode.");

            // 1D RenderLinear remains compatible and produces valid output.
            scene.RenderLinear(linearOut, 1.25);
            AssertValidLinear(linearOut[0], scene.Id);
        }
    }

    [Fact]
    public void AllScenes_RenderSpatial_RotatesWaveTravelAcrossDirections_WithValidLinearRgb()
    {
        Vector2[] horiz = [new(0.1f, 0.5f), new(0.9f, 0.5f)];
        Vector2[] vert = [new(0.5f, 0.1f), new(0.5f, 0.9f)];
        var angles = new[] { 0.0, 90.0, 180.0, 270.0 };

        Span<Vector3> hOut = stackalloc Vector3[2];
        Span<Vector3> vOut = stackalloc Vector3[2];

        foreach (var scene in LightingScenes.All)
        {
            foreach (var deg in angles)
            {
                var rad = (float)(deg * (Math.PI / 180.0));
                scene.RenderSpatial(hOut, horiz, 1.5, rad);
                scene.RenderSpatial(vOut, vert, 1.5, rad);

                AssertValidLinear(hOut[0], $"{scene.Id}@{deg}h0");
                AssertValidLinear(hOut[1], $"{scene.Id}@{deg}h1");
                AssertValidLinear(vOut[0], $"{scene.Id}@{deg}v0");
                AssertValidLinear(vOut[1], $"{scene.Id}@{deg}v1");
            }

            // Non-finite angle and coordinates must still produce valid finite RGB.
            Vector2[] badCoords = [new(float.NaN, float.PositiveInfinity), new(float.NegativeInfinity, float.NaN)];
            scene.RenderSpatial(hOut, badCoords, 1.5, float.NaN);
            AssertValidLinear(hOut[0], $"{scene.Id}@NaN0");
            AssertValidLinear(hOut[1], $"{scene.Id}@NaN1");
        }

        // For directional wave scenes (e.g. rainbow), 0 deg differentiates horizontal segments while keeping vertical segments in phase,
        // and 90 deg differentiates vertical segments while keeping horizontal segments in phase.
        var rainbow = LightingScenes.Find("rainbow");
        rainbow.RenderSpatial(hOut, horiz, 0.75, 0f);
        rainbow.RenderSpatial(vOut, vert, 0.75, 0f);
        Assert.True(Vector3.Distance(hOut[0], hOut[1]) > 0.05f);
        Assert.True(Vector3.Distance(vOut[0], vOut[1]) < 1e-4f);

        var deg90 = (float)(90.0 * (Math.PI / 180.0));
        rainbow.RenderSpatial(hOut, horiz, 0.75, deg90);
        rainbow.RenderSpatial(vOut, vert, 0.75, deg90);
        Assert.True(Vector3.Distance(hOut[0], hOut[1]) < 1e-4f);
        Assert.True(Vector3.Distance(vOut[0], vOut[1]) > 0.05f);

        // 180 deg reverses horizontal phase relative to 0 deg.
        Span<Vector3> h0 = stackalloc Vector3[2];
        Span<Vector3> h180 = stackalloc Vector3[2];
        rainbow.RenderSpatial(h0, horiz, 0.75, 0f);
        rainbow.RenderSpatial(h180, horiz, 0.75, (float)Math.PI);
        Assert.True(Vector3.Distance(h0[0], h180[0]) > 0.05f);
    }

    [Fact]
    public void ResolveSpatialCoordinates_AppliesFallbackForIdenticalFullScreenBulbs_NullZones_AndGroupCentroids()
    {
        // Three bulbs sharing identical FullScreen regions get deterministic staggered horizontal coordinates.
        var threeBulbs = SyncEngine.ResolveSpatialCoordinates(
        [
            ([RectN.Full], null, 1),
            ([RectN.Full], null, 1),
            ([RectN.Full], null, 1),
        ]);

        Assert.Equal(3, threeBulbs.Length);
        Assert.Equal(1f / 6f, threeBulbs[0][0].X, 4);
        Assert.Equal(3f / 6f, threeBulbs[1][0].X, 4);
        Assert.Equal(5f / 6f, threeBulbs[2][0].X, 4);
        Assert.All(threeBulbs, c => Assert.Equal(0.5f, c[0].Y, 4));

        // Null zones fall back deterministically along horizontal axis.
        var nullStrip = SyncEngine.ResolveSpatialCoordinates(
        [
            ([null, null, null, null], null, 4),
        ]);
        Assert.Equal(0.125f, nullStrip[0][0].X, 4);
        Assert.Equal(0.375f, nullStrip[0][1].X, 4);
        Assert.Equal(0.625f, nullStrip[0][2].X, 4);
        Assert.Equal(0.875f, nullStrip[0][3].X, 4);

        // SegmentGroups leaders unify grouped segments to their group centroid.
        RectN?[] stripZones =
        [
            new RectN(0.0, 0.0, 0.2, 0.2), // center (0.1, 0.1)
            new RectN(0.2, 0.2, 0.2, 0.2), // center (0.3, 0.3)
            new RectN(0.8, 0.8, 0.2, 0.2), // center (0.9, 0.9)
        ];
        int[] leaders = [0, 0, 2];
        var grouped = SyncEngine.ResolveSpatialCoordinates([(stripZones, leaders, 3)]);
        Assert.Equal(new Vector2(0.2f, 0.2f), grouped[0][0]);
        Assert.Equal(new Vector2(0.2f, 0.2f), grouped[0][1]);
        Assert.Equal(new Vector2(0.9f, 0.9f), grouped[0][2]);
    }

    [Fact]
    public async Task SyncEngine_SpatialScenes_DifferentiatesLeftRightBulbs_TogglesLiveToPerDevice_WithZeroCapture()
    {
        var ct = TestContext.Current.CancellationToken;
        var replyPort = LanTransportTests.FreeUdpPort();
        using var leftDevice = new FakeGoveeLanDevice(replyPort, "H6008");
        using var rightDevice = new FakeGoveeLanDevice(replyPort, "H6008");
        using var client = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            CommandPort = leftDevice.CommandPort,
            ScanPort = leftDevice.ScanPort,
            ListenPort = replyPort,
            UseMulticast = false,
            UseBroadcast = false,
            CommandSpacing = TimeSpan.Zero,
        });
        client.Start();

        var capture = new CountingCaptureProvider(new Rgb(0, 255, 0));
        await using var engine = new SyncEngine(capture, new LightOutputFactory(client, null, NullLog.Instance), NullLog.Instance);

        DeviceSnapshot[]? latestSnapshots = null;
        engine.SnapshotReady += snap =>
        {
            if (snap.Devices.Count == 2)
            {
                Volatile.Write(ref latestSnapshots, [.. snap.Devices]);
            }
        };

        var config = new AppConfig
        {
            Lighting = new LightingSettings
            {
                Mode = LightingMode.Scene,
                SceneId = "rainbow",
                Brightness = 1.0,
                SpatialScenes = true,
                SceneDirectionDegrees = 0.0,
            },
            Devices =
            [
                new DeviceConfig
                {
                    Id = "left-bulb",
                    Name = "Left Bulb",
                    Transport = TransportKind.Lan,
                    LanMode = LanStreamMode.Razer,
                    Address = "127.0.0.1",
                    SegmentCount = 1,
                    RazerStartDelayMs = 0,
                    SegmentRegions = [new SegmentRegionMapping { SegmentIndex = 0, Area = new RectN(0.0, 0.0, 0.2, 1.0) }],
                },
                new DeviceConfig
                {
                    Id = "right-bulb",
                    Name = "Right Bulb",
                    Transport = TransportKind.Lan,
                    LanMode = LanStreamMode.Razer,
                    Address = "127.0.0.2",
                    SegmentCount = 1,
                    RazerStartDelayMs = 0,
                    SegmentRegions = [new SegmentRegionMapping { SegmentIndex = 0, Area = new RectN(0.8, 0.0, 0.2, 1.0) }],
                },
            ],
        };

        engine.Start(config);

        // SpatialScenes = true: left and right bulbs render distinct phase-offset colours.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        DeviceSnapshot[]? spatialSnap = null;
        while (DateTime.UtcNow < deadline)
        {
            var candidate = Volatile.Read(ref latestSnapshots);
            if (candidate is [{ VisualColors.Count: 1 }, { VisualColors.Count: 1 }] &&
                candidate[0].VisualColors[0].DistanceTo(candidate[1].VisualColors[0]) > 15)
            {
                spatialSnap = candidate;
                break;
            }

            await Task.Delay(20, ct);
        }

        Assert.NotNull(spatialSnap);
        Assert.Equal(0, capture.CreateCount);

        // Disable SpatialScenes live -> both single-segment bulbs converge to identical 1D colours.
        config.Lighting.SpatialScenes = false;
        engine.UpdateConfig(config);

        deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        DeviceSnapshot[]? perDeviceSnap = null;
        while (DateTime.UtcNow < deadline)
        {
            var candidate = Volatile.Read(ref latestSnapshots);
            if (candidate is [{ VisualColors.Count: 1 }, { VisualColors.Count: 1 }] &&
                candidate[0].VisualColors[0].DistanceTo(candidate[1].VisualColors[0]) <= 2)
            {
                perDeviceSnap = candidate;
                break;
            }

            await Task.Delay(20, ct);
        }

        Assert.NotNull(perDeviceSnap);
        Assert.Equal(0, capture.CreateCount);

        await engine.StopAsync();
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

        // Switch live to Scene mode — still zero screen capture.
        config.Lighting.Mode = LightingMode.Scene;
        config.Lighting.SceneId = "ocean";
        engine.UpdateConfig(config);
        await Task.Delay(150, ct);
        Assert.Equal(0, capture.CreateCount);

        // Switch live to ScreenSync — now screen capture starts.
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
