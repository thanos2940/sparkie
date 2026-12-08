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
    public void FirstPlan_GroupsIdenticalColoursIntoOnePacketEach()
    {
        var s = new SegmentScheduler(6);
        var updates = new SegmentUpdate[8];
        var n = s.Plan([Red, Red, Red, Blue, Blue, Red], 8, 0, updates);
        Assert.Equal(2, n);
        Assert.Contains(updates[..n], u => u.Color == Red && u.Mask == 0b100111);
        Assert.Contains(updates[..n], u => u.Color == Blue && u.Mask == 0b011000);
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
