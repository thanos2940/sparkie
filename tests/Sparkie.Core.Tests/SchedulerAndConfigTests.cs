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
}
