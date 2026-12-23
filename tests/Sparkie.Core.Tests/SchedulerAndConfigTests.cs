using System.Text.Json;
using Sparkie.Core.Color;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Layout;
using Xunit;

namespace Sparkie.Core.Tests;

public class SegmentSchedulerTests
{
    private static readonly Rgb Red = new(255, 0, 0);
    private static readonly Rgb Blue = new(0, 0, 255);

    [Fact]
    public void FirstPlan_PaintsEverySegmentAtOnce_ThenFixesTheOdderOnes()
    {
        // Nothing is known about the light yet, so the first packet covers every segment with the commonest colour.
        var s = new SegmentScheduler(6);
        var updates = new SegmentUpdate[8];
        var n = s.Plan([Red, Red, Red, Blue, Blue, Red], 8, 0, updates);
        Assert.Equal(2, n);
        Assert.Equal(new SegmentUpdate(Red, 0b111111), updates[0]);
        Assert.Equal(new SegmentUpdate(Blue, 0b011000), updates[1]);
    }

    [Fact]
    public void EqualChoices_AlwaysGoToTheFirstSegment()
    {
        // Red first or blue first help exactly as much. Gains are sums of floating-point terms added in different
        // orders, so without care the winner flips with the clock; it must not.
        for (var step = 1; step <= 400; step++)
        {
            var now = step * 0.0137;
            var s = new SegmentScheduler(4);
            var updates = new SegmentUpdate[1];
            Assert.Equal(1, s.Plan([Red, Red, Blue, Blue], 1, now, updates));
            Assert.Equal(new SegmentUpdate(Red, 0b1111), updates[0]);
        }
    }

    [Fact]
    public void SceneChange_RepaintsTheWholeLightWithinTwoPackets()
    {
        var s = new SegmentScheduler(12);
        var updates = new SegmentUpdate[16];
        var before = Enumerable.Repeat(Blue, 12).ToArray();
        Drain(s, before, 0);

        // Left half turns shades of red, right half shades of green: twelve different colours.
        var after = Enumerable.Range(0, 12)
            .Select(i => i < 6 ? new Rgb((byte)(200 + (i * 8)), 20, 10) : new Rgb(10, (byte)(160 + (i * 8)), 30))
            .ToArray();
        var shown = (Rgb[])before.Clone();
        var n = s.Plan(after, 2, 0.1, updates);
        Apply(shown, updates.AsSpan(0, n));
        Assert.Equal(2, n);
        for (var i = 0; i < 12; i++)
        {
            Assert.True(shown[i].DistanceTo(after[i]) <= 40, $"segment {i + 1} still shows {shown[i]} instead of about {after[i]}");
        }

        // Then it keeps sharpening until every segment is exact, without wasting packets.
        var total = n;
        while ((n = s.Plan(after, 1, 0.2, updates)) > 0)
        {
            Apply(shown, updates.AsSpan(0, n));
            total += n;
            Assert.True(total <= 16, "should settle within a few packets of one per colour");
        }

        Assert.Equal(after, shown);
    }

    [Fact]
    public void SegmentsThatWait_AreNotStarvedByBusierOnes()
    {
        var s = new SegmentScheduler(8);
        var updates = new SegmentUpdate[1];
        var rng = new Random(3);
        var targets = new Rgb[8];
        Array.Fill(targets, Rgb.Black);
        Drain(s, targets, 0);

        // Segment 8 is a little off and stays that way, while the others change completely 40 times a second.
        targets[7] = new Rgb(30, 30, 30);
        double? fixedAt = null;
        for (var tick = 1; tick <= 200 && fixedAt is null; tick++)
        {
            for (var i = 0; i < 7; i++)
            {
                targets[i] = new Rgb((byte)rng.Next(256), (byte)rng.Next(256), (byte)rng.Next(256));
            }

            if (s.Plan(targets, 1, tick / 40.0, updates) == 1 && (updates[0].Mask & (1u << 7)) != 0)
            {
                fixedAt = tick / 40.0;
            }
        }

        Assert.NotNull(fixedAt);
        Assert.True(fixedAt < 3, $"segment 8 waited {fixedAt:0.0} s");
    }

    [Fact]
    public void UnchangedTargets_SendNothingUntilRefresh()
    {
        var s = new SegmentScheduler(3) { RefreshSeconds = 2 };
        var updates = new SegmentUpdate[4];
        s.Plan([Red, Red, Red], 4, 0, updates);
        Assert.Equal(0, s.Plan([Red, Red, Red], 4, 1, updates));
        Assert.Equal(0, s.Plan([new Rgb(254, 1, 0), Red, Red], 4, 1.5, updates)); // below the change threshold
        Assert.Equal(1, s.Plan([Red, Red, Red], 4, 2.5, updates));
        Assert.Equal(0b111u, updates[0].Mask);
    }

    [Fact]
    public void Budget_SendsBiggestChangesFirst()
    {
        var s = new SegmentScheduler(3);
        var updates = new SegmentUpdate[4];
        s.Plan([Rgb.Black, Rgb.Black, Rgb.Black], 4, 0, updates);
        var n = s.Plan([new Rgb(10, 0, 0), new Rgb(200, 0, 0), new Rgb(0, 90, 0)], 1, 0.1, updates);
        Assert.Equal(1, n);
        Assert.Equal(new Rgb(200, 0, 0), updates[0].Color);
        Assert.Equal(0b010u, updates[0].Mask);

        n = s.Plan([new Rgb(10, 0, 0), new Rgb(200, 0, 0), new Rgb(0, 90, 0)], 1, 0.2, updates);
        Assert.Equal(new Rgb(0, 90, 0), updates[0].Color);
    }

    [Fact]
    public void Reset_ResendsEverything()
    {
        var s = new SegmentScheduler(2);
        var updates = new SegmentUpdate[4];
        s.Plan([Red, Blue], 4, 0, updates);
        s.Reset();
        Assert.Equal(2, s.Plan([Red, Blue], 4, 0.1, updates));
        Assert.Equal(0b11u, updates[0].Mask);
    }

    [Fact]
    public void Mean_UsesLinearLight()
    {
        ReadOnlySpan<double> blackWhite = [Srgb.ToLinear(0), Srgb.ToLinear(255)];
        Assert.Equal(new Rgb(188, 188, 188), SegmentScheduler.LinearMeanFast(blackWhite, blackWhite, blackWhite, 0b11));

        ReadOnlySpan<double> redBlueR = [Srgb.ToLinear(Red.R), Srgb.ToLinear(Blue.R)];
        ReadOnlySpan<double> redBlueG = [Srgb.ToLinear(Red.G), Srgb.ToLinear(Blue.G)];
        ReadOnlySpan<double> redBlueB = [Srgb.ToLinear(Red.B), Srgb.ToLinear(Blue.B)];
        Assert.Equal(new Rgb(188, 0, 188), SegmentScheduler.LinearMeanFast(redBlueR, redBlueG, redBlueB, 0b11));
    }

    [Fact]
    public void PerceptualDistance_WeightsDarkStepsMoreThanBrightMicroSteps()
    {
        var darkStep = SegmentScheduler.PerceptualDistance(Rgb.Black, new Rgb(1, 1, 1));
        var brightStep = SegmentScheduler.PerceptualDistance(new Rgb(254, 254, 254), Rgb.White);
        Assert.True(darkStep > brightStep, $"expected darkStep ({darkStep}) > brightStep ({brightStep})");
    }

    [Fact]
    public void PerceptualDistance_DarkTableMatchesExactFormulaForAllDarkPairs_AndLinearMeanMatchesFastEncoding()
    {
        for (var peak = 0; peak < 48; peak++)
        {
            for (var raw = 0; raw <= peak; raw++)
            {
                var a = new Rgb((byte)peak, 0, 0);
                var b = new Rgb((byte)(peak - raw), 0, 0);
                var expected = raw == 0
                    ? 0
                    : (int)Math.Round(raw * (1.0 + (2.0 * (48 - peak) / 48.0)), MidpointRounding.AwayFromZero);
                Assert.Equal(expected, SegmentScheduler.PerceptualDistance(a, b));
                Assert.Equal(expected, SegmentScheduler.PerceptualDistance(b, a));
            }
        }

        // At and above peak=48, PerceptualDistance returns raw sRGB distance unchanged.
        Assert.Equal(48, SegmentScheduler.PerceptualDistance(Rgb.Black, new Rgb(48, 0, 0)));
        Assert.Equal(10, SegmentScheduler.PerceptualDistance(new Rgb(48, 0, 0), new Rgb(38, 0, 0)));

        // Verify LinearMeanFast parity with exact Srgb.FromLinear on exact test vectors and across sample pairs.
        Span<double> linR = stackalloc double[2];
        Span<double> linZero = stackalloc double[2];
        linR[0] = Srgb.ToLinear(0);
        linR[1] = Srgb.ToLinear(255);
        var blackWhiteLinear = (linR[0] + linR[1]) * 0.5;
        Assert.Equal(Srgb.FromLinear(blackWhiteLinear), SegmentScheduler.LinearMeanFast(linR, linZero, linZero, 0b11).R);

        for (var a = 0; a <= 255; a += 17)
        {
            for (var b = 0; b <= 255; b += 17)
            {
                linR[0] = Srgb.ToLinear((byte)a);
                linR[1] = Srgb.ToLinear((byte)b);
                var exact = Srgb.FromLinear((linR[0] + linR[1]) * 0.5);
                var fast = SegmentScheduler.LinearMeanFast(linR, linZero, linZero, 0b11).R;
                Assert.InRange(Math.Abs(exact - fast), 0, 1);
            }
        }
    }

    private static void Drain(SegmentScheduler s, Rgb[] targets, double now)
    {
        var updates = new SegmentUpdate[32];
        while (s.Plan(targets, updates.Length, now, updates) > 0)
        {
        }
    }

    private static void Apply(Rgb[] shown, ReadOnlySpan<SegmentUpdate> updates)
    {
        foreach (var update in updates)
        {
            for (var i = 0; i < shown.Length; i++)
            {
                if ((update.Mask & (1u << i)) != 0)
                {
                    shown[i] = update.Color;
                }
            }
        }
    }
}

public class ConfigTests
{
    [Fact]
    public void SyncMode_DefaultsToPart_SerializesAsString_AndLegacyJsonLoadsAsPart()
    {
        Assert.Equal(SyncMode.Part, new ColorSettings().SyncMode);
        Assert.Equal(SyncMode.All, new ColorSettings { SyncMode = SyncMode.All }.Clone().SyncMode);

        var config = new AppConfig();
        config.Color.SyncMode = SyncMode.All;
        var json = ConfigStore.Serialize(config);
        Assert.Contains("\"syncMode\": \"All\"", json);
        Assert.Equal(SyncMode.All, ConfigStore.Deserialize(json).Color.SyncMode);

        // Settings saved before the mode existed keep following each segment's own screen area.
        var legacy = ConfigStore.Deserialize("""{"color":{"saturation":1.4}}""");
        Assert.Equal(SyncMode.Part, legacy.Color.SyncMode);
        Assert.Equal(1.4, legacy.Color.Saturation);
    }

    [Fact]
    public void RoundTrip_PreservesDevicesRunsAndEnums()
    {
        var config = new AppConfig();
        config.Capture.Backend = Capture.CaptureBackendKind.Gdi;
        config.Color.Saturation = 1.7;
        config.Devices.Add(new DeviceConfig
        {
            Name = "Desk bars",
            Sku = "H6056",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:11:22",
            SegmentCount = 12,
            BleMode = BleStreamMode.SingleColorAlt,
            Runs =
            [
                new SegmentRun { Start = 0, Count = 6, Edge = EdgePreset.Left, Reverse = true },
                new SegmentRun { Start = 6, Count = 6, Edge = EdgePreset.Custom, CustomArea = new RectN(0.1, 0.2, 0.3, 0.4) },
            ],
        });

        var json = ConfigStore.Serialize(config);
        Assert.Contains("\"transport\": \"Ble\"", json);
        var copy = ConfigStore.Deserialize(json);
        var device = Assert.Single(copy.Devices);
        Assert.Equal(TransportKind.Ble, device.Transport);
        Assert.Equal(BleStreamMode.SingleColorAlt, device.BleMode);
        Assert.Equal(2, device.Runs.Count);
        Assert.True(device.Runs[0].Reverse);
        Assert.Equal(new RectN(0.1, 0.2, 0.3, 0.4), device.Runs[1].CustomArea);
        Assert.Equal(Capture.CaptureBackendKind.Gdi, copy.Capture.Backend);
        Assert.Equal(1.7, copy.Color.Saturation);
    }

    [Fact]
    public void Clone_DeepCopiesAllNestedCollectionsAndScalarFlagsWithoutJsonDrift()
    {
        var original = new AppConfig
        {
            SchemaVersion = 2,
            StartSyncOnLaunch = true,
            StartMinimized = true,
            MinimizeToTray = false,
            CheckForUpdatesOnLaunch = false,
            ExtraLanAddresses = ["192.168.1.50"],
            GoveeNames = [new Cloud.GoveeName { DeviceId = "AA:BB", Sku = "H6054", Name = "Desk Bars" }],
            Lighting =
            {
                Mode = Lighting.LightingMode.Scene,
                SceneId = "aurora",
                Brightness = 0.65,
                SceneSpeed = 1.4,
            },
            Devices =
            [
                new DeviceConfig
                {
                    Id = "d1",
                    Name = "Rope",
                    Sku = "H61D5",
                    SegmentCount = 13,
                    Runs = [new Layout.SegmentRun { Start = 0, Count = 13 }],
                    Groups = [new Layout.SegmentGroup { Start = 0, Count = 2 }],
                },
            ],
        };

        var clone = original.Clone();
        Assert.Equal(ConfigStore.Serialize(original), ConfigStore.Serialize(clone));

        // Mutating nested collections/objects on the clone never mutates the original.
        clone.ExtraLanAddresses.Add("10.0.0.9");
        clone.GoveeNames[0].Name = "Changed";
        clone.Lighting.Brightness = 0.2;
        clone.Devices[0].Name = "Mutated";
        clone.Devices[0].Runs[0].Count = 5;
        clone.Devices[0].Groups[0].Count = 4;

        Assert.Single(original.ExtraLanAddresses);
        Assert.Equal("Desk Bars", original.GoveeNames[0].Name);
        Assert.Equal(0.65, original.Lighting.Brightness);
        Assert.Equal("Rope", original.Devices[0].Name);
        Assert.Equal(13, original.Devices[0].Runs[0].Count);
        Assert.Equal(2, original.Devices[0].Groups[0].Count);
    }

    [Fact]
    public void Load_MissingFile_GivesDefaults_CorruptFile_IsSetAside()
    {
        var dir = Directory.CreateTempSubdirectory("sparkie-test").FullName;
        try
        {
            var path = Path.Combine(dir, "config.json");
            Assert.Empty(ConfigStore.Load(path, out var problem).Devices);
            Assert.Null(problem);

            File.WriteAllText(path, "{ not json");
            ConfigStore.Load(path, out problem);
            Assert.NotNull(problem);
            Assert.True(File.Exists(path + ".broken"));

            ConfigStore.Save(new AppConfig { StartSyncOnLaunch = true }, path);
            Assert.True(ConfigStore.Load(path, out _).StartSyncOnLaunch);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Load_IOException_ReturnsDefaultsWithProblemWithoutModifyingFile()
    {
        var dir = Directory.CreateTempSubdirectory("sparkie-config-io").FullName;
        try
        {
            var path = Path.Combine(dir, "config.json");
            const string original = """{"startSyncOnLaunch":true}""";
            File.WriteAllText(path, original);

            var loaded = ConfigStore.Load(path, out var problem, _ => throw new IOException("The process cannot access the file"));

            Assert.False(loaded.StartSyncOnLaunch);
            Assert.NotNull(problem);
            Assert.False(File.Exists(path + ".broken"));
            Assert.Equal(original, File.ReadAllText(path));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Load_UnauthorizedAccessException_ReturnsDefaultsWithProblemWithoutModifyingFile()
    {
        var dir = Directory.CreateTempSubdirectory("sparkie-config-unauth").FullName;
        try
        {
            var path = Path.Combine(dir, "config.json");
            const string original = """{"startSyncOnLaunch":true}""";
            File.WriteAllText(path, original);

            var loaded = ConfigStore.Load(path, out var problem, _ => throw new UnauthorizedAccessException("Access denied"));

            Assert.False(loaded.StartSyncOnLaunch);
            Assert.NotNull(problem);
            Assert.False(File.Exists(path + ".broken"));
            Assert.Equal(original, File.ReadAllText(path));

            if (!OperatingSystem.IsWindows() && Environment.UserName != "root")
            {
                File.SetUnixFileMode(path, UnixFileMode.None);
                try
                {
                    var realLoaded = ConfigStore.Load(path, out var realProblem);
                    Assert.False(realLoaded.StartSyncOnLaunch);
                    Assert.NotNull(realProblem);
                    Assert.False(File.Exists(path + ".broken"));
                }
                finally
                {
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }

                Assert.Equal(original, File.ReadAllText(path));
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Save_FlushesToDiskBeforeAtomicReplace()
    {
        var dir = Directory.CreateTempSubdirectory("sparkie-config-save").FullName;
        try
        {
            var path = Path.Combine(dir, "config.json");
            ConfigStore.Save(new AppConfig { StartSyncOnLaunch = false }, path);

            var flushedBeforeMove = false;
            ConfigStore.Save(new AppConfig { StartSyncOnLaunch = true }, path, stream =>
            {
                stream.Flush(flushToDisk: true);
                // While flushing the temp file, the target file must still hold the previous contents.
                Assert.True(File.Exists(path + ".tmp"));
                Assert.False(ConfigStore.Deserialize(File.ReadAllText(path)).StartSyncOnLaunch);
                flushedBeforeMove = true;
            });

            Assert.True(flushedBeforeMove);
            Assert.False(File.Exists(path + ".tmp"));
            var reloaded = ConfigStore.Load(path, out var problem);
            Assert.Null(problem);
            Assert.True(reloaded.StartSyncOnLaunch);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void EffectiveSegmentCount_FollowsModeLimits()
    {
        var d = new DeviceConfig { SegmentCount = 40, Transport = TransportKind.Ble, BleMode = BleStreamMode.Segments };
        Assert.Equal(32, d.EffectiveSegmentCount);
        d.BleMode = BleStreamMode.SingleColor;
        Assert.Equal(1, d.EffectiveSegmentCount);
        d.Transport = TransportKind.Lan;
        d.LanMode = LanStreamMode.Razer;
        Assert.Equal(40, d.EffectiveSegmentCount);
    }

    [Fact]
    public void ModelCatalog_ExtractsSkuFromBluetoothNames()
    {
        Assert.Equal("H6199", ModelCatalog.ExtractSku("ihoment_H6199_1A2B"));
        Assert.Equal("H617A", ModelCatalog.ExtractSku("Govee_H617A_99F0"));
        Assert.Null(ModelCatalog.ExtractSku("Some speaker"));
        Assert.True(ModelCatalog.LooksLikeGoveeName("GBK_H6127_ABCD"));
        Assert.False(ModelCatalog.LooksLikeGoveeName("Pixel Buds"));
    }

    [Fact]
    public void ModelCatalog_ApplyDefaults_EnablesRazerGradientAnd60FpsForMultiSegmentLanRazer()
    {
        var lanRazer = new DeviceConfig { Sku = "H6046", Transport = TransportKind.Lan };
        ModelCatalog.ApplyDefaults(lanRazer);
        Assert.True(lanRazer.RazerGradient);
        Assert.Equal(60, lanRazer.MaxFps);
        Assert.Equal(20, lanRazer.SegmentCount);

        var singleZoneLan = new DeviceConfig { Sku = "H6159", Transport = TransportKind.Lan };
        ModelCatalog.ApplyDefaults(singleZoneLan);
        Assert.False(singleZoneLan.RazerGradient);
        Assert.Equal(30, singleZoneLan.MaxFps);

        var bleBulb = new DeviceConfig { Sku = "H6008", Transport = TransportKind.Ble };
        ModelCatalog.ApplyDefaults(bleBulb);
        Assert.False(bleBulb.RazerGradient);
        Assert.Equal(30, bleBulb.MaxFps);
    }

    [Fact]
    public void ConfigStore_Normalize_ClampsChromaWeightSpatialBlendAndEdgeInset()
    {
        var low = new AppConfig
        {
            Color = new ColorSettings { ChromaWeight = -1f, SpatialBlend = -0.5f, EdgeInset = -0.1f },
        };
        ConfigStore.Normalize(low);
        Assert.Equal(0f, low.Color.ChromaWeight);
        Assert.Equal(0f, low.Color.SpatialBlend);
        Assert.Equal(0f, low.Color.EdgeInset);

        var high = new AppConfig
        {
            Color = new ColorSettings { ChromaWeight = 2f, SpatialBlend = 3f, EdgeInset = 0.5f },
        };
        ConfigStore.Normalize(high);
        Assert.Equal(1f, high.Color.ChromaWeight);
        Assert.Equal(1f, high.Color.SpatialBlend);
        Assert.Equal(0.10f, high.Color.EdgeInset);

        var nan = new AppConfig
        {
            Color = new ColorSettings { ChromaWeight = float.NaN, SpatialBlend = float.PositiveInfinity, EdgeInset = float.NegativeInfinity },
        };
        ConfigStore.Normalize(nan);
        Assert.Equal(0.35f, nan.Color.ChromaWeight);
        Assert.Equal(0.25f, nan.Color.SpatialBlend);
        Assert.Equal(0.02f, nan.Color.EdgeInset);
    }

    [Fact]
    public void LegacyConfig_WithoutRoomOrSortOrder_LoadsWithoutWarningsAndPreservesOrder()
    {
        var path = Path.Combine(Path.GetTempPath(), $"sparkie-legacy-room-{Guid.NewGuid():N}.json");
        try
        {
            const string legacyJson = """
                {
                  "schemaVersion": 1,
                  "devices": [
                    { "id": "first", "name": "Desk Bars", "sku": "H6056", "address": "192.168.1.10" },
                    { "id": "second", "name": "Wall Strip", "sku": "H6199", "address": "192.168.1.11" },
                    { "id": "third", "name": "Floor Lamp", "sku": "H6076", "address": "192.168.1.12" }
                  ]
                }
                """;
            File.WriteAllText(path, legacyJson);

            var loaded = ConfigStore.Load(path, out var problem);
            Assert.Null(problem);
            Assert.Equal(1, loaded.SchemaVersion);
            Assert.Equal(["first", "second", "third"], loaded.Devices.Select(d => d.Id).ToArray());
            Assert.All(loaded.Devices, d => Assert.Equal(string.Empty, d.Room));
            Assert.Equal([0, 1, 2], loaded.Devices.Select(d => d.SortOrder).ToArray());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ConfigStore_Normalize_TrimsRoomAndNormalizesSortOrderDeterministically()
    {
        var config = new AppConfig
        {
            Devices =
            [
                new DeviceConfig
                {
                    Id = "a",
                    Name = "A",
                    Room = "  Desk  ",
                    SortOrder = 10,
                    Groups = [new SegmentGroup { Members = [0, 1] }],
                },
                new DeviceConfig
                {
                    Id = "b",
                    Name = "B",
                    Room = null!,
                    SortOrder = -2,
                },
                new DeviceConfig
                {
                    Id = "c",
                    Name = "C",
                    Room = "   ",
                    SortOrder = 10,
                },
            ],
        };

        ConfigStore.Normalize(config);

        Assert.Equal(["b", "a", "c"], config.Devices.Select(d => d.Id).ToArray());
        Assert.Equal([0, 1, 2], config.Devices.Select(d => d.SortOrder).ToArray());
        Assert.Equal(string.Empty, config.Devices[0].Room);
        Assert.Equal("Desk", config.Devices[1].Room);
        Assert.Equal(string.Empty, config.Devices[2].Room);
        // DeviceConfig.Groups remains dedicated to per-device segment groups.
        var group = Assert.Single(config.Devices[1].Groups);
        Assert.Equal(0, group.Start);
        Assert.Equal(2, group.Count);
    }

    [Fact]
    public void RoomAndSortOrder_RoundTripAndClonePreserveValuesWithoutBumpingSchemaVersion()
    {
        var config = new AppConfig
        {
            Devices =
            [
                new DeviceConfig
                {
                    Id = "desk-1",
                    Name = "Desk Left",
                    Room = "Desk",
                    SortOrder = 2,
                },
            ],
        };

        Assert.Equal(1, config.SchemaVersion);
        var cloned = config.Clone();
        Assert.Equal("Desk", cloned.Devices[0].Room);
        Assert.Equal(2, cloned.Devices[0].SortOrder);

        var json = ConfigStore.Serialize(config);
        Assert.Contains("\"room\": \"Desk\"", json);
        Assert.Contains("\"sortOrder\": 2", json);

        var loaded = ConfigStore.Deserialize(json);
        Assert.Equal(1, loaded.SchemaVersion);
        var device = Assert.Single(loaded.Devices);
        Assert.Equal("Desk", device.Room);
        Assert.Equal(2, device.SortOrder);
    }

    [Fact]
    public void ExcludedSegments_NormalizesClonesAndRoundTrips_WhileLegacyJsonDefaultsEmpty()
    {
        var config = new AppConfig
        {
            Devices =
            [
                new DeviceConfig
                {
                    Id = "strip-1",
                    Name = "TV Strip",
                    Transport = TransportKind.Lan,
                    LanMode = LanStreamMode.Razer,
                    SegmentCount = 6,
                    ExcludedSegments = [5, -1, 2, 6, 2, 0, 99],
                },
                new DeviceConfig
                {
                    Id = "bulb-1",
                    Name = "Single Bulb",
                    Transport = TransportKind.Lan,
                    LanMode = LanStreamMode.ColorWc,
                    SegmentCount = 6,
                    ExcludedSegments = [2, 0, -3, 0],
                },
            ],
        };

        ConfigStore.Normalize(config);

        Assert.Equal([0, 2, 5], config.Devices[0].ExcludedSegments);
        Assert.Equal([0], config.Devices[1].ExcludedSegments);

        var cloned = config.Clone();
        Assert.Equal([0, 2, 5], cloned.Devices[0].ExcludedSegments);
        cloned.Devices[0].ExcludedSegments.Add(3);
        Assert.Equal([0, 2, 5], config.Devices[0].ExcludedSegments);

        var json = ConfigStore.Serialize(config);
        Assert.Contains("\"excludedSegments\"", json);
        var loaded = ConfigStore.Deserialize(json);
        Assert.Equal([0, 2, 5], loaded.Devices[0].ExcludedSegments);

        var legacy = ConfigStore.Deserialize("""{"devices":[{"id":"legacy","name":"Old","segmentCount":4}]}""");
        ConfigStore.Normalize(legacy);
        Assert.Empty(Assert.Single(legacy.Devices).ExcludedSegments);
    }

    [Fact]
    public void SourceGeneratedJson_UsesCamelCaseStringEnums_SupportsCommentsAndTrailingCommas_AndBacksJsonOptions()
    {
        Assert.Same(SparkieJsonContext.Default, ConfigStore.JsonOptions.TypeInfoResolver);

        var config = new AppConfig
        {
            Capture = new Capture.CaptureSettings
            {
                Backend = Capture.CaptureBackendKind.DesktopDuplication,
                TargetFps = 60,
                LetterboxDetection = true,
            },
            Color = new ColorSettings
            {
                Transition = TransitionStyle.Blend,
                SyncMode = SyncMode.All,
            },
            Lighting = new Lighting.LightingSettings
            {
                Mode = Lighting.LightingMode.Scene,
                SceneId = "aurora",
            },
            Devices =
            [
                new DeviceConfig
                {
                    Id = "d-wire",
                    Name = "Wire Test",
                    Sku = "H6056",
                    Transport = TransportKind.Ble,
                    LanMode = LanStreamMode.PtRealSegments,
                    BleMode = BleStreamMode.SingleColorAlt,
                    BleEncryption = BleEncryptionMode.On,
                    Calibration = new SegmentCalibration { Orientation = DeviceOrientation.Rotated90 },
                    Runs =
                    [
                        new SegmentRun
                        {
                            Start = 0,
                            Count = 6,
                            Edge = EdgePreset.Custom,
                            CustomArea = new RectN(0.1, 0.2, 0.3, 0.4),
                            CustomAxis = RunAxis.Vertical,
                        },
                    ],
                },
            ],
        };

        var json = ConfigStore.Serialize(config);
        Assert.Contains("\n  \"schemaVersion\": 1,", json, StringComparison.Ordinal);
        Assert.Contains("\"backend\": \"DesktopDuplication\"", json, StringComparison.Ordinal);
        Assert.Contains("\"transition\": \"Blend\"", json, StringComparison.Ordinal);
        Assert.Contains("\"syncMode\": \"All\"", json, StringComparison.Ordinal);
        Assert.Contains("\"mode\": \"Scene\"", json, StringComparison.Ordinal);
        Assert.Contains("\"transport\": \"Ble\"", json, StringComparison.Ordinal);
        Assert.Contains("\"lanMode\": \"PtRealSegments\"", json, StringComparison.Ordinal);
        Assert.Contains("\"bleMode\": \"SingleColorAlt\"", json, StringComparison.Ordinal);
        Assert.Contains("\"bleEncryption\": \"On\"", json, StringComparison.Ordinal);
        Assert.Contains("\"orientation\": \"Rotated90\"", json, StringComparison.Ordinal);
        Assert.Contains("\"edge\": \"Custom\"", json, StringComparison.Ordinal);
        Assert.Contains("\"customAxis\": \"Vertical\"", json, StringComparison.Ordinal);
        Assert.Equal(json, JsonSerializer.Serialize(config, ConfigStore.JsonOptions));

        const string legacyWithCommentsAndTrailingCommas = """
            {
              // Hand-edited legacy config with comments and trailing commas
              "schemaVersion": 1,
              "capture": {
                "backend": "Gdi",
                "targetFps": 45,
              },
              "color": {
                /* Block comment */
                "transition": "Blend",
                "saturation": 1.6,
              },
              "devices": [
                {
                  "id": "legacy-1",
                  "name": "Old Strip",
                  "transport": "Ble",
                  "bleMode": "SingleColorAlt",
                },
              ],
            }
            """;

        var loaded = ConfigStore.Deserialize(legacyWithCommentsAndTrailingCommas);
        Assert.Equal(Capture.CaptureBackendKind.Gdi, loaded.Capture.Backend);
        Assert.Equal(45, loaded.Capture.TargetFps);
        Assert.Equal(TransitionStyle.Blend, loaded.Color.Transition);
        Assert.Equal(1.6, loaded.Color.Saturation);
        var device = Assert.Single(loaded.Devices);
        Assert.Equal("legacy-1", device.Id);
        Assert.Equal(TransportKind.Ble, device.Transport);
        Assert.Equal(BleStreamMode.SingleColorAlt, device.BleMode);
    }

    [Fact]
    public void ResolveDirectory_CommandLinePrecedesPortableAndDefault_AndSupportsEqualsForm()
    {
        var root = Directory.CreateTempSubdirectory("sparkie-resolve-cli").FullName;
        try
        {
            var defaultDir = Path.Combine(root, "default");
            var exeDir = Path.Combine(root, "exe");
            var cliDir = Path.Combine(root, "custom-cli");
            var cliDir2 = Path.Combine(root, "custom-cli-eq");
            Directory.CreateDirectory(exeDir);
            File.WriteAllText(Path.Combine(exeDir, ConfigStore.PortableMarkerFileName), string.Empty);
            File.WriteAllText(Path.Combine(exeDir, ConfigStore.ConfigFileName), "{}");
            var exePath = Path.Combine(exeDir, "Sparkie.exe");

            var spaced = ConfigStore.ResolveDirectory(["--minimized", "--config-dir", cliDir], exePath, defaultDir);
            Assert.Equal(ConfigDirectorySource.CommandLine, spaced.Source);
            Assert.Equal(cliDir, spaced.Directory);
            Assert.Equal(Path.Combine(cliDir, "config.json"), spaced.ConfigPath);
            Assert.Equal(Path.Combine(cliDir, "sparkie.log"), spaced.LogPath);
            Assert.False(spaced.IsPortable);
            Assert.True(spaced.IsCustom);
            Assert.Null(spaced.Warning);

            var equalsForm = ConfigStore.ResolveDirectory([$"--config-dir={cliDir2}"], exePath, defaultDir);
            Assert.Equal(ConfigDirectorySource.CommandLine, equalsForm.Source);
            Assert.Equal(cliDir2, equalsForm.Directory);
            Assert.Null(equalsForm.Warning);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void ResolveDirectory_RejectsMissingOrRelativeConfigDir_WithWarningAndDefaultFallback()
    {
        var root = Directory.CreateTempSubdirectory("sparkie-resolve-invalid-cli").FullName;
        try
        {
            var defaultDir = Path.Combine(root, "default");
            var exePath = Path.Combine(root, "exe", "Sparkie.exe");

            var missing = ConfigStore.ResolveDirectory(["--config-dir"], exePath, defaultDir);
            Assert.Equal(ConfigDirectorySource.Default, missing.Source);
            Assert.Equal(defaultDir, missing.Directory);
            Assert.NotNull(missing.Warning);

            var flagNext = ConfigStore.ResolveDirectory(["--config-dir", "--minimized"], exePath, defaultDir);
            Assert.Equal(ConfigDirectorySource.Default, flagNext.Source);
            Assert.Equal(defaultDir, flagNext.Directory);
            Assert.NotNull(flagNext.Warning);

            var relative = ConfigStore.ResolveDirectory(["--config-dir", "relative/settings"], exePath, defaultDir);
            Assert.Equal(ConfigDirectorySource.Default, relative.Source);
            Assert.Equal(defaultDir, relative.Directory);
            Assert.NotNull(relative.Warning);
            Assert.Contains("full path", relative.Warning, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void ResolveDirectory_DetectsPortableMarkerAndSiblingConfig_AndFallsBackWhenReadOnly()
    {
        var root = Directory.CreateTempSubdirectory("sparkie-resolve-portable").FullName;
        try
        {
            var defaultDir = Path.Combine(root, "default");
            var exeDir = Path.Combine(root, "exe");
            Directory.CreateDirectory(exeDir);
            var exePath = Path.Combine(exeDir, "Sparkie.exe");

            // Neither marker nor sibling config -> default.
            var baseline = ConfigStore.ResolveDirectory([], exePath, defaultDir);
            Assert.Equal(ConfigDirectorySource.Default, baseline.Source);
            Assert.Equal(defaultDir, baseline.Directory);
            Assert.False(baseline.IsPortable);
            Assert.Null(baseline.Warning);

            // Sibling config.json -> portable mode.
            var siblingConfig = Path.Combine(exeDir, ConfigStore.ConfigFileName);
            File.WriteAllText(siblingConfig, """{"schemaVersion":1}""");
            var fromSibling = ConfigStore.ResolveDirectory([], exePath, defaultDir);
            Assert.Equal(ConfigDirectorySource.SiblingConfig, fromSibling.Source);
            Assert.Equal(exeDir, fromSibling.Directory);
            Assert.True(fromSibling.IsPortable);
            Assert.Null(fromSibling.Warning);

            // sparkie.portable marker takes precedence over sibling config.json.
            var marker = Path.Combine(exeDir, ConfigStore.PortableMarkerFileName);
            File.WriteAllText(marker, string.Empty);
            var fromMarker = ConfigStore.ResolveDirectory([], exePath, defaultDir);
            Assert.Equal(ConfigDirectorySource.PortableMarker, fromMarker.Source);
            Assert.Equal(exeDir, fromMarker.Directory);
            Assert.True(fromMarker.IsPortable);
            Assert.Null(fromMarker.Warning);

            // Read-only portable directory falls back to default with a warning.
            var readOnlyFallback = ConfigStore.ResolveDirectory(
                [],
                exePath,
                defaultDir,
                canWriteDirectory: _ => false);
            Assert.Equal(ConfigDirectorySource.Default, readOnlyFallback.Source);
            Assert.Equal(defaultDir, readOnlyFallback.Directory);
            Assert.False(readOnlyFallback.IsPortable);
            Assert.NotNull(readOnlyFallback.Warning);
            Assert.Contains("not writable", readOnlyFallback.Warning, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void TryLoadForImport_ValidatesAndNormalizes_AndRejectsInvalidWithoutMutatingDisk()
    {
        var dir = Directory.CreateTempSubdirectory("sparkie-import-validate").FullName;
        try
        {
            // Missing file.
            Assert.False(ConfigStore.TryLoadForImport(Path.Combine(dir, "missing.json"), out var missingCfg, out var missingErr));
            Assert.Null(missingCfg);
            Assert.NotNull(missingErr);

            // Empty file.
            var emptyPath = Path.Combine(dir, "empty.json");
            File.WriteAllText(emptyPath, "   \r\n ");
            Assert.False(ConfigStore.TryLoadForImport(emptyPath, out _, out var emptyErr));
            Assert.NotNull(emptyErr);
            Assert.False(File.Exists(emptyPath + ".broken"));

            // Corrupt JSON.
            var corruptPath = Path.Combine(dir, "corrupt.json");
            const string corruptJson = "{ not valid json";
            File.WriteAllText(corruptPath, corruptJson);
            Assert.False(ConfigStore.TryLoadForImport(corruptPath, out _, out var corruptErr));
            Assert.NotNull(corruptErr);
            Assert.False(File.Exists(corruptPath + ".broken"));
            Assert.Equal(corruptJson, File.ReadAllText(corruptPath));

            // Non-object JSON.
            var arrayPath = Path.Combine(dir, "array.json");
            File.WriteAllText(arrayPath, "[1, 2, 3]");
            Assert.False(ConfigStore.TryLoadForImport(arrayPath, out _, out var arrayErr));
            Assert.NotNull(arrayErr);

            // Unrecognized JSON object.
            var unrelatedPath = Path.Combine(dir, "unrelated.json");
            File.WriteAllText(unrelatedPath, """{"hello":"world"}""");
            Assert.False(ConfigStore.TryLoadForImport(unrelatedPath, out _, out var unrelatedErr));
            Assert.NotNull(unrelatedErr);

            // Valid Sparkie config with out-of-range values gets normalized.
            var validPath = Path.Combine(dir, "valid.json");
            File.WriteAllText(validPath, """
                {
                  "schemaVersion": 1,
                  "capture": { "targetFps": 999 },
                  "color": { "saturation": 9.5 },
                  "devices": [
                    { "id": "d1", "name": "Imported Light", "room": "  Desk  ", "segmentCount": 12 }
                  ]
                }
                """);
            Assert.True(ConfigStore.TryLoadForImport(validPath, out var validCfg, out var validErr));
            Assert.Null(validErr);
            Assert.NotNull(validCfg);
            Assert.Equal(120, validCfg.Capture.TargetFps);
            Assert.Equal(4.0, validCfg.Color.Saturation);
            var device = Assert.Single(validCfg.Devices);
            Assert.Equal("Imported Light", device.Name);
            Assert.Equal("Desk", device.Room);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void LegacyConfig_WithOnlyAddress_SeedsActiveTransportSlotAndRoundTripsBothSlots()
    {
        const string legacyJson = """
            {
              "schemaVersion": 1,
              "devices": [
                {
                  "id": "lan-1",
                  "name": "Desk Bars",
                  "transport": "Lan",
                  "address": "192.168.1.42"
                },
                {
                  "id": "ble-1",
                  "name": "Bed Lamp",
                  "transport": "Ble",
                  "address": "A4:C1:38:12:34:56"
                }
              ]
            }
            """;

        var path = Path.Combine(Path.GetTempPath(), $"sparkie-legacy-config-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, legacyJson);
            var loaded = ConfigStore.Load(path, out var problem);
            Assert.Null(problem);
            Assert.Equal(2, loaded.Devices.Count);

            var lan = loaded.Devices[0];
            Assert.Equal("192.168.1.42", lan.Address);
            Assert.Equal("192.168.1.42", lan.LanAddress);
            Assert.Equal(string.Empty, lan.BleAddress);

            var ble = loaded.Devices[1];
            Assert.Equal("A4:C1:38:12:34:56", ble.Address);
            Assert.Equal(string.Empty, ble.LanAddress);
            Assert.Equal("A4:C1:38:12:34:56", ble.BleAddress);

            // Saving and reloading preserves both transport slots and keeps Address synchronized with the active transport.
            lan.SetTransportAddress(TransportKind.Ble, "A4:C1:38:AA:BB:CC");
            lan.Transport = TransportKind.Ble;
            lan.Address = lan.GetTransportAddress(TransportKind.Ble);

            ConfigStore.Save(loaded, path);
            var reloaded = ConfigStore.Load(path, out problem);
            Assert.Null(problem);
            var reloadedLan = reloaded.Devices[0];
            Assert.Equal(TransportKind.Ble, reloadedLan.Transport);
            Assert.Equal("A4:C1:38:AA:BB:CC", reloadedLan.Address);
            Assert.Equal("192.168.1.42", reloadedLan.LanAddress);
            Assert.Equal("A4:C1:38:AA:BB:CC", reloadedLan.BleAddress);

            // Switching to a transport with an empty slot keeps Address empty while preserving the other transport's slot.
            reloadedLan.SetTransportAddress(TransportKind.Ble, string.Empty);
            ConfigStore.Save(reloaded, path);
            var reloadedEmptyBle = ConfigStore.Load(path, out problem).Devices[0];
            Assert.Null(problem);
            Assert.Equal(TransportKind.Ble, reloadedEmptyBle.Transport);
            Assert.Equal(string.Empty, reloadedEmptyBle.Address);
            Assert.Equal(string.Empty, reloadedEmptyBle.BleAddress);
            Assert.Equal("192.168.1.42", reloadedEmptyBle.LanAddress);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }
}
