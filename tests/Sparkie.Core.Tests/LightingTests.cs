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
    public void AllScenes_Descriptions_UsePlainLanguageWithoutColorSpaceJargon()
    {
        string[] forbiddenTerms = ["OKLab", "sRGB", "CIELAB", "Rec.709", "linear RGB"];
        foreach (var scene in LightingScenes.All)
        {
            foreach (var term in forbiddenTerms)
            {
                Assert.DoesNotContain(term, scene.Description, StringComparison.OrdinalIgnoreCase);
            }
        }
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
    public void ConfigStore_NormalizesSolidKelvin_PreservesNullAndClampsRange()
    {
        var legacy = ConfigStore.Deserialize("{\"schemaVersion\":1}");
        ConfigStore.Normalize(legacy);
        Assert.Null(legacy.Lighting.SolidKelvin);

        Assert.Equal([2200, 2700, 3500, 4500, 6500, 8500], LightingScenes.WhiteSwatches.Select(s => s.Kelvin));
        Assert.All(LightingScenes.ColorSwatches, s => Assert.Null(s.Kelvin));

        var cfg = new AppConfig
        {
            Lighting = new LightingSettings { Mode = LightingMode.SolidColor, SolidKelvin = 1200 },
            Devices =
            [
                new DeviceConfig
                {
                    Id = "d1",
                    Name = "Desk Lamp",
                    LightingOverride = new LightingSettings { Mode = LightingMode.SolidColor, SolidKelvin = 12000 },
                },
            ],
        };

        ConfigStore.Normalize(cfg);
        Assert.Equal(LightingSettings.MinKelvin, cfg.Lighting.SolidKelvin);
        Assert.Equal(LightingSettings.MaxKelvin, cfg.Devices[0].LightingOverride!.SolidKelvin);

        cfg.Lighting.SolidKelvin = 4500;
        var roundTripped = ConfigStore.Deserialize(ConfigStore.Serialize(cfg));
        ConfigStore.Normalize(roundTripped);
        Assert.Equal(4500, roundTripped.Lighting.SolidKelvin);
        Assert.Equal(LightingSettings.MaxKelvin, roundTripped.Devices[0].LightingOverride!.SolidKelvin);
    }

    [Fact]
    public async Task LanLightOutput_ColorWc_EmitsNativeKelvinAndBrightness_AndRestoresRgbOnClear()
    {
        var ct = TestContext.Current.CancellationToken;
        var replyPort = LanTransportTests.FreeUdpPort();
        using var device = new FakeGoveeLanDevice(replyPort, "H6008");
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

        var cfg = new DeviceConfig
        {
            Id = "bulb1",
            Name = "Desk Bulb",
            Transport = TransportKind.Lan,
            LanMode = LanStreamMode.ColorWc,
            Address = "127.0.0.1",
            SegmentCount = 1,
            TurnOnWhenSyncStarts = true,
        };

        await using var output = new LanLightOutput(cfg, client, NullLog.Instance);
        output.Start();

        // Submit native Kelvin white at 60% brightness.
        output.Submit([new Rgb(255, 220, 180)], kelvin: 4500, brightnessPercent: 60);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline &&
               (!device.ColorWcFrames.Any(f => f.Color == Rgb.Black && f.Kelvin == 4500) ||
                !device.BrightnessValues.Contains(60)))
        {
            await Task.Delay(20, ct);
        }

        Assert.Contains((Rgb.Black, 4500), device.ColorWcFrames);
        Assert.Contains(60, device.BrightnessValues);

        // Update Kelvin temperature at the same brightness.
        output.Submit([new Rgb(255, 255, 255)], kelvin: 6500, brightnessPercent: 60);
        deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline && !device.ColorWcFrames.Any(f => f.Color == Rgb.Black && f.Kelvin == 6500))
        {
            await Task.Delay(20, ct);
        }

        Assert.Contains((Rgb.Black, 6500), device.ColorWcFrames);

        // Clear Kelvin and send RGB -> sends RGB colorwc with kelvin=0 before restoring hardware brightness to 100%.
        var commandsBeforeRgb = device.Commands.Count;
        var brightnessCountBeforeRgb = device.BrightnessValues.Count;
        var ocean = new Rgb(42, 168, 248);
        output.Submit([ocean], kelvin: 0, brightnessPercent: 0);
        deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline &&
               (!device.ColorWcFrames.Any(f => f.Color == ocean && f.Kelvin == 0) ||
                !device.BrightnessValues.Skip(brightnessCountBeforeRgb).Contains(100)))
        {
            await Task.Delay(20, ct);
        }

        Assert.Contains((ocean, 0), device.ColorWcFrames);
        Assert.Contains(100, device.BrightnessValues.Skip(brightnessCountBeforeRgb));

        var exitCommands = device.Commands.Skip(commandsBeforeRgb)
            .Where(c => c is "colorwc" or "brightness")
            .ToArray();
        var colorWcIndex = Array.IndexOf(exitCommands, "colorwc");
        var brightnessIndex = Array.IndexOf(exitCommands, "brightness");
        Assert.True(colorWcIndex >= 0, $"Expected a colorwc command on Kelvin exit, saw: [{string.Join(", ", exitCommands)}]");
        Assert.True(brightnessIndex >= 0, $"Expected a brightness command on Kelvin exit, saw: [{string.Join(", ", exitCommands)}]");
        Assert.True(colorWcIndex < brightnessIndex, $"Expected colorwc before brightness on Kelvin exit, saw: [{string.Join(", ", exitCommands)}]");

        await output.StopAsync();
    }

    [Fact]
    public async Task SyncEngine_SolidKelvin_DrivesColorWcNativeWhite_AndResetsKelvinOnRgbOrScene()
    {
        var ct = TestContext.Current.CancellationToken;
        var replyPort = LanTransportTests.FreeUdpPort();
        using var device = new FakeGoveeLanDevice(replyPort, "H6008");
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

        var capture = CountingCapture(new Rgb(0, 255, 0));
        await using var engine = new SyncEngine(capture, new LightOutputFactory(client, null, NullLog.Instance), NullLog.Instance);

        var gains3500 = ColorTemperature.ToRgbGains(3500);
        var config = new AppConfig
        {
            Lighting = new LightingSettings
            {
                Mode = LightingMode.SolidColor,
                SolidColor = Rgb.FromUnit(gains3500.X, gains3500.Y, gains3500.Z),
                SolidKelvin = 3500,
                Brightness = 0.70,
            },
            Devices =
            [
                new DeviceConfig
                {
                    Id = "bulb-wc",
                    Name = "Desk Bulb",
                    Transport = TransportKind.Lan,
                    LanMode = LanStreamMode.ColorWc,
                    Address = "127.0.0.1",
                    SegmentCount = 1,
                },
            ],
        };

        engine.Start(config);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline &&
               (!device.ColorWcFrames.Any(f => f.Color == Rgb.Black && f.Kelvin == 3500) ||
                !device.BrightnessValues.Contains(70)))
        {
            await Task.Delay(20, ct);
        }

        Assert.Equal(0, capture.CreateCount);
        Assert.Contains((Rgb.Black, 3500), device.ColorWcFrames);
        Assert.Contains(70, device.BrightnessValues);

        // Clearing SolidKelvin switches back to RGB colorwc with kelvin = 0.
        var framesBeforeRgb = device.ColorWcFrames.Count;
        config.Lighting.SolidKelvin = null;
        config.Lighting.SolidColor = new Rgb(42, 168, 248);
        engine.UpdateConfig(config.Clone());

        deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline &&
               !device.ColorWcFrames.Skip(framesBeforeRgb).Any(f => f.Kelvin == 0 && f.Color.B > 100))
        {
            await Task.Delay(20, ct);
        }

        Assert.Contains(device.ColorWcFrames.Skip(framesBeforeRgb), f => f.Kelvin == 0 && f.Color.B > 100);

        // Re-enabling SolidKelvin and switching to Scene mode resets kelvin to 0.
        config.Lighting.SolidKelvin = 5000;
        engine.UpdateConfig(config.Clone());
        deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline && !device.ColorWcFrames.Any(f => f.Color == Rgb.Black && f.Kelvin == 5000))
        {
            await Task.Delay(20, ct);
        }

        var framesBeforeScene = device.ColorWcFrames.Count;
        config.Lighting.Mode = LightingMode.Scene;
        config.Lighting.SceneId = "ocean";
        engine.UpdateConfig(config.Clone());

        deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline &&
               !device.ColorWcFrames.Skip(framesBeforeScene).Any(f => f.Kelvin == 0 && f.Color != Rgb.Black))
        {
            await Task.Delay(20, ct);
        }

        Assert.Contains(device.ColorWcFrames.Skip(framesBeforeScene), f => f.Kelvin == 0 && f.Color != Rgb.Black);
        Assert.Equal(0, capture.CreateCount);

        await engine.StopAsync();
    }

    [Fact]
    public async Task SyncEngine_SolidKelvin_ZeroDeviceBrightness_FallsBackToRgbBlack()
    {
        var ct = TestContext.Current.CancellationToken;
        var replyPort = LanTransportTests.FreeUdpPort();
        using var device = new FakeGoveeLanDevice(replyPort, "H6008");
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

        var capture = CountingCapture(new Rgb(0, 255, 0));
        await using var engine = new SyncEngine(capture, new LightOutputFactory(client, null, NullLog.Instance), NullLog.Instance);

        var gains3500 = ColorTemperature.ToRgbGains(3500);
        var config = new AppConfig
        {
            Lighting = new LightingSettings
            {
                Mode = LightingMode.SolidColor,
                SolidColor = Rgb.FromUnit(gains3500.X, gains3500.Y, gains3500.Z),
                SolidKelvin = 3500,
                Brightness = 1.0,
            },
            Devices =
            [
                new DeviceConfig
                {
                    Id = "bulb-wc-zero",
                    Name = "Desk Bulb",
                    Transport = TransportKind.Lan,
                    LanMode = LanStreamMode.ColorWc,
                    Address = "127.0.0.1",
                    SegmentCount = 1,
                    Brightness = 0.0,
                },
            ],
        };

        engine.Start(config);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline && !device.ColorWcFrames.Any(f => f.Color == Rgb.Black && f.Kelvin == 0))
        {
            await Task.Delay(20, ct);
        }

        Assert.Contains((Rgb.Black, 0), device.ColorWcFrames);
        Assert.DoesNotContain(device.ColorWcFrames, f => f.Kelvin > 0);
        Assert.DoesNotContain(1, device.BrightnessValues);

        // Raising brightness enters native Kelvin mode; muting back to 0% sends ColorWc(Black, 0) before Brightness(100).
        config.Devices[0].Brightness = 0.6;
        engine.UpdateConfig(config.Clone());
        deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline &&
               (!device.ColorWcFrames.Any(f => f.Color == Rgb.Black && f.Kelvin == 3500) ||
                !device.BrightnessValues.Contains(60)))
        {
            await Task.Delay(20, ct);
        }

        Assert.Contains((Rgb.Black, 3500), device.ColorWcFrames);
        Assert.Contains(60, device.BrightnessValues);

        var commandsBeforeMute = device.Commands.Count;
        var framesBeforeMute = device.ColorWcFrames.Count;
        var brightnessBeforeMute = device.BrightnessValues.Count;
        config.Devices[0].Brightness = 0.0;
        engine.UpdateConfig(config.Clone());

        deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline &&
               (!device.ColorWcFrames.Skip(framesBeforeMute).Any(f => f.Color == Rgb.Black && f.Kelvin == 0) ||
                !device.BrightnessValues.Skip(brightnessBeforeMute).Contains(100)))
        {
            await Task.Delay(20, ct);
        }

        Assert.Contains((Rgb.Black, 0), device.ColorWcFrames.Skip(framesBeforeMute));
        Assert.DoesNotContain(1, device.BrightnessValues.Skip(brightnessBeforeMute));
        Assert.Contains(100, device.BrightnessValues.Skip(brightnessBeforeMute));

        var muteCommands = device.Commands.Skip(commandsBeforeMute)
            .Where(c => c is "colorwc" or "brightness")
            .ToArray();
        var colorWcIndex = Array.IndexOf(muteCommands, "colorwc");
        var brightnessIndex = Array.IndexOf(muteCommands, "brightness");
        Assert.True(colorWcIndex >= 0, $"Expected a colorwc command on Kelvin mute, saw: [{string.Join(", ", muteCommands)}]");
        Assert.True(brightnessIndex >= 0, $"Expected a brightness command on Kelvin mute, saw: [{string.Join(", ", muteCommands)}]");
        Assert.True(colorWcIndex < brightnessIndex, $"Expected colorwc before brightness on Kelvin mute, saw: [{string.Join(", ", muteCommands)}]");

        await engine.StopAsync();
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
    public void ResolveSpatialCoordinates_UsesRoomTransforms_WithRotationFlipsOutsideMonitorNormalization_AndFallback()
    {
        // A horizontal 4-segment strip with a saved room transform rotated 90 deg and flipped horizontally
        // must use room-space segment coordinates rather than its screen-sampling zones.
        var strip = new DeviceConfig
        {
            Id = "strip-room",
            Name = "Room Strip",
            SegmentCount = 4,
            CanvasX = 0.5,
            CanvasY = 0.5,
            CanvasScale = 1.0,
            CanvasRotationDeg = 0.0,
        };
        RectN?[] dummyZones = [RectN.Full, RectN.Full, RectN.Full, RectN.Full];

        var unflipped = SyncEngine.ResolveSpatialCoordinates([(dummyZones, null, 4, strip, null)])[0];
        Assert.True(unflipped[0].X < unflipped[3].X, "Unflipped horizontal strip should increase left-to-right.");

        strip.CanvasFlipX = true;
        var flipped = SyncEngine.ResolveSpatialCoordinates([(dummyZones, null, 4, strip, null)])[0];
        Assert.True(flipped[0].X > flipped[3].X, "FlipX should mirror spatial coordinates right-to-left.");
        Assert.Equal(unflipped[0].X, flipped[3].X, 4);

        strip.CanvasFlipX = null;
        strip.CanvasRotationDeg = 90.0;
        var rotated = SyncEngine.ResolveSpatialCoordinates([(dummyZones, null, 4, strip, null)])[0];
        Assert.True(MathF.Abs(rotated[3].Y - rotated[0].Y) > 0.2f, "90-degree rotated strip should span vertically in spatial coords.");

        // Moving a lamp outside [0..1] monitor bounds shifts its relative phase against a monitor light without clamping to 1.0.
        var monitorBulb = new DeviceConfig
        {
            Id = "monitor-bulb",
            Name = "Monitor Bulb",
            Sku = "H6008",
            SegmentCount = 1,
            CanvasX = 0.5,
            CanvasY = 0.5,
            CanvasScale = 1.0,
            CanvasRotationDeg = 0.0,
        };
        var floorLamp = new DeviceConfig
        {
            Id = "floor-lamp",
            Name = "Floor Lamp",
            Sku = "H6008",
            SegmentCount = 1,
            CanvasX = 1.0,
            CanvasY = 0.5,
            CanvasScale = 1.0,
            CanvasRotationDeg = 0.0,
        };

        var atEdge = SyncEngine.ResolveSpatialCoordinates(
        [
            ([RectN.Full], null, 1, monitorBulb, null),
            ([RectN.Full], null, 1, floorLamp, null),
        ]);
        floorLamp.CanvasX = 1.35;
        var outsideEdge = SyncEngine.ResolveSpatialCoordinates(
        [
            ([RectN.Full], null, 1, monitorBulb, null),
            ([RectN.Full], null, 1, floorLamp, null),
        ]);

        var edgeDelta = atEdge[1][0].X - atEdge[0][0].X;
        var outsideDelta = outsideEdge[1][0].X - outsideEdge[0][0].X;
        Assert.True(outsideDelta > edgeDelta + 0.05f,
            $"Expected lamp outside monitor edge to increase relative spatial phase separation (edge={edgeDelta:F3}, outside={outsideDelta:F3}).");

        // Mixed: a legacy device without room transform falls back to its screen zone center while sibling uses room transform.
        var legacyDevice = new DeviceConfig
        {
            Id = "legacy",
            Name = "Legacy",
            SegmentCount = 1,
        };
        var mixed = SyncEngine.ResolveSpatialCoordinates(
        [
            ([new RectN(0.0, 0.0, 0.2, 1.0)], null, 1, legacyDevice, null),
            ([RectN.Full], null, 1, floorLamp, null),
        ]);
        Assert.True(mixed[0][0].X < 0.2f);
        Assert.True(mixed[1][0].X > 0.95f);

        // Two single-segment bulbs sharing the exact same room-canvas point are deterministically staggered.
        var bulbA = new DeviceConfig { Id = "a", Sku = "H6008", SegmentCount = 1, CanvasX = 1.2, CanvasY = 0.6 };
        var bulbB = new DeviceConfig { Id = "b", Sku = "H6008", SegmentCount = 1, CanvasX = 1.2, CanvasY = 0.6 };
        var stacked = SyncEngine.ResolveSpatialCoordinates(
        [
            ([RectN.Full], null, 1, bulbA, null),
            ([RectN.Full], null, 1, bulbB, null),
        ]);
        Assert.Equal(0.25f, stacked[0][0].X, 4);
        Assert.Equal(0.75f, stacked[1][0].X, 4);
        Assert.Equal(stacked[0][0].Y, stacked[1][0].Y, 4);
    }

    [Fact]
    public void ResolveSpatialCoordinates_KeepsUnplacedLampsOnTheirSharedScreenEdge()
    {
        // Two lamps following the left edge stay on the left; only whole-screen defaults are spread across the wave.
        var leftEdge = new RectN(0.0, 0.0, 0.2, 1.0);
        var coords = SyncEngine.ResolveSpatialCoordinates([([leftEdge], null, 1), ([leftEdge], null, 1)]);

        Assert.All(coords, c => Assert.Equal(0.1f, c[0].X, 4));
        Assert.All(coords, c => Assert.Equal(0.5f, c[0].Y, 4));
    }

    [Fact]
    public async Task SyncEngine_UpdateConfig_RecomputesSpatialCoordsLive_WhenRoomTransformCommitsOrResets()
    {
        var ct = TestContext.Current.CancellationToken;
        var replyPort = LanTransportTests.FreeUdpPort();
        using var deviceA = new FakeGoveeLanDevice(replyPort, "H6008");
        using var deviceB = new FakeGoveeLanDevice(replyPort, "H6008");
        using var client = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            CommandPort = deviceA.CommandPort,
            ScanPort = deviceA.ScanPort,
            ListenPort = replyPort,
            UseMulticast = false,
            UseBroadcast = false,
            CommandSpacing = TimeSpan.Zero,
        });
        client.Start();

        var capture = CountingCapture(new Rgb(0, 255, 0));
        await using var engine = new SyncEngine(capture, new LightOutputFactory(client, null, NullLog.Instance), NullLog.Instance);

        DeviceSnapshot[]? latestSnapshots = null;
        engine.SnapshotReady += snap =>
        {
            if (snap.Devices.Count == 2)
            {
                Volatile.Write(ref latestSnapshots, [.. snap.Devices]);
            }
        };

        // Both bulbs share identical FullScreen zones, so without room transforms their fallback X is staggered,
        // and moving bulbB's room transform far right via UpdateConfig immediately updates spatial output without restart.
        var config = new AppConfig
        {
            Lighting = new LightingSettings
            {
                Mode = LightingMode.Scene,
                SceneId = "rainbow",
                Brightness = 1.0,
                SceneSpeed = 0.1,
                SpatialScenes = true,
                SceneDirectionDegrees = 0.0,
            },
            Devices =
            [
                new DeviceConfig
                {
                    Id = "bulb-a",
                    Name = "Bulb A",
                    Sku = "H6008",
                    Transport = TransportKind.Lan,
                    LanMode = LanStreamMode.Razer,
                    Address = "127.0.0.1",
                    SegmentCount = 1,
                    RazerStartDelayMs = 0,
                    Runs = [new SegmentRun { Start = 0, Count = 1, Edge = EdgePreset.FullScreen }],
                    CanvasX = 0.05,
                    CanvasY = 0.5,
                },
                new DeviceConfig
                {
                    Id = "bulb-b",
                    Name = "Bulb B",
                    Sku = "H6008",
                    Transport = TransportKind.Lan,
                    LanMode = LanStreamMode.Razer,
                    Address = "127.0.0.2",
                    SegmentCount = 1,
                    RazerStartDelayMs = 0,
                    Runs = [new SegmentRun { Start = 0, Count = 1, Edge = EdgePreset.FullScreen }],
                    CanvasX = 0.08,
                    CanvasY = 0.5,
                },
            ],
        };

        engine.Start(config);

        // Wait for both bulbs to render nearly identical colours when placed side-by-side at X=0.05 and X=0.08.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        var closeInitially = false;
        while (DateTime.UtcNow < deadline)
        {
            var snaps = Volatile.Read(ref latestSnapshots);
            if (snaps is [{ VisualColors.Count: 1 }, { VisualColors.Count: 1 }])
            {
                var a = snaps[0].VisualColors[0];
                var b = snaps[1].VisualColors[0];
                if ((a.R + a.G + a.B) > 20 && a.DistanceTo(b) < 25)
                {
                    closeInitially = true;
                    break;
                }
            }

            await Task.Delay(20, ct);
        }

        Assert.True(closeInitially, "Expected side-by-side room-placed bulbs to render similar spatial colours initially.");

        // Move Bulb B outside the right monitor edge without restarting sync.
        config.Devices[1].CanvasX = 1.35;
        engine.UpdateConfig(config);

        deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        var separated = false;
        while (DateTime.UtcNow < deadline)
        {
            var snaps = Volatile.Read(ref latestSnapshots);
            if (snaps is [{ VisualColors.Count: 1 }, { VisualColors.Count: 1 }] &&
                snaps[0].VisualColors[0].DistanceTo(snaps[1].VisualColors[0]) > 35)
            {
                separated = true;
                break;
            }

            await Task.Delay(20, ct);
        }

        Assert.True(separated, "Expected UpdateConfig with new room transform to immediately separate spatial scene phases without restarting sync.");

        // Reset both room transforms back to legacy without restarting sync.
        RoomTransform.Clear(config.Devices[0]);
        RoomTransform.Clear(config.Devices[1]);
        engine.UpdateConfig(config);
        Assert.True(engine.IsRunning);
        Assert.Equal(0, capture.CreateCount);
        await engine.StopAsync();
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

        var capture = CountingCapture(new Rgb(0, 255, 0));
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

        var capture = CountingCapture(new Rgb(0, 255, 0));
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

        var capture = CountingCapture(new Rgb(0, 255, 0));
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
        var capture = CountingCapture(dimGray);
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

        var capture = CountingCapture(new Rgb(0, 255, 0));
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

        var capture = CountingCapture(new Rgb(0, 255, 0));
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
        var capture = CountingCapture(new Rgb(0, 255, 0));
        var timing = new CountingPrecisionTiming();
        await using var engine = new SyncEngine(
            capture,
            new LightOutputFactory(client, new DelegateBluetoothPlatform(bleLink), NullLog.Instance),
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
        var capture = CountingCapture(darkGrey);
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

    [Fact]
    public void DeviceConfig_LightingOverride_NormalizesClonesAndRoundTrips_WithLegacyCompat()
    {
        // Legacy JSON without lightingOverride must deserialize as null.
        const string legacyJson = """
            {
              "schemaVersion": 1,
              "devices": [
                {
                  "id": "legacy-dev",
                  "name": "Monitor Bars",
                  "transport": "Lan",
                  "address": "192.168.1.50"
                }
              ]
            }
            """;
        var legacy = ConfigStore.Deserialize(legacyJson);
        Assert.Single(legacy.Devices);
        Assert.Null(legacy.Devices[0].LightingOverride);

        // Clone deep-copies LightingOverride and preserves null.
        var withoutOverride = new DeviceConfig { Id = "d1", Name = "Bars" };
        Assert.Null(withoutOverride.Clone().LightingOverride);

        var withOverride = new DeviceConfig
        {
            Id = "d2",
            Name = "Desk Lamp",
            LightingOverride = new LightingSettings
            {
                Mode = LightingMode.SolidColor,
                SolidColor = new Rgb(255, 160, 80),
                Brightness = 0.75,
                SceneId = "sunset",
                SceneSpeed = 1.4,
            },
        };
        var cloned = withOverride.Clone();
        Assert.NotNull(cloned.LightingOverride);
        Assert.NotSame(withOverride.LightingOverride, cloned.LightingOverride);
        Assert.Equal(LightingMode.SolidColor, cloned.LightingOverride!.Mode);
        Assert.Equal(new Rgb(255, 160, 80), cloned.LightingOverride.SolidColor);

        cloned.LightingOverride.Mode = LightingMode.Scene;
        cloned.LightingOverride.SolidColor = new Rgb(10, 20, 30);
        Assert.Equal(LightingMode.SolidColor, withOverride.LightingOverride.Mode);
        Assert.Equal(new Rgb(255, 160, 80), withOverride.LightingOverride.SolidColor);

        // ConnectionKey must ignore LightingOverride so mode switches never reconnect outputs.
        var keyBefore = LightOutputFactory.ConnectionKey(withoutOverride);
        withoutOverride.LightingOverride = new LightingSettings { Mode = LightingMode.Scene, SceneId = "ocean" };
        Assert.Equal(keyBefore, LightOutputFactory.ConnectionKey(withoutOverride));

        // ConfigStore.Normalize clamps out-of-range override fields and leaves null overrides null.
        var cfg = new AppConfig
        {
            Devices =
            [
                new DeviceConfig { Id = "shared", Name = "Shared Bars" },
                new DeviceConfig
                {
                    Id = "overridden",
                    Name = "Desk Lamp",
                    LightingOverride = new LightingSettings
                    {
                        Mode = (LightingMode)999,
                        SolidColor = new Rgb(240, 120, 40),
                        Brightness = 5.0,
                        SceneId = "does-not-exist",
                        SceneSpeed = -2.0,
                    },
                },
            ],
        };

        ConfigStore.Normalize(cfg);
        Assert.Null(cfg.Devices[0].LightingOverride);
        var norm = cfg.Devices[1].LightingOverride!;
        Assert.Equal(LightingMode.ScreenSync, norm.Mode);
        Assert.Equal(LightingSettings.MaxBrightness, norm.Brightness, 4);
        Assert.Equal(LightingSettings.MinSceneSpeed, norm.SceneSpeed, 4);
        Assert.Equal("aurora", norm.SceneId);

        // JSON serialization round-trips LightingOverride.
        norm.Mode = LightingMode.SolidColor;
        var roundTripped = ConfigStore.Deserialize(ConfigStore.Serialize(cfg));
        Assert.Null(roundTripped.Devices[0].LightingOverride);
        Assert.NotNull(roundTripped.Devices[1].LightingOverride);
        Assert.Equal(LightingMode.SolidColor, roundTripped.Devices[1].LightingOverride!.Mode);
        Assert.Equal(new Rgb(240, 120, 40), roundTripped.Devices[1].LightingOverride!.SolidColor);
    }

    [Fact]
    public async Task SyncEngine_MixedMode_DrivesScreenSyncAndAmbientIndependently_AndDisposesCaptureWithoutReconnects()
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

        var screenGreen = new Rgb(0, 240, 0);
        var lampWarm = new Rgb(255, 100, 20);
        var capture = CountingCapture(screenGreen);
        await using var engine = new SyncEngine(capture, new LightOutputFactory(client, null, NullLog.Instance), NullLog.Instance);

        var config = new AppConfig
        {
            Lighting = new LightingSettings { Mode = LightingMode.ScreenSync },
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
            Devices =
            [
                new DeviceConfig
                {
                    Id = "sync-bars",
                    Name = "Monitor Bars",
                    Transport = TransportKind.Lan,
                    LanMode = LanStreamMode.Razer,
                    Address = "127.0.0.1",
                    SegmentCount = 4,
                    RazerStartDelayMs = 0,
                    Runs = [new SegmentRun { Start = 0, Count = 4, Edge = EdgePreset.FullScreen }],
                },
                new DeviceConfig
                {
                    Id = "ambient-lamp",
                    Name = "Desk Lamp",
                    Transport = TransportKind.Lan,
                    LanMode = LanStreamMode.Razer,
                    Address = "127.0.0.1",
                    SegmentCount = 6,
                    RazerStartDelayMs = 0,
                    Runs = [new SegmentRun { Start = 0, Count = 6, Edge = EdgePreset.FullScreen }],
                    LightingOverride = new LightingSettings
                    {
                        Mode = LightingMode.SolidColor,
                        SolidColor = lampWarm,
                        Brightness = 1.0,
                    },
                },
            ],
        };

        engine.Start(config);

        // Light A (4 segments) gets ScreenSync green while Light B (6 segments) gets SolidColor warm orange.
        var syncFrame = await device.WaitForRazerFrameAsync(
            f => f.Length == 4 && f.All(c => c.DistanceTo(screenGreen) <= 6),
            TimeSpan.FromSeconds(5));
        var solidFrame = await device.WaitForRazerFrameAsync(
            f => f.Length == 6 && f.All(c => c.DistanceTo(lampWarm) <= 6),
            TimeSpan.FromSeconds(5));
        Assert.Equal(4, syncFrame.Length);
        Assert.Equal(6, solidFrame.Length);
        Assert.Equal(1, capture.CreateCount);
        Assert.Equal(0, capture.DisposeCount);

        var enablesBefore = device.RazerEnables;
        Assert.True(enablesBefore >= 2);

        // Switch Light B live to Scene mode while Light A stays in ScreenSync — no reconnects.
        config.Devices[1].LightingOverride = new LightingSettings
        {
            Mode = LightingMode.Scene,
            SceneId = "ocean",
            Brightness = 1.0,
            SceneSpeed = 1.5,
        };
        engine.UpdateConfig(config);
        await device.WaitForRazerFrameAsync(
            f => f.Length == 6 && f.Any(c => c.DistanceTo(lampWarm) > 25),
            TimeSpan.FromSeconds(5));
        Assert.Equal(enablesBefore, device.RazerEnables);

        // Switch Light A to SolidColor too — now zero slots use ScreenSync, so capture must be disposed without reconnecting outputs.
        var lampBlue = new Rgb(20, 90, 255);
        config.Devices[0].LightingOverride = new LightingSettings
        {
            Mode = LightingMode.SolidColor,
            SolidColor = lampBlue,
            Brightness = 1.0,
        };
        engine.UpdateConfig(config);

        await device.WaitForRazerFrameAsync(
            f => f.Length == 4 && f.All(c => c.DistanceTo(lampBlue) <= 6),
            TimeSpan.FromSeconds(5));

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline && capture.DisposeCount == 0)
        {
            await Task.Delay(20, ct);
        }

        Assert.Equal(1, capture.DisposeCount);
        Assert.Equal(enablesBefore, device.RazerEnables);

        await engine.StopAsync();
    }

    [Fact]
    public async Task SyncEngine_MixedMode_CaptureFailure_DoesNotFreezeAmbientSlot()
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

        var failingCapture = new FailingCaptureProvider();
        await using var engine = new SyncEngine(failingCapture, new LightOutputFactory(client, null, NullLog.Instance), NullLog.Instance);

        var lampColor = new Rgb(255, 80, 30);
        var config = new AppConfig
        {
            Lighting = new LightingSettings { Mode = LightingMode.ScreenSync },
            Devices =
            [
                new DeviceConfig
                {
                    Id = "sync-bars",
                    Name = "Monitor Bars",
                    Transport = TransportKind.Lan,
                    LanMode = LanStreamMode.Razer,
                    Address = "127.0.0.1",
                    SegmentCount = 4,
                    RazerStartDelayMs = 0,
                    Runs = [new SegmentRun { Start = 0, Count = 4, Edge = EdgePreset.FullScreen }],
                },
                new DeviceConfig
                {
                    Id = "ambient-lamp",
                    Name = "Desk Lamp",
                    Transport = TransportKind.Lan,
                    LanMode = LanStreamMode.Razer,
                    Address = "127.0.0.1",
                    SegmentCount = 6,
                    RazerStartDelayMs = 0,
                    Runs = [new SegmentRun { Start = 0, Count = 6, Edge = EdgePreset.FullScreen }],
                    LightingOverride = new LightingSettings
                    {
                        Mode = LightingMode.SolidColor,
                        SolidColor = lampColor,
                        Brightness = 1.0,
                    },
                },
            ],
        };

        engine.Start(config);

        // Even though capture throws on Create (and enters retry backoff), the ambient slot must still receive frames promptly.
        await device.WaitForRazerFrameAsync(
            f => f.Length == 6 && f.All(c => c.DistanceTo(lampColor) <= 6),
            TimeSpan.FromSeconds(3));
        Assert.True(failingCapture.CreateAttempts >= 1);

        // Updating the ambient colour during capture backoff must apply immediately without waiting for backoff to expire.
        var updatedColor = new Rgb(40, 120, 255);
        config.Devices[1].LightingOverride!.SolidColor = updatedColor;
        engine.UpdateConfig(config);

        await device.WaitForRazerFrameAsync(
            f => f.Length == 6 && f.All(c => c.DistanceTo(updatedColor) <= 6),
            TimeSpan.FromSeconds(1));

        await Task.Delay(50, ct);
        await engine.StopAsync();
    }

    [Fact]
    public async Task SyncEngine_GlobalSceneClock_KeepsAddedReconnectedAndRecoveredLightsInPhase()
    {
        var ct = TestContext.Current.CancellationToken;
        var replyPort = LanTransportTests.FreeUdpPort();
        using var device = new FakeGoveeLanDevice(replyPort, "H6008");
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

        var screenGreen = new Rgb(0, 255, 0);
        var capture = CountingCapture(screenGreen);
        await using var engine = new SyncEngine(capture, new LightOutputFactory(client, null, NullLog.Instance), NullLog.Instance);

        EngineSnapshot? latestSnapshot = null;
        engine.SnapshotReady += snap => Volatile.Write(ref latestSnapshot, snap);

        static DeviceConfig MakeBulb(string id, string address) => new()
        {
            Id = id,
            Name = id,
            Transport = TransportKind.Lan,
            LanMode = LanStreamMode.Razer,
            Address = address,
            SegmentCount = 1,
            MaxFps = 60,
            RazerStartDelayMs = 0,
            Runs = [new SegmentRun { Start = 0, Count = 1, Edge = EdgePreset.FullScreen }],
        };

        async Task<Rgb> WaitForBulbColorAsync(string deviceId, Func<Rgb, bool> predicate)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                var snap = Volatile.Read(ref latestSnapshot);
                var dev = snap?.Devices.FirstOrDefault(d => d.DeviceId == deviceId);
                if (dev is { VisualColors.Count: 1 } && predicate(dev.VisualColors[0]))
                {
                    return dev.VisualColors[0];
                }

                await Task.Delay(20, ct);
            }

            throw new TimeoutException($"Timed out waiting for {deviceId} color condition.");
        }

        async Task<(Rgb A, Rgb B)> WaitForPairAsync(Func<Rgb, Rgb, bool> predicate)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                var snap = Volatile.Read(ref latestSnapshot);
                if (snap is not null)
                {
                    var a = snap.Devices.FirstOrDefault(d => d.DeviceId == "bulb-a");
                    var b = snap.Devices.FirstOrDefault(d => d.DeviceId == "bulb-b");
                    if (a is { VisualColors.Count: 1 } && b is { VisualColors.Count: 1 } &&
                        predicate(a.VisualColors[0], b.VisualColors[0]))
                    {
                        return (a.VisualColors[0], b.VisualColors[0]);
                    }
                }

                await Task.Delay(20, ct);
            }

            throw new TimeoutException("Timed out waiting for bulb pair condition.");
        }

        async Task AssertInPhaseWhileMovingAsync()
        {
            var (matchedA, _) = await WaitForPairAsync((a, b) => a.DistanceTo(b) <= 3);
            var (movedA, movedB) = await WaitForPairAsync((a, b) => a.DistanceTo(matchedA) > 15 && a.DistanceTo(b) <= 3);
            Assert.InRange(movedA.DistanceTo(movedB), 0, 3);
        }

        var config = new AppConfig
        {
            Lighting = new LightingSettings
            {
                Mode = LightingMode.Scene,
                SceneId = "rainbow",
                Brightness = 1.0,
                SceneSpeed = 1.5,
                SpatialScenes = false,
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
            Devices = [MakeBulb("bulb-a", "127.0.0.1")],
        };

        engine.Start(config);

        // Let bulb-a advance well past t=0 before adding bulb-b.
        var initialA = await WaitForBulbColorAsync("bulb-a", c => c != Rgb.Black);
        await WaitForBulbColorAsync("bulb-a", c => c.DistanceTo(initialA) > 40);

        // 1. Newly added light joins the shared global scene phase.
        config.Devices.Add(MakeBulb("bulb-b", "127.0.0.2"));
        engine.UpdateConfig(config);
        await AssertInPhaseWhileMovingAsync();

        // 2. Reconnected light (connection-key change constructs a fresh DeviceSlot) stays in phase.
        config.Devices[1].Address = "127.0.0.3";
        engine.UpdateConfig(config);
        await AssertInPhaseWhileMovingAsync();

        // 3. Light exiting TestPattern returns in phase with the uninterrupted light.
        var aBeforeTest = await WaitForBulbColorAsync("bulb-a", _ => true);
        engine.SetTestPattern("bulb-b", TestPattern.Red);
        await WaitForPairAsync((a, b) => b == new Rgb(255, 0, 0) && a.DistanceTo(aBeforeTest) > 30);
        engine.SetTestPattern("bulb-b", null);
        await AssertInPhaseWhileMovingAsync();

        // 4. Light exiting StaticFrame returns in phase with the uninterrupted light.
        var aBeforeStatic = await WaitForBulbColorAsync("bulb-a", _ => true);
        engine.SetStaticFrame("bulb-b", [new Rgb(0, 0, 255)]);
        await WaitForPairAsync((a, b) => b == new Rgb(0, 0, 255) && a.DistanceTo(aBeforeStatic) > 30);
        engine.ClearStaticFrame("bulb-b");
        await AssertInPhaseWhileMovingAsync();

        // 5. Light clearing a temporary SolidColor override returns in phase.
        var aBeforeSolid = await WaitForBulbColorAsync("bulb-a", _ => true);
        config.Devices[1].LightingOverride = new LightingSettings
        {
            Mode = LightingMode.SolidColor,
            SolidColor = new Rgb(255, 255, 255),
            Brightness = 1.0,
        };
        engine.UpdateConfig(config);
        await WaitForPairAsync((a, b) => b.DistanceTo(new Rgb(255, 255, 255)) <= 4 && a.DistanceTo(aBeforeSolid) > 30);
        config.Devices[1].LightingOverride = null;
        engine.UpdateConfig(config);
        await AssertInPhaseWhileMovingAsync();
        Assert.Equal(0, capture.CreateCount);

        // 6. Light clearing a temporary ScreenSync override returns in phase (mixed screen-sync loop branch).
        var aBeforeSync = await WaitForBulbColorAsync("bulb-a", _ => true);
        config.Devices[1].LightingOverride = new LightingSettings { Mode = LightingMode.ScreenSync };
        engine.UpdateConfig(config);
        await WaitForPairAsync((a, b) => capture.CreateCount > 0 && b.DistanceTo(screenGreen) <= 4 && a.DistanceTo(aBeforeSync) > 30);
        config.Devices[1].LightingOverride = null;
        engine.UpdateConfig(config);
        await AssertInPhaseWhileMovingAsync();

        await engine.StopAsync();
    }

    [Fact]
    public async Task SyncEngine_CustomSpeedLightingOverride_AdvancesIndependentlyOfGlobalSceneClock()
    {
        var ct = TestContext.Current.CancellationToken;
        var replyPort = LanTransportTests.FreeUdpPort();
        using var device = new FakeGoveeLanDevice(replyPort, "H6008");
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

        var capture = CountingCapture(new Rgb(0, 255, 0));
        await using var engine = new SyncEngine(capture, new LightOutputFactory(client, null, NullLog.Instance), NullLog.Instance);

        EngineSnapshot? latestSnapshot = null;
        engine.SnapshotReady += snap => Volatile.Write(ref latestSnapshot, snap);

        async Task<(Rgb Global, Rgb Custom)> WaitForPairAsync(Func<Rgb, Rgb, bool> predicate)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                var snap = Volatile.Read(ref latestSnapshot);
                if (snap is not null)
                {
                    var g = snap.Devices.FirstOrDefault(d => d.DeviceId == "global-bulb");
                    var c = snap.Devices.FirstOrDefault(d => d.DeviceId == "custom-bulb");
                    if (g is { VisualColors.Count: 1 } && c is { VisualColors.Count: 1 } &&
                        predicate(g.VisualColors[0], c.VisualColors[0]))
                    {
                        return (g.VisualColors[0], c.VisualColors[0]);
                    }
                }

                await Task.Delay(20, ct);
            }

            throw new TimeoutException("Timed out waiting for global/custom bulb pair condition.");
        }

        var config = new AppConfig
        {
            Lighting = new LightingSettings
            {
                Mode = LightingMode.Scene,
                SceneId = "rainbow",
                Brightness = 1.0,
                SceneSpeed = 0.5,
                SpatialScenes = false,
            },
            Devices =
            [
                new DeviceConfig
                {
                    Id = "global-bulb",
                    Name = "Global Bulb",
                    Transport = TransportKind.Lan,
                    LanMode = LanStreamMode.Razer,
                    Address = "127.0.0.1",
                    SegmentCount = 1,
                    MaxFps = 60,
                    RazerStartDelayMs = 0,
                    Runs = [new SegmentRun { Start = 0, Count = 1, Edge = EdgePreset.FullScreen }],
                },
                new DeviceConfig
                {
                    Id = "custom-bulb",
                    Name = "Custom Speed Bulb",
                    Transport = TransportKind.Lan,
                    LanMode = LanStreamMode.Razer,
                    Address = "127.0.0.2",
                    SegmentCount = 1,
                    MaxFps = 60,
                    RazerStartDelayMs = 0,
                    Runs = [new SegmentRun { Start = 0, Count = 1, Edge = EdgePreset.FullScreen }],
                    LightingOverride = new LightingSettings
                    {
                        Mode = LightingMode.Scene,
                        SceneId = "rainbow",
                        Brightness = 1.0,
                        SceneSpeed = 3.0,
                        SpatialScenes = false,
                    },
                },
            ],
        };

        engine.Start(config);

        // Custom-speed override (3.0x) must diverge from the global clock (0.5x).
        var (globalColor, customColor) = await WaitForPairAsync((g, c) => g != Rgb.Black && c != Rgb.Black && g.DistanceTo(c) > 40);
        Assert.True(globalColor.DistanceTo(customColor) > 40);

        // Clearing the override snaps the light back to the shared global clock.
        config.Devices[1].LightingOverride = null;
        engine.UpdateConfig(config);

        var (rejoinedGlobal, rejoinedCustom) = await WaitForPairAsync((g, c) => g.DistanceTo(c) <= 3);
        Assert.InRange(rejoinedGlobal.DistanceTo(rejoinedCustom), 0, 3);
        Assert.Equal(0, capture.CreateCount);

        await engine.StopAsync();
    }

    [Fact]
    public async Task SyncEngine_PerDeviceScene_UnifiesContiguousAndNonContiguousGroups_AndConsolidatesBleSchedulerPackets()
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

        var capture = CountingCapture(new Rgb(0, 255, 0));
        await using var engine = new SyncEngine(capture, new LightOutputFactory(client, null, NullLog.Instance), NullLog.Instance);

        DeviceSnapshot? latestSnapshot = null;
        engine.SnapshotReady += snap =>
        {
            if (snap.Devices.Count > 0)
            {
                Volatile.Write(ref latestSnapshot, snap.Devices[0]);
            }
        };

        var config = new AppConfig
        {
            Lighting = new LightingSettings
            {
                Mode = LightingMode.Scene,
                SceneId = "rainbow",
                Brightness = 1.0,
                SceneSpeed = 1.0,
                SpatialScenes = false,
            },
            Devices =
            [
                new DeviceConfig
                {
                    Id = "grouped-strip",
                    Name = "Grouped Strip",
                    Transport = TransportKind.Lan,
                    LanMode = LanStreamMode.Razer,
                    Address = "127.0.0.1",
                    SegmentCount = 16,
                    RazerStartDelayMs = 0,
                    Runs = [new SegmentRun { Start = 0, Count = 16, Edge = EdgePreset.FullScreen }],
                    Groups =
                    [
                        new SegmentGroup { Start = 0, Count = 4 },
                        new SegmentGroup { Members = [5, 8, 11, 14] },
                    ],
                },
            ],
        };

        engine.Start(config);

        // Wait for a rendered 16-segment frame (which also exercises LAN Razer spatial dithering).
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        DeviceSnapshot? groupedSnap = null;
        while (DateTime.UtcNow < deadline)
        {
            var candidate = Volatile.Read(ref latestSnapshot);
            if (candidate is { VisualColors.Count: 16, Colors.Count: 16 } &&
                candidate.VisualColors[4].DistanceTo(candidate.VisualColors[15]) > 10)
            {
                groupedSnap = candidate;
                break;
            }

            await Task.Delay(20, ct);
        }

        Assert.NotNull(groupedSnap);
        Assert.Equal(0, capture.CreateCount);

        var visual = groupedSnap!.VisualColors;
        var hardware = groupedSnap.Colors;

        // Contiguous group (0, 1, 2, 3) shares one exact colour in both visual and hardware outputs.
        for (var i = 1; i < 4; i++)
        {
            Assert.Equal(visual[0], visual[i]);
            Assert.Equal(hardware[0], hardware[i]);
        }

        // Non-contiguous group (5, 8, 11, 14) shares one exact colour in both visual and hardware outputs.
        int[] nonContiguous = [5, 8, 11, 14];
        foreach (var idx in nonContiguous)
        {
            Assert.Equal(visual[5], visual[idx]);
            Assert.Equal(hardware[5], hardware[idx]);
        }

        // SegmentScheduler consolidates each group into a single bitmask packet (at most 10 unique packets for 16 segments).
        var scheduler = new SegmentScheduler(16)
        {
            ChangeThreshold = 0,
            GroupTolerance = 0,
        };
        Span<SegmentUpdate> updates = stackalloc SegmentUpdate[16];
        var targets = hardware.ToArray();
        var plannedCount = scheduler.Plan(targets, 16, 1.0, updates);
        Assert.InRange(plannedCount, 1, 10);

        const uint contiguousMask = (1u << 0) | (1u << 1) | (1u << 2) | (1u << 3);
        const uint nonContiguousMask = (1u << 5) | (1u << 8) | (1u << 11) | (1u << 14);
        var foundContiguous = false;
        var foundNonContiguous = false;
        for (var i = 0; i < plannedCount; i++)
        {
            if ((updates[i].Mask & contiguousMask) == contiguousMask)
            {
                foundContiguous = true;
            }

            if ((updates[i].Mask & nonContiguousMask) == nonContiguousMask)
            {
                foundNonContiguous = true;
            }
        }

        Assert.True(foundContiguous, "Expected SegmentScheduler to consolidate contiguous group segments into one packet.");
        Assert.True(foundNonContiguous, "Expected SegmentScheduler to consolidate non-contiguous group segments into one packet.");

        // Removing groups live restores distinct per-segment colours across the previously grouped segments.
        config.Devices[0].Groups.Clear();
        engine.UpdateConfig(config);

        deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        var ungroupedSeparated = false;
        while (DateTime.UtcNow < deadline)
        {
            var candidate = Volatile.Read(ref latestSnapshot);
            if (candidate is { VisualColors.Count: 16 } &&
                candidate.VisualColors[0].DistanceTo(candidate.VisualColors[3]) > 10 &&
                candidate.VisualColors[5].DistanceTo(candidate.VisualColors[14]) > 10)
            {
                ungroupedSeparated = true;
                break;
            }

            await Task.Delay(20, ct);
        }

        Assert.True(ungroupedSeparated, "Expected clearing groups live to split previously grouped segments.");
        Assert.Equal(0, capture.CreateCount);

        await engine.StopAsync();
    }

    [Fact]
    public async Task SyncEngine_PerDeviceScene_PreservesUngroupedSingleSegmentAndOutOfRangeGroupLights()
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

        var capture = CountingCapture(new Rgb(0, 255, 0));
        await using var engine = new SyncEngine(capture, new LightOutputFactory(client, null, NullLog.Instance), NullLog.Instance);

        DeviceSnapshot[]? latestSnapshots = null;
        engine.SnapshotReady += snap =>
        {
            if (snap.Devices.Count == 3)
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
                SceneSpeed = 1.0,
                SpatialScenes = false,
            },
            Devices =
            [
                new DeviceConfig
                {
                    Id = "ungrouped-strip",
                    Name = "Ungrouped Strip",
                    Transport = TransportKind.Lan,
                    LanMode = LanStreamMode.Razer,
                    Address = "127.0.0.1",
                    SegmentCount = 6,
                    RazerStartDelayMs = 0,
                    Runs = [new SegmentRun { Start = 0, Count = 6, Edge = EdgePreset.FullScreen }],
                },
                new DeviceConfig
                {
                    Id = "single-bulb",
                    Name = "Single Bulb",
                    Transport = TransportKind.Lan,
                    LanMode = LanStreamMode.Razer,
                    Address = "127.0.0.2",
                    SegmentCount = 1,
                    RazerStartDelayMs = 0,
                    Groups = [new SegmentGroup { Start = 0, Count = 2 }],
                },
                new DeviceConfig
                {
                    Id = "oob-group-strip",
                    Name = "Out of Range Group Strip",
                    Transport = TransportKind.Lan,
                    LanMode = LanStreamMode.Razer,
                    Address = "127.0.0.3",
                    SegmentCount = 4,
                    RazerStartDelayMs = 0,
                    Runs = [new SegmentRun { Start = 0, Count = 4, Edge = EdgePreset.FullScreen }],
                    Groups = [new SegmentGroup { Start = 10, Count = 3 }],
                },
            ],
        };

        engine.Start(config);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        DeviceSnapshot[]? result = null;
        while (DateTime.UtcNow < deadline)
        {
            var candidate = Volatile.Read(ref latestSnapshots);
            if (candidate is [{ VisualColors.Count: 6 }, { VisualColors.Count: 1 }, { VisualColors.Count: 4 }] &&
                candidate[0].VisualColors[0].DistanceTo(candidate[0].VisualColors[5]) > 10 &&
                candidate[1].VisualColors[0] != Rgb.Black &&
                candidate[2].VisualColors[0].DistanceTo(candidate[2].VisualColors[3]) > 10)
            {
                result = candidate;
                break;
            }

            await Task.Delay(20, ct);
        }

        Assert.NotNull(result);
        Assert.Equal(0, capture.CreateCount);

        await engine.StopAsync();
    }

    private static void AssertValidLinear(Vector3 v, string sceneId)
    {
        Assert.True(float.IsFinite(v.X) && v.X is >= 0f and <= 1f, $"{sceneId} R out of range: {v.X}");
        Assert.True(float.IsFinite(v.Y) && v.Y is >= 0f and <= 1f, $"{sceneId} G out of range: {v.Y}");
        Assert.True(float.IsFinite(v.Z) && v.Z is >= 0f and <= 1f, $"{sceneId} B out of range: {v.Z}");
        Assert.True(v.X + v.Y + v.Z > 0.001f, $"{sceneId} rendered pure black.");
    }

    private static FakeScreenCaptureProvider CountingCapture(Rgb color) =>
        FakeScreenCaptureProvider.Solid(
            color,
            width: 16,
            height: 9,
            description: "Solid",
            incrementSequence: true,
            monitors: [new("m1", "Monitor", 16, 9, true)]);

    private sealed class FailingCaptureProvider : IScreenCaptureProvider
    {
        private int _createAttempts;
        public int CreateAttempts => Volatile.Read(ref _createAttempts);

        public IReadOnlyList<CaptureBackendKind> SupportedBackends { get; } = [CaptureBackendKind.TestRainbow];

        public IReadOnlyList<MonitorDescriptor> GetMonitors() => [new("m1", "Monitor", 16, 9, true)];

        public IScreenCapture Create(CaptureSettings settings)
        {
            Interlocked.Increment(ref _createAttempts);
            throw new InvalidOperationException("Simulated DXGI capture failure.");
        }
    }

    [Fact]
    public void LightingSettings_MatchesForActiveMode_ComparesOnlyRelevantModeFields()
    {
        var global = new LightingSettings
        {
            Mode = LightingMode.ScreenSync,
            SolidColor = new Rgb(255, 168, 92),
            Brightness = 0.85,
            SceneId = "aurora",
            SceneSpeed = 1.0,
            SpatialScenes = true,
            SceneDirectionDegrees = 45,
        };

        // ScreenSync matches regardless of unused ambient fields.
        var syncOther = global.Clone();
        syncOther.SolidColor = new Rgb(10, 20, 30);
        syncOther.Brightness = 0.25;
        syncOther.SceneId = "ocean";
        Assert.True(syncOther.MatchesForActiveMode(global));

        // SolidColor checks color and brightness, ignoring scene fields.
        global.Mode = LightingMode.SolidColor;
        var solidSame = global.Clone();
        solidSame.SceneId = "sunset";
        solidSame.SceneSpeed = 2.0;
        Assert.True(solidSame.MatchesForActiveMode(global));

        var solidDiffColor = global.Clone();
        solidDiffColor.SolidColor = new Rgb(0, 128, 255);
        Assert.False(solidDiffColor.MatchesForActiveMode(global));

        // The same RGB as a native white is sent differently, so it isn't the same setting.
        var solidNativeWhite = global.Clone();
        solidNativeWhite.SolidKelvin = 4000;
        Assert.False(solidNativeWhite.MatchesForActiveMode(global));

        var solidDiffBrightness = global.Clone();
        solidDiffBrightness.Brightness = 0.50;
        Assert.False(solidDiffBrightness.MatchesForActiveMode(global));

        // Scene checks scene id, brightness, speed, spatial flag, and direction when spatial.
        global.Mode = LightingMode.Scene;
        var sceneSame = global.Clone();
        sceneSame.SolidColor = new Rgb(1, 2, 3);
        Assert.True(sceneSame.MatchesForActiveMode(global));

        var sceneDiffId = global.Clone();
        sceneDiffId.SceneId = "fireplace";
        Assert.False(sceneDiffId.MatchesForActiveMode(global));

        var sceneDiffDir = global.Clone();
        sceneDiffDir.SceneDirectionDegrees = 90;
        Assert.False(sceneDiffDir.MatchesForActiveMode(global));

        // When SpatialScenes is false, SceneDirectionDegrees is ignored.
        global.SpatialScenes = false;
        sceneDiffDir.SpatialScenes = false;
        Assert.True(sceneDiffDir.MatchesForActiveMode(global));
    }

    [Fact]
    public async Task SyncEngine_ExcludedSegments_StaysBlackInScreenSyncAndAmbientModes_WhileOverridesStayUnmasked()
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

        var capture = CountingCapture(new Rgb(40, 220, 80));
        await using var engine = new SyncEngine(capture, new LightOutputFactory(client, null, NullLog.Instance), NullLog.Instance);

        var config = new AppConfig
        {
            Color = new ColorSettings
            {
                SyncMode = SyncMode.Part,
                MinBrightness = 0.15f,
                SpatialBlend = 0.5f,
                SmoothingMs = 0,
                Brightness = 1.0,
            },
            Lighting = new LightingSettings
            {
                Mode = LightingMode.ScreenSync,
                SolidColor = new Rgb(255, 120, 30),
                SceneId = "ocean",
                SpatialScenes = true,
                Brightness = 1.0,
            },
            Devices =
            [
                new DeviceConfig
                {
                    Id = "dev-mask",
                    Name = "Masked Strip",
                    Transport = TransportKind.Lan,
                    LanMode = LanStreamMode.Razer,
                    Address = "127.0.0.1",
                    SegmentCount = 4,
                    RazerStartDelayMs = 0,
                    Runs = [new SegmentRun { Start = 0, Count = 4, Edge = EdgePreset.Bottom }],
                    Groups = [new SegmentGroup { Start = 0, Count = 4 }],
                    ExcludedSegments = [1, 2],
                },
            ],
        };

        engine.Start(config);

        static bool IsLit(Rgb c) => c.R > 10 || c.G > 10 || c.B > 10;

        async Task<Rgb[]> WaitNextFrameAsync(int framesBefore, Func<Rgb[], bool> predicate)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                var match = device.RazerFrames.Skip(framesBefore).LastOrDefault(predicate);
                if (match is not null)
                {
                    return match;
                }

                await Task.Delay(20, ct);
            }

            throw new TimeoutException("Timed out waiting for expected masked Razer frame.");
        }

        // 1. Screen Sync (Part mode) with MinBrightness > 0, SpatialBlend > 0, and grouped neighbors:
        //    1 & 2 stay black, while 0 & 3 stay at full undiluted green brightness (matching each other).
        var partFrame = await WaitNextFrameAsync(0, f => f.Length == 4 && f[0].G >= 180 && f[3] == f[0] && f[1] == Rgb.Black && f[2] == Rgb.Black);
        Assert.Equal(Rgb.Black, partFrame[1]);
        Assert.Equal(Rgb.Black, partFrame[2]);
        Assert.Equal(partFrame[0], partFrame[3]);
        Assert.InRange(partFrame[0].G, 200, 240);

        // 2. Screen Sync (All mode) with MinBrightness > 0: 1 & 2 stay black and 0 & 3 match Part mode brightness.
        var beforeAll = device.RazerFrames.Count;
        config.Color.SyncMode = SyncMode.All;
        engine.UpdateConfig(config);
        var allFrame = await WaitNextFrameAsync(beforeAll, f => f.Length == 4 && f[0] == partFrame[0] && f[3] == partFrame[0] && f[1] == Rgb.Black && f[2] == Rgb.Black);
        Assert.Equal(Rgb.Black, allFrame[1]);
        Assert.Equal(Rgb.Black, allFrame[2]);
        Assert.Equal(partFrame[0], allFrame[0]);
        Assert.Equal(partFrame[0], allFrame[3]);

        // 3. Ambient SolidColor: 1 & 2 stay black and 0 & 3 show full solid color.
        var beforeSolid = device.RazerFrames.Count;
        config.Lighting.Mode = LightingMode.SolidColor;
        engine.UpdateConfig(config);
        var solidFrame = await WaitNextFrameAsync(beforeSolid, f => f.Length == 4 && f[0].R >= 240 && f[3] == f[0] && f[1] == Rgb.Black && f[2] == Rgb.Black);
        Assert.Equal(Rgb.Black, solidFrame[1]);
        Assert.Equal(Rgb.Black, solidFrame[2]);
        Assert.Equal(solidFrame[0], solidFrame[3]);
        Assert.InRange(solidFrame[0].R, 240, 255);

        // 4. Ambient Scene (spatial): 1 & 2 stay black and 0 & 3 share the active group color.
        var beforeScene = device.RazerFrames.Count;
        config.Lighting.Mode = LightingMode.Scene;
        engine.UpdateConfig(config);
        var sceneFrame = await WaitNextFrameAsync(beforeScene, f => f.Length == 4 && IsLit(f[0]) && f[3] == f[0] && f[1] == Rgb.Black && f[2] == Rgb.Black);
        Assert.Equal(Rgb.Black, sceneFrame[1]);
        Assert.Equal(Rgb.Black, sceneFrame[2]);
        Assert.Equal(sceneFrame[0], sceneFrame[3]);

        // 5. TryHandleOverrides (static frame for Step 2 walk) remains unmasked so every hardware segment can be identified.
        var beforeOverride = device.RazerFrames.Count;
        Rgb[] walkFrame = [Rgb.Black, Rgb.White, Rgb.Black, Rgb.Black];
        engine.SetStaticFrame("dev-mask", walkFrame);
        var overrideFrame = await WaitNextFrameAsync(beforeOverride, f => f.SequenceEqual(walkFrame));
        Assert.Equal(Rgb.White, overrideFrame[1]);

        await engine.StopAsync();
    }

    [Fact]
    public async Task SyncEngine_ExcludedGroupLeader_KeepsRemainingMembersLitAtFullColor_InScreenSyncAndAmbientScenes()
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

        var capture = CountingCapture(new Rgb(40, 220, 80));
        await using var engine = new SyncEngine(capture, new LightOutputFactory(client, null, NullLog.Instance), NullLog.Instance);

        var config = new AppConfig
        {
            Color = new ColorSettings
            {
                SyncMode = SyncMode.Part,
                MinBrightness = 0.10f,
                SpatialBlend = 0.5f,
                SmoothingMs = 0,
                Brightness = 1.0,
            },
            Lighting = new LightingSettings
            {
                Mode = LightingMode.ScreenSync,
                SceneId = "ocean",
                SpatialScenes = false,
                Brightness = 1.0,
            },
            Devices =
            [
                new DeviceConfig
                {
                    Id = "dev-leader-mask",
                    Name = "Leader Masked Strip",
                    Transport = TransportKind.Lan,
                    LanMode = LanStreamMode.Razer,
                    Address = "127.0.0.1",
                    SegmentCount = 4,
                    RazerStartDelayMs = 0,
                    Runs = [new SegmentRun { Start = 0, Count = 4, Edge = EdgePreset.Bottom }],
                    Groups = [new SegmentGroup { Start = 0, Count = 4 }],
                    ExcludedSegments = [0],
                },
            ],
        };

        engine.Start(config);

        async Task<Rgb[]> WaitNextFrameAsync(int framesBefore, Func<Rgb[], bool> predicate)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                var match = device.RazerFrames.Skip(framesBefore).LastOrDefault(predicate);
                if (match is not null)
                {
                    return match;
                }

                await Task.Delay(20, ct);
            }

            throw new TimeoutException("Timed out waiting for expected excluded-leader Razer frame.");
        }

        // 1. ScreenSync Part mode: leader 0 is black, active members 1..3 are lit at full color and identical.
        var partFrame = await WaitNextFrameAsync(0, f => f.Length == 4 && f[0] == Rgb.Black && f[1].G >= 200 && f[2] == f[1] && f[3] == f[1]);
        Assert.Equal(Rgb.Black, partFrame[0]);
        Assert.InRange(partFrame[1].G, 200, 240);
        Assert.Equal(partFrame[1], partFrame[2]);
        Assert.Equal(partFrame[1], partFrame[3]);

        // 2. Linear Ambient Scene: leader 0 is black, active members 1..3 are lit (well above MinBrightness floor) and identical.
        var beforeLinearScene = device.RazerFrames.Count;
        config.Lighting.Mode = LightingMode.Scene;
        config.Lighting.SpatialScenes = false;
        engine.UpdateConfig(config);
        var linearSceneFrame = await WaitNextFrameAsync(
            beforeLinearScene,
            f => f.Length == 4 && f[0] == Rgb.Black && (f[1].R > 80 || f[1].G > 80 || f[1].B > 80) && f[2] == f[1] && f[3] == f[1]);
        Assert.Equal(Rgb.Black, linearSceneFrame[0]);
        Assert.Equal(linearSceneFrame[1], linearSceneFrame[2]);
        Assert.Equal(linearSceneFrame[1], linearSceneFrame[3]);

        // 3. Spatial Ambient Scene: leader 0 is black, active members 1..3 are lit and identical.
        var beforeSpatialScene = device.RazerFrames.Count;
        config.Lighting.SpatialScenes = true;
        engine.UpdateConfig(config);
        var spatialSceneFrame = await WaitNextFrameAsync(
            beforeSpatialScene,
            f => f.Length == 4 && f[0] == Rgb.Black && (f[1].R > 80 || f[1].G > 80 || f[1].B > 80) && f[2] == f[1] && f[3] == f[1]);
        Assert.Equal(Rgb.Black, spatialSceneFrame[0]);
        Assert.Equal(spatialSceneFrame[1], spatialSceneFrame[2]);
        Assert.Equal(spatialSceneFrame[1], spatialSceneFrame[3]);

        await engine.StopAsync();
    }

    [Fact]
    public async Task SyncEngine_ExcludedMembersAndNullZones_MatchUnmaskedGroupBrightness()
    {
        var ct = TestContext.Current.CancellationToken;
        var replyPortRef = LanTransportTests.FreeUdpPort();
        var replyPortMasked = LanTransportTests.FreeUdpPort();
        var replyPortUnmapped = LanTransportTests.FreeUdpPort();
        using var refDevice = new FakeGoveeLanDevice(replyPortRef, "H6056");
        using var maskedDevice = new FakeGoveeLanDevice(replyPortMasked, "H6056");
        using var unmappedDevice = new FakeGoveeLanDevice(replyPortUnmapped, "H6056");

        using var refClient = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            CommandPort = refDevice.CommandPort,
            ScanPort = refDevice.ScanPort,
            ListenPort = replyPortRef,
            UseMulticast = false,
            UseBroadcast = false,
            CommandSpacing = TimeSpan.Zero,
        });
        refClient.Start();

        using var maskedClient = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            CommandPort = maskedDevice.CommandPort,
            ScanPort = maskedDevice.ScanPort,
            ListenPort = replyPortMasked,
            UseMulticast = false,
            UseBroadcast = false,
            CommandSpacing = TimeSpan.Zero,
        });
        maskedClient.Start();

        using var unmappedClient = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            CommandPort = unmappedDevice.CommandPort,
            ScanPort = unmappedDevice.ScanPort,
            ListenPort = replyPortUnmapped,
            UseMulticast = false,
            UseBroadcast = false,
            CommandSpacing = TimeSpan.Zero,
        });
        unmappedClient.Start();

        ColorSettings MakeColor() => new()
        {
            SyncMode = SyncMode.Part,
            MinBrightness = 0f,
            SpatialBlend = 0.5f,
            SmoothingMs = 0,
            Brightness = 1.0,
        };

        async Task<Rgb[]> RunOnceAsync(GoveeLanClient lanClient, FakeGoveeLanDevice fake, DeviceConfig devConfig)
        {
            var capture = CountingCapture(new Rgb(180, 120, 60));
            await using var engine = new SyncEngine(capture, new LightOutputFactory(lanClient, null, NullLog.Instance), NullLog.Instance);
            engine.Start(new AppConfig
            {
                Color = MakeColor(),
                Lighting = new LightingSettings { Mode = LightingMode.ScreenSync, Brightness = 1.0 },
                Devices = [devConfig],
            });

            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                var frame = fake.RazerFrames.LastOrDefault(f => f.Length == devConfig.SegmentCount && f.Any(c => c.R > 50));
                if (frame is not null)
                {
                    await engine.StopAsync();
                    return frame;
                }

                await Task.Delay(20, ct);
            }

            await engine.StopAsync();
            throw new TimeoutException($"Timed out waiting for Razer frame on {devConfig.Id}.");
        }

        // Unmasked 2-segment group [0..1]
        var refFrame = await RunOnceAsync(refClient, refDevice, new DeviceConfig
        {
            Id = "dev-ref",
            Name = "Unmasked 2-seg Group",
            Transport = TransportKind.Lan,
            LanMode = LanStreamMode.Razer,
            Address = "127.0.0.1",
            SegmentCount = 2,
            RazerStartDelayMs = 0,
            Runs = [new SegmentRun { Start = 0, Count = 2, Edge = EdgePreset.Bottom }],
            Groups = [new SegmentGroup { Start = 0, Count = 2 }],
        });

        // 4-segment group [0..3] with ExcludedSegments = [1, 2]
        var maskedFrame = await RunOnceAsync(maskedClient, maskedDevice, new DeviceConfig
        {
            Id = "dev-masked",
            Name = "Masked 4-seg Group",
            Transport = TransportKind.Lan,
            LanMode = LanStreamMode.Razer,
            Address = "127.0.0.1",
            SegmentCount = 4,
            RazerStartDelayMs = 0,
            Runs = [new SegmentRun { Start = 0, Count = 4, Edge = EdgePreset.Bottom }],
            Groups = [new SegmentGroup { Start = 0, Count = 4 }],
            ExcludedSegments = [1, 2],
        });

        // 4-segment group [0..3] where segments 2 and 3 are unmapped (outside any run -> null zones)
        var unmappedFrame = await RunOnceAsync(unmappedClient, unmappedDevice, new DeviceConfig
        {
            Id = "dev-unmapped",
            Name = "Unmapped Zone Group",
            Transport = TransportKind.Lan,
            LanMode = LanStreamMode.Razer,
            Address = "127.0.0.1",
            SegmentCount = 4,
            RazerStartDelayMs = 0,
            Runs = [new SegmentRun { Start = 0, Count = 2, Edge = EdgePreset.Bottom }],
            Groups = [new SegmentGroup { Start = 0, Count = 4 }],
        });

        Assert.Equal(refFrame[0], refFrame[1]);
        Assert.Equal(refFrame[0], maskedFrame[0]);
        Assert.Equal(Rgb.Black, maskedFrame[1]);
        Assert.Equal(Rgb.Black, maskedFrame[2]);
        Assert.Equal(refFrame[0], maskedFrame[3]);

        // Unmapped null zones outside any run must not dilute the group average.
        Assert.Equal(refFrame[0], unmappedFrame[0]);
        Assert.Equal(refFrame[0], unmappedFrame[1]);
        Assert.Equal(refFrame[0], unmappedFrame[2]);
        Assert.Equal(refFrame[0], unmappedFrame[3]);
    }

    [Theory]
    [InlineData(0.25f)]
    [InlineData(0.50f)]
    public async Task SyncEngine_PerimeterBottomGap_SpatialBlend_DoesNotDarkenGapAdjacentSegments(float spatialBlend)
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

        // 10-segment bottom run with a 4-segment centered stand gap -> gap indices inside bottom run,
        // flanked by 3 lit segments on each side.
        var runs = LayoutBuilder.Perimeter(left: 2, top: 4, right: 2, bottom: 10, StartCorner.BottomLeft, clockwise: true);
        var gapSegments = LayoutBuilder.PerimeterBottomGapSegments(runs, bottomGap: 4);
        Assert.Equal(4, gapSegments.Count);

        var bottomRun = runs.Single(r => r.Edge == EdgePreset.Bottom);
        var gapSet = gapSegments.ToHashSet();
        var leftAdjacent = gapSegments[0] - 1;
        var rightAdjacent = gapSegments[^1] + 1;
        var interiorLit = bottomRun.Start; // Far from gap inside the same bottom run

        var capture = CountingCapture(new Rgb(200, 140, 80));
        await using var engine = new SyncEngine(capture, new LightOutputFactory(client, null, NullLog.Instance), NullLog.Instance);

        var totalSegments = runs.Sum(r => r.Count);
        var devConfig = new DeviceConfig
        {
            Id = "dev-perimeter-gap",
            Name = "TV Backlight",
            Transport = TransportKind.Lan,
            LanMode = LanStreamMode.Razer,
            Address = "127.0.0.1",
            SegmentCount = totalSegments,
            RazerStartDelayMs = 0,
            Runs = runs,
            ExcludedSegments = gapSegments,
        };

        var slotConfig = SyncEngine.DeviceSlot.SlotConfig.For(
            devConfig,
            new ColorSettings { SpatialBlend = spatialBlend },
            new LightingSettings { Mode = LightingMode.ScreenSync },
            null);
        // Four-sided perimeter [0..17] with centered stand gap [11..14] coalesces trailing [15..17] and leading [0..10]
        // into one wrapped open chain of 14 lit segments so all lit corners blend while gap-adjacent endpoints stay clamped.
        var wrappedRun = Assert.Single(slotConfig.BlendRuns);
        Assert.False(wrappedRun.ClosedLoop);
        Assert.NotNull(wrappedRun.WrappedIndices);
        Assert.Equal(totalSegments - gapSegments.Count, wrappedRun.WrappedIndices.Length);
        Assert.Equal(rightAdjacent, wrappedRun.WrappedIndices[0]);
        Assert.Equal(leftAdjacent, wrappedRun.WrappedIndices[^1]);
        Assert.All(gapSet, g => Assert.DoesNotContain(g, wrappedRun.WrappedIndices));

        engine.Start(new AppConfig
        {
            Color = new ColorSettings
            {
                SyncMode = SyncMode.Part,
                MinBrightness = 0f,
                SpatialBlend = spatialBlend,
                SmoothingMs = 0,
                Brightness = 1.0,
            },
            Lighting = new LightingSettings
            {
                Mode = LightingMode.ScreenSync,
                Brightness = 1.0,
            },
            Devices = [devConfig],
        });

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        Rgb[]? frame = null;
        while (DateTime.UtcNow < deadline)
        {
            frame = device.RazerFrames.LastOrDefault(f => f.Length == totalSegments && f[interiorLit].R > 100);
            if (frame is not null)
            {
                break;
            }

            await Task.Delay(20, ct);
        }

        await engine.StopAsync();

        Assert.NotNull(frame);
        foreach (var g in gapSet)
        {
            Assert.Equal(Rgb.Black, frame[g]);
        }

        // Gap-adjacent LEDs must have the exact same brightness/color as interior LEDs (zero OKLab black bleed).
        Assert.Equal(frame[interiorLit], frame[leftAdjacent]);
        Assert.Equal(frame[interiorLit], frame[rightAdjacent]);
    }

    [Fact]
    public async Task SyncEngine_LightingOnlyUpdate_ReusesSlotGeometry_SkipsUpdateSettings_AndAppliesSpatialAngle()
    {
        var ct = TestContext.Current.CancellationToken;
        var outputs = new Dictionary<string, RecordingLightOutput>(StringComparer.Ordinal);
        await using var engine = new SyncEngine(
            CountingCapture(Rgb.Black),
            device =>
            {
                var output = new RecordingLightOutput(device);
                outputs[device.Id] = output;
                return output;
            },
            NullLog.Instance);

        var config = new AppConfig
        {
            Color = new ColorSettings { EdgeInset = 0.02f, SpatialBlend = 0.25f },
            Lighting = new LightingSettings
            {
                Mode = LightingMode.Scene,
                SceneId = "rainbow",
                SceneSpeed = 0.25,
                SpatialScenes = true,
                SceneDirectionDegrees = 0.0,
                Brightness = 1.0,
            },
            Devices =
            [
                new DeviceConfig
                {
                    Id = "strip-a",
                    Name = "Strip A",
                    Sku = "H6199",
                    Enabled = true,
                    Transport = TransportKind.Lan,
                    Address = "192.168.1.10",
                    SegmentCount = 8,
                    Runs = [new SegmentRun { Start = 0, Count = 8, Edge = EdgePreset.Top }],
                    Calibration = new SegmentCalibration { VisualToHardware = [0, 1, 2, 3, 4, 5, 6, 7] },
                    ExcludedSegments = [7],
                    CanvasX = 0.25,
                    CanvasY = 0.5,
                },
                new DeviceConfig
                {
                    Id = "strip-b",
                    Name = "Strip B",
                    Sku = "H6056",
                    Enabled = true,
                    Transport = TransportKind.Lan,
                    Address = "192.168.1.11",
                    SegmentCount = 6,
                    Runs = [new SegmentRun { Start = 0, Count = 6, Edge = EdgePreset.Bottom }],
                    CanvasX = 0.75,
                    CanvasY = 0.5,
                },
            ],
        };

        engine.Start(config.Clone());
        Assert.True(engine.TryGetSlotConfig("strip-a", out var initialA));
        Assert.True(engine.TryGetSlotConfig("strip-b", out var initialB));

        // Wait until at least one frame has been submitted at 0°.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline && outputs["strip-a"].LastFrame is null)
        {
            await Task.Delay(15, ct);
        }

        Assert.NotNull(outputs["strip-a"].LastFrame);

        // 1. Lighting-only angle updates reuse SlotConfig geometry arrays and skip ILightOutput.UpdateSettings.
        foreach (var angle in new[] { 45.0, 90.0, 135.0, 180.0 })
        {
            config.Lighting.SceneDirectionDegrees = angle;
            engine.UpdateConfig(config.Clone());
        }

        Assert.Equal(0, outputs["strip-a"].UpdateSettingsCount);
        Assert.Equal(0, outputs["strip-b"].UpdateSettingsCount);
        Assert.True(engine.TryGetSlotConfig("strip-a", out var afterAngleA));
        Assert.True(engine.TryGetSlotConfig("strip-b", out var afterAngleB));

        Assert.Same(initialA.Zones, afterAngleA.Zones);
        Assert.Same(initialA.SpatialCoords, afterAngleA.SpatialCoords);
        Assert.Same(initialA.VisualToHardware, afterAngleA.VisualToHardware);
        Assert.Same(initialA.PhysicalLayout, afterAngleA.PhysicalLayout);
        Assert.Same(initialA.ExcludedMask, afterAngleA.ExcludedMask);
        Assert.Same(initialB.Zones, afterAngleB.Zones);
        Assert.Same(initialB.SpatialCoords, afterAngleB.SpatialCoords);
        Assert.Equal(180.0, afterAngleA.Lighting.SceneDirectionDegrees, 6);
        Assert.Equal(180.0, afterAngleB.Lighting.SceneDirectionDegrees, 6);

        // Per-device LightingOverride edit also stays on the lighting-only fast path.
        config.Devices[0].LightingOverride = new LightingSettings
        {
            Mode = LightingMode.Scene,
            SceneId = "aurora",
            SpatialScenes = true,
            SceneDirectionDegrees = 270.0,
            Brightness = 0.8,
        };
        engine.UpdateConfig(config.Clone());

        Assert.Equal(0, outputs["strip-a"].UpdateSettingsCount);
        Assert.Equal(0, outputs["strip-b"].UpdateSettingsCount);
        Assert.True(engine.TryGetSlotConfig("strip-a", out var afterOverrideA));
        Assert.Same(initialA.Zones, afterOverrideA.Zones);
        Assert.Same(initialA.SpatialCoords, afterOverrideA.SpatialCoords);
        Assert.False(afterOverrideA.FollowsGlobalLighting);
        Assert.Equal(270.0, afterOverrideA.Lighting.SceneDirectionDegrees, 6);
        Assert.Equal("aurora", afterOverrideA.ActiveScene?.Id);

        // Verify the engine renders frames after the lighting-only update (angle is live in Pipeline).
        var submittedBefore = outputs["strip-a"].SubmitCount;
        deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline && outputs["strip-a"].SubmitCount <= submittedBefore)
        {
            await Task.Delay(15, ct);
        }

        Assert.True(outputs["strip-a"].SubmitCount > submittedBefore);

        // 2. Non-lighting edits bypass the fast path and trigger full rebuilds + UpdateSettings.
        // 2a. ColorSettings.EdgeInset change rebuilds all slots.
        config.Color.EdgeInset = 0.05f;
        engine.UpdateConfig(config.Clone());
        Assert.Equal(1, outputs["strip-a"].UpdateSettingsCount);
        Assert.Equal(1, outputs["strip-b"].UpdateSettingsCount);
        Assert.True(engine.TryGetSlotConfig("strip-a", out var afterInsetA));
        Assert.NotSame(initialA.Zones, afterInsetA.Zones);

        // 2b. ColorSettings.SpatialBlend change rebuilds all slots.
        config.Color.SpatialBlend = 0.40f;
        engine.UpdateConfig(config.Clone());
        Assert.Equal(2, outputs["strip-a"].UpdateSettingsCount);
        Assert.Equal(2, outputs["strip-b"].UpdateSettingsCount);
        Assert.True(engine.TryGetSlotConfig("strip-a", out var afterBlendA));
        Assert.NotSame(afterInsetA.Zones, afterBlendA.Zones);

        // 2c. Per-device MaxFps, Brightness (ColorAdjust), ExcludedSegments, Calibration, and CanvasX rebuild the edited slot.
        config.Devices[0].MaxFps = 45;
        engine.UpdateConfig(config.Clone());
        Assert.Equal(3, outputs["strip-a"].UpdateSettingsCount);
        Assert.Equal(2, outputs["strip-b"].UpdateSettingsCount);

        config.Devices[0].Brightness = 0.65;
        engine.UpdateConfig(config.Clone());
        Assert.Equal(4, outputs["strip-a"].UpdateSettingsCount);
        Assert.Equal(2, outputs["strip-b"].UpdateSettingsCount);

        config.Devices[0].ExcludedSegments = [0, 7];
        engine.UpdateConfig(config.Clone());
        Assert.Equal(5, outputs["strip-a"].UpdateSettingsCount);
        Assert.Equal(2, outputs["strip-b"].UpdateSettingsCount);

        Assert.True(engine.TryGetSlotConfig("strip-a", out var beforeCalA));
        config.Devices[0].Calibration.VisualToHardware = [7, 6, 5, 4, 3, 2, 1, 0];
        engine.UpdateConfig(config.Clone());
        Assert.Equal(6, outputs["strip-a"].UpdateSettingsCount);
        Assert.True(engine.TryGetSlotConfig("strip-a", out var afterCalA));
        Assert.NotSame(beforeCalA.VisualToHardware, afterCalA.VisualToHardware);

        Assert.True(engine.TryGetSlotConfig("strip-b", out var beforeRoomB));
        config.Devices[0].CanvasX = 0.1;
        engine.UpdateConfig(config.Clone());
        Assert.Equal(7, outputs["strip-a"].UpdateSettingsCount);
        Assert.Equal(2, outputs["strip-b"].UpdateSettingsCount);
        Assert.True(engine.TryGetSlotConfig("strip-b", out var afterRoomB));
        Assert.NotSame(beforeRoomB.SpatialCoords, afterRoomB.SpatialCoords);

        // 2d. Fleet membership change (disabling strip-b) recomputes spatial coordinates for remaining devices.
        Assert.True(engine.TryGetSlotConfig("strip-a", out var beforeDisableA));
        config.Devices[1].Enabled = false;
        engine.UpdateConfig(config.Clone());
        Assert.False(engine.TryGetSlotConfig("strip-b", out _));
        Assert.True(engine.TryGetSlotConfig("strip-a", out var afterDisableA));
        Assert.NotSame(beforeDisableA.SpatialCoords, afterDisableA.SpatialCoords);

        await engine.StopAsync();
    }

    private sealed class RecordingLightOutput(DeviceConfig device) : ILightOutput
    {
        private int _updateSettingsCount;
        private int _submitCount;
        private Rgb[]? _lastFrame;

        public DeviceConfig Device { get; private set; } = device;

        public OutputState State => OutputState.Running;

        public string Status => "Streaming";

        public double FramesPerSecond => 30;

        public double PacketsPerSecond => 30;

        public int UpdateSettingsCount => Volatile.Read(ref _updateSettingsCount);

        public int SubmitCount => Volatile.Read(ref _submitCount);

        public Rgb[]? LastFrame => Volatile.Read(ref _lastFrame);

        public event EventHandler<string>? AddressChanged { add { } remove { } }

        public void Start() { }

        public void Submit(ReadOnlySpan<Rgb> segments, int kelvin = 0, int brightnessPercent = 0)
        {
            Volatile.Write(ref _lastFrame, segments.ToArray());
            Interlocked.Increment(ref _submitCount);
        }

        public void UpdateSettings(DeviceConfig device)
        {
            Device = device;
            Interlocked.Increment(ref _updateSettingsCount);
        }

        public Task StopAsync() => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public void GradientSettings_Clone_Matches_And_LegacyDeserialization_Work()
    {
        var original = new LightingSettings
        {
            Mode = LightingMode.Gradient,
            Brightness = 0.80,
            GradientSpatial = true,
            GradientAngleDegrees = 45,
            GradientStops =
            [
                new GradientStop(0.0, new Rgb(255, 100, 50)),
                new GradientStop(0.5, new Rgb(200, 60, 140)),
                new GradientStop(1.0, new Rgb(40, 50, 160)),
            ],
        };

        var cloned = original.Clone();
        Assert.True(original.MatchesForActiveMode(cloned));

        // Mutating cloned stop list must not affect original.
        cloned.GradientStops[1] = new GradientStop(0.5, new Rgb(0, 255, 0));
        Assert.False(original.MatchesForActiveMode(cloned));
        Assert.Equal(new Rgb(200, 60, 140), original.GradientStops[1].Color);

        // When GradientSpatial is false, angle differences do not break MatchesForActiveMode.
        var perDeviceA = original.Clone();
        perDeviceA.GradientSpatial = false;
        perDeviceA.GradientAngleDegrees = 0;
        var perDeviceB = perDeviceA.Clone();
        perDeviceB.GradientAngleDegrees = 180;
        Assert.True(perDeviceA.MatchesForActiveMode(perDeviceB));

        // Legacy JSON without gradient fields deserializes and normalizes to default 2-stop gradient.
        const string legacyJson = """{"schemaVersion":1,"lighting":{"mode":"SolidColor","brightness":0.75}}""";
        var loaded = ConfigStore.Deserialize(legacyJson);
        ConfigStore.Normalize(loaded);
        Assert.Equal(2, loaded.Lighting.GradientStops.Count);
        Assert.Equal(0.0, loaded.Lighting.GradientStops[0].Position);
        Assert.Equal(1.0, loaded.Lighting.GradientStops[1].Position);

        // Normalization clamps 1 stop -> 2 stops, >8 stops -> 8 stops, and sorts positions into 0..1.
        var single = LightingSettings.NormalizeGradientStops([new GradientStop(0.3, new Rgb(10, 20, 30))]);
        Assert.Equal(2, single.Count);
        Assert.Equal(new Rgb(10, 20, 30), single[0].Color);
        Assert.Equal(new Rgb(10, 20, 30), single[1].Color);

        var unsortedMany = new List<GradientStop>();
        for (var i = 0; i < 10; i++)
        {
            unsortedMany.Add(new GradientStop(1.2 - (i * 0.2), new Rgb((byte)(i * 20), 50, 100)));
        }

        var normalized = LightingSettings.NormalizeGradientStops(unsortedMany);
        Assert.Equal(LightingSettings.MaxGradientStops, normalized.Count);
        for (var i = 0; i < normalized.Count; i++)
        {
            Assert.InRange(normalized[i].Position, 0.0, 1.0);
            if (i > 0)
            {
                Assert.True(normalized[i].Position >= normalized[i - 1].Position);
            }
        }

        // Public GradientStopsMatch compares normalized stops regardless of input order or null defaults.
        Assert.True(LightingSettings.GradientStopsMatch(null, LightingSettings.CreateDefaultGradientStops()));
        Assert.True(LightingSettings.GradientStopsMatch(
            [new GradientStop(1.0, new Rgb(40, 50, 160)), new GradientStop(0.0, new Rgb(255, 100, 50))],
            [new GradientStop(0.0, new Rgb(255, 100, 50)), new GradientStop(1.0, new Rgb(40, 50, 160))]));
        Assert.False(LightingSettings.GradientStopsMatch(
            [new GradientStop(0.0, new Rgb(255, 100, 50)), new GradientStop(1.0, new Rgb(40, 50, 160))],
            [new GradientStop(0.0, new Rgb(255, 100, 50)), new GradientStop(0.9, new Rgb(40, 50, 160))]));
        Assert.False(LightingSettings.GradientStopsMatch(
            [new GradientStop(0.0, new Rgb(255, 100, 50)), new GradientStop(1.0, new Rgb(40, 50, 160))],
            [new GradientStop(0.0, new Rgb(255, 100, 50)), new GradientStop(1.0, new Rgb(40, 50, 161))]));
    }

    [Fact]
    public void LightingGradients_RenderLinear_And_RenderSpatial_Work()
    {
        GradientStop[] stops =
        [
            new(0.0, new Rgb(255, 0, 0)),
            new(1.0, new Rgb(0, 0, 255)),
        ];

        // 1-segment bulb gets the OKLab midpoint colour.
        Span<Vector3> single = stackalloc Vector3[1];
        LightingGradients.RenderLinear(single, stops);
        Assert.True(single[0].X > 0.05f && single[0].Z > 0.05f, $"Expected blended midpoint, got {single[0]}");

        // 5-segment strip spans red -> blue smoothly.
        Span<Vector3> strip = stackalloc Vector3[5];
        LightingGradients.RenderLinear(strip, stops);
        Assert.True(strip[0].X > 0.9f && strip[0].Z < 0.05f);
        Assert.True(strip[4].Z > 0.9f && strip[4].X < 0.05f);
        Assert.True(strip[2].X > 0.05f && strip[2].Z > 0.05f);

        // Spatial projection at 0° (left->right) vs 180° (right->left) flips endpoints.
        ReadOnlySpan<Vector2> coords = [new Vector2(0f, 0.5f), new Vector2(1f, 0.5f)];
        Span<Vector3> spatial0 = stackalloc Vector3[2];
        Span<Vector3> spatial180 = stackalloc Vector3[2];
        LightingGradients.RenderSpatial(spatial0, coords, stops, 0f);
        LightingGradients.RenderSpatial(spatial180, coords, stops, MathF.PI);

        Assert.True(spatial0[0].X > spatial0[0].Z);
        Assert.True(spatial0[1].Z > spatial0[1].X);
        Assert.True(spatial180[0].Z > spatial180[0].X);
        Assert.True(spatial180[1].X > spatial180[1].Z);
    }

    [Fact]
    public async Task SyncEngine_StaticGradient_RendersPerSegment_RespectsGroupsAndExclusions_AndCachesOnceSettled()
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

        var capture = CountingCapture(new Rgb(40, 220, 80));
        await using var engine = new SyncEngine(capture, new LightOutputFactory(client, null, NullLog.Instance), NullLog.Instance);

        var config = new AppConfig
        {
            Capture = new CaptureSettings { TargetFps = 60 },
            Lighting = new LightingSettings
            {
                Mode = LightingMode.Gradient,
                Brightness = 1.0,
                GradientSpatial = false,
                GradientStops =
                [
                    new GradientStop(0.0, new Rgb(255, 0, 0)),
                    new GradientStop(1.0, new Rgb(0, 0, 255)),
                ],
            },
            Devices =
            [
                new DeviceConfig
                {
                    Id = "dev-grad",
                    Name = "Gradient Strip",
                    Transport = TransportKind.Lan,
                    LanMode = LanStreamMode.Razer,
                    Address = "127.0.0.1",
                    Sku = "H6199",
                    SegmentCount = 4,
                    Groups = [new SegmentGroup { Members = [0, 1] }],
                    ExcludedSegments = [2],
                    Enabled = true,
                    RazerStartDelayMs = 0,
                },
            ],
        };

        engine.Start(config);

        Rgb[]? settledFrame = null;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            var latest = device.RazerFrames.LastOrDefault();
            if (latest is { Length: 4 } &&
                latest[0] == latest[1] &&
                latest[0].R > 120 &&
                latest[2] == Rgb.Black &&
                latest[3].B > 180 &&
                latest[3].R < 40)
            {
                settledFrame = latest;
                break;
            }

            await Task.Delay(25, ct);
        }

        Assert.NotNull(settledFrame);
        Assert.Equal(settledFrame[0], settledFrame[1]); // Grouped segments averaged cleanly
        Assert.Equal(Rgb.Black, settledFrame[2]); // Excluded segment stays off
        Assert.True(settledFrame[0].R > settledFrame[3].R && settledFrame[3].B > settledFrame[0].B);

        // Once smoothing settles on a static gradient, ProcessLighting reuses the cached frame without incrementing processLinearCount.
        await Task.Delay(450, ct);
        var countAfterSettle = engine.LightingProcessLinearCount;
        await Task.Delay(300, ct);
        Assert.Equal(countAfterSettle, engine.LightingProcessLinearCount);

        // Updating a gradient stop wakes the engine and transmits the new colours.
        var framesBeforeUpdate = device.RazerFrames.Count;
        config.Lighting.GradientStops =
        [
            new GradientStop(0.0, new Rgb(0, 255, 0)),
            new GradientStop(1.0, new Rgb(0, 255, 0)),
        ];
        engine.UpdateConfig(config);

        Rgb[]? updatedFrame = null;
        var updateDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < updateDeadline)
        {
            updatedFrame = device.RazerFrames.Skip(framesBeforeUpdate).LastOrDefault(
                f => f.Length == 4 && f[0].G > 180 && f[3].G > 180 && f[2] == Rgb.Black);
            if (updatedFrame is not null)
            {
                break;
            }

            await Task.Delay(25, ct);
        }

        Assert.NotNull(updatedFrame);
        Assert.True(engine.LightingProcessLinearCount > countAfterSettle);
        await engine.StopAsync();
    }

    [Fact]
    public void LightingGradients_SampleSrgbBatch_MatchesSingleSampleByteForByte()
    {
        List<(string Name, GradientStop[] Stops)> cases =
        [
            ("empty", []),
            ("single", [new(0.42, new Rgb(120, 210, 60))]),
            ("two-stop", [new(0.0, new Rgb(255, 0, 0)), new(1.0, new Rgb(0, 0, 255))]),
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

        foreach (var preset in LightingGradients.Presets)
        {
            cases.Add((preset.Id, preset.Stops));
        }

        Span<Rgb> batch33 = stackalloc Rgb[33];
        Span<Rgb> singleDst = stackalloc Rgb[1];

        foreach (var (name, stops) in cases)
        {
            LightingGradients.SampleSrgb(stops, Span<Rgb>.Empty);

            LightingGradients.SampleSrgb(stops, singleDst);
            var expectedMid = LightingGradients.SampleSrgb(stops, 0.5);
            Assert.True(
                singleDst[0] == expectedMid,
                $"Single-element batch mismatch for '{name}': got {singleDst[0]}, expected {expectedMid}.");

            LightingGradients.SampleSrgb(stops, batch33);
            for (var i = 0; i < batch33.Length; i++)
            {
                var expected = LightingGradients.SampleSrgb(stops, i / 32.0);
                Assert.True(
                    batch33[i] == expected,
                    $"Batch mismatch for '{name}' at index {i}: got {batch33[i]}, expected {expected}.");
            }
        }
    }

    [Fact]
    public void SegmentPaintSettings_Normalize_Clone_Matches_AndConfigJsonBackwardCompatibility()
    {
        var paint = new SegmentPaintSettings
        {
            BaseColor = new Rgb(30, 40, 50),
            SegmentColors = new Dictionary<int, Rgb>
            {
                [-1] = new(255, 0, 0),
                [0] = new(255, 100, 50),
                [2] = new(30, 40, 50), // equals BaseColor -> should be dropped
                [SegmentPaintSettings.MaxSegmentIndex + 1] = new(0, 255, 0),
                [5] = new(45, 212, 191),
            },
        };

        paint.Normalize();
        Assert.Equal(2, paint.SegmentColors.Count);
        Assert.Equal(new Rgb(255, 100, 50), paint.ResolveColor(0));
        Assert.Equal(new Rgb(30, 40, 50), paint.ResolveColor(2));
        Assert.Equal(new Rgb(45, 212, 191), paint.ResolveColor(5));

        var settingsA = new LightingSettings
        {
            Mode = LightingMode.SegmentPaint,
            SolidColor = new Rgb(10, 20, 30),
            Brightness = 0.85,
            SegmentPaint = paint,
        };

        var cloned = settingsA.Clone();
        Assert.True(settingsA.MatchesForActiveMode(cloned));

        // Mutating the clone does not affect the original and breaks equality.
        cloned.SegmentPaint!.SegmentColors[7] = new Rgb(250, 200, 10);
        Assert.False(settingsA.SegmentPaint!.SegmentColors.ContainsKey(7));
        Assert.False(settingsA.MatchesForActiveMode(cloned));

        // SolidColor differences do not matter while in SegmentPaint mode.
        var clonedDifferentSolid = settingsA.Clone();
        clonedDifferentSolid.SolidColor = new Rgb(200, 200, 200);
        Assert.True(settingsA.MatchesForActiveMode(clonedDifferentSolid));

        // Old config.json without "segmentPaint" defaults BaseColor from SolidColor with empty map.
        const string legacyJson = """
            {
              "lighting": {
                "mode": "SolidColor",
                "solidColor": { "r": 255, "g": 120, "b": 40 },
                "brightness": 0.9
              }
            }
            """;
        var loadedLegacy = System.Text.Json.JsonSerializer.Deserialize(legacyJson, SparkieJsonContext.Default.AppConfig)!;
        ConfigStore.Normalize(loadedLegacy);
        Assert.NotNull(loadedLegacy.Lighting.SegmentPaint);
        Assert.Equal(new Rgb(255, 120, 40), loadedLegacy.Lighting.SegmentPaint!.BaseColor);
        Assert.Empty(loadedLegacy.Lighting.SegmentPaint.SegmentColors);

        // Round-trip serialization preserves SegmentPaint mode and sparse map.
        var config = new AppConfig { Lighting = settingsA };
        var json = System.Text.Json.JsonSerializer.Serialize(config, SparkieJsonContext.Default.AppConfig);
        var roundTripped = System.Text.Json.JsonSerializer.Deserialize(json, SparkieJsonContext.Default.AppConfig)!;
        ConfigStore.Normalize(roundTripped);
        Assert.Equal(LightingMode.SegmentPaint, roundTripped.Lighting.Mode);
        Assert.True(settingsA.MatchesForActiveMode(roundTripped.Lighting));
        Assert.Equal(new Rgb(45, 212, 191), roundTripped.Lighting.SegmentPaint!.ResolveColor(5));
    }

    [Fact]
    public async Task SyncEngine_SegmentPaint_RendersPerSegmentColors_RespectsGroupsAndExcluded_ParksAndWakesOnEdit()
    {
        var ct = TestContext.Current.CancellationToken;
        var replyPort = LanTransportTests.FreeUdpPort();
        using var device = new FakeGoveeLanDevice(replyPort, "H619A");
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

        var capture = CountingCapture(new Rgb(0, 255, 0));
        await using var engine = new SyncEngine(capture, new LightOutputFactory(client, null, NullLog.Instance), NullLog.Instance);

        var baseColor = new Rgb(20, 40, 80);
        var red = new Rgb(255, 0, 0);
        var green = new Rgb(0, 255, 0);
        var blue = new Rgb(0, 0, 255);
        var config = new AppConfig
        {
            Lighting = new LightingSettings
            {
                Mode = LightingMode.SegmentPaint,
                Brightness = 1.0,
                SegmentPaint = new SegmentPaintSettings
                {
                    BaseColor = baseColor,
                    SegmentColors = new Dictionary<int, Rgb>
                    {
                        [0] = red,
                        [2] = green,
                        [3] = blue, // grouped with leader 2 -> should render leader 2's green
                        [5] = new(255, 255, 255), // excluded -> should render black
                    },
                },
            },
            Devices =
            [
                new DeviceConfig
                {
                    Id = "paint-strip",
                    Name = "Paint Strip",
                    Transport = TransportKind.Lan,
                    LanMode = LanStreamMode.Razer,
                    Address = "127.0.0.1",
                    SegmentCount = 6,
                    RazerStartDelayMs = 0,
                    Groups = [new SegmentGroup { Members = [2, 3] }],
                    ExcludedSegments = [5],
                },
            ],
        };

        engine.Start(config);

        var groupedAvg = new Rgb(0, 188, 188); // linear average of green (0,255,0) and blue (0,0,255)
        var frame = await device.WaitForRazerFrameAsync(
            f => f.Length == 6
                && f[0].DistanceTo(red) <= 4
                && f[1].DistanceTo(baseColor) <= 4
                && f[2] == f[3]
                && f[2].DistanceTo(groupedAvg) <= 4
                && f[4].DistanceTo(baseColor) <= 4
                && f[5] == Rgb.Black,
            TimeSpan.FromSeconds(5));

        Assert.Equal(0, capture.CreateCount);
        Assert.InRange(frame[0].DistanceTo(red), 0, 4);
        Assert.Equal(frame[2], frame[3]);
        Assert.InRange(frame[2].DistanceTo(groupedAvg), 0, 4);
        Assert.Equal(Rgb.Black, frame[5]);

        // Verify static ambient parking: frame count stops growing once settled.
        await Task.Delay(250, ct);
        var countAtRest = device.RazerFrames.Count;
        await Task.Delay(350, ct);
        Assert.Equal(countAtRest, device.RazerFrames.Count);

        // Editing a single segment wakes the slot immediately and sends the updated frame.
        var gold = new Rgb(255, 200, 0);
        config.Lighting.SegmentPaint!.SegmentColors[1] = gold;
        engine.UpdateConfig(config);

        var updated = await device.WaitForRazerFrameAsync(
            f => f.Length == 6 && f[1].DistanceTo(gold) <= 4,
            TimeSpan.FromSeconds(5));
        Assert.InRange(updated[1].DistanceTo(gold), 0, 4);
        Assert.Equal(0, capture.CreateCount);

        // Editing brightness also wakes the slot.
        config.Lighting.Brightness = 0.5;
        engine.UpdateConfig(config);

        var dimmed = await device.WaitForRazerFrameAsync(
            f => f.Length == 6 && f[0].R < 200 && f[0].R > 80,
            TimeSpan.FromSeconds(5));
        Assert.InRange(dimmed[0].R, 81, 199);
        Assert.Equal(0, capture.CreateCount);

        await engine.StopAsync();
    }
}
