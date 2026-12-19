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
