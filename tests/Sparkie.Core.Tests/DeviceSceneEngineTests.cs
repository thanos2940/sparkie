using System.Net;
using System.Net.Sockets;
using Sparkie.Core.Ble;
using Sparkie.Core.Capture;
using Sparkie.Core.Cloud;
using Sparkie.Core.Color;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Engine;
using Sparkie.Core.Lan;
using Sparkie.Core.Lighting;
using Sparkie.Core.Logging;
using Sparkie.Core.Tests.Fakes;
using Xunit;

namespace Sparkie.Core.Tests;

public sealed class DeviceSceneEngineTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static int FreeUdpPort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    private static AppConfig CreateLanConfig(LightingMode mode, DeviceSceneSelection? deviceScene = null) =>
        new()
        {
            Lighting = new LightingSettings
            {
                Mode = mode,
                SolidColor = new Rgb(0x20, 0x80, 0xFF),
                DeviceScene = deviceScene,
            },
            Devices =
            [
                new DeviceConfig
                {
                    Id = "desk-bars",
                    Name = "Desk Bars",
                    Sku = "H6056",
                    LanDeviceId = FakeGoveeLanDevice.DefaultDeviceId,
                    Address = "127.0.0.1",
                    Transport = TransportKind.Lan,
                    Enabled = true,
                    SegmentCount = 10,
                },
            ],
        };

    [Fact]
    public async Task EnteringDeviceScene_DisablesRazerStopsHostFrames_LeavesRunningOnClose_AndResumesOnSwitchBack()
    {
        var ct = TestContext.Current.CancellationToken;
        var replyPort = FreeUdpPort();
        using var light = new FakeGoveeLanDevice(replyPort);
        var lanOptions = new GoveeLanOptions
        {
            CommandPort = light.CommandPort,
            ScanPort = light.ScanPort,
            ListenPort = replyPort,
            UseMulticast = false,
            UseBroadcast = false,
        };

        using var lan = new GoveeLanClient(NullLog.Instance, lanOptions);
        lan.Start();
        var factory = new LightOutputFactory(lan, null, NullLog.Instance);
        await using var engine = new SyncEngine(
            new PortableCaptureProvider(),
            factory,
            NullLog.Instance);

        // 1. Start in SolidColor -> engine streams Razer frames to the LAN light.
        var solidConfig = CreateLanConfig(LightingMode.SolidColor);
        engine.Start(solidConfig);
        await light.WaitForRazerFrameAsync(frame => frame.Length > 0, Timeout);
        Assert.True(light.RazerEnables >= 1);

        // 2. Switch to DeviceScene via UpdateConfigAndReleaseAsync -> sends GoveeRazer.Disable and stops streaming.
        var sceneSelection = new DeviceSceneSelection
        {
            SceneId = 3853,
            ParamId = 4280,
            Name = "Sunrise",
            Kind = GoveeDeviceSceneKind.BuiltIn,
        };
        var deviceSceneConfig = CreateLanConfig(LightingMode.DeviceScene, sceneSelection);
        await engine.UpdateConfigAndReleaseAsync(deviceSceneConfig, ["desk-bars"], ct);

        Assert.True(light.RazerDisables >= 1, "Expected GoveeRazer.Disable before handing off to native device scene.");
        var framesAfterRelease = light.RazerFrames.Count;
        var disablesAfterRelease = light.RazerDisables;
        var turnsAfterRelease = light.TurnValues.Count;

        // Wait a few frame intervals and confirm zero host RGB frames are sent while in DeviceScene.
        await Task.Delay(250, ct);
        Assert.Equal(framesAfterRelease, light.RazerFrames.Count);

        // 3. Switch back to SolidColor -> engine immediately resumes Razer output.
        var resumeConfig = CreateLanConfig(LightingMode.SolidColor);
        resumeConfig.Lighting.SolidColor = new Rgb(0xFF, 0x40, 0x10);
        engine.UpdateConfig(resumeConfig);

        await light.WaitForRazerFrameAsync(
            frame => frame.Any(c => c.R > 200 && c.B < 80),
            Timeout);
        Assert.True(light.RazerFrames.Count > framesAfterRelease);

        // 4. Switch to DeviceScene again, then stop Sparkie -> light is NOT turned off or disabled again.
        await engine.UpdateConfigAndReleaseAsync(deviceSceneConfig, ["desk-bars"], ct);
        var disablesBeforeStop = light.RazerDisables;
        var turnsBeforeStop = light.TurnValues.Count;
        Assert.True(disablesBeforeStop > disablesAfterRelease);

        await engine.StopAsync();
        await Task.Delay(100, ct);
        Assert.Equal(disablesBeforeStop, light.RazerDisables);
        Assert.Equal(turnsBeforeStop, light.TurnValues.Count);
        Assert.True(turnsBeforeStop >= turnsAfterRelease);
    }

    [Fact]
    public async Task GlobalDeviceSceneWithoutOverride_KeepsIncompatibleOutputsAliveInSolidColorWithoutScreenCapture()
    {
        var ct = TestContext.Current.CancellationToken;
        var replyPort = FreeUdpPort();
        using var light = new FakeGoveeLanDevice(replyPort);
        var lanOptions = new GoveeLanOptions
        {
            CommandPort = light.CommandPort,
            ScanPort = light.ScanPort,
            ListenPort = replyPort,
            UseMulticast = false,
            UseBroadcast = false,
        };

        using var lan = new GoveeLanClient(NullLog.Instance, lanOptions);
        lan.Start();
        var bleLink = new FakeBleLink { Sku = "H6008", EchoKeepAlives = true };
        var capture = FakeScreenCaptureProvider.Solid(new Rgb(0, 255, 0));

        var factory = new LightOutputFactory(lan, new DelegateBluetoothPlatform(bleLink), NullLog.Instance);
        await using var engine = new SyncEngine(capture, factory, NullLog.Instance);

        var sceneSelection = new DeviceSceneSelection
        {
            SceneId = 3853,
            ParamId = 4280,
            Name = "Sunrise",
            Kind = GoveeDeviceSceneKind.BuiltIn,
        };

        var bleDevice = new DeviceConfig
        {
            Id = "bedside-ble",
            Name = "Bedside Lamp",
            Sku = "H6008",
            Address = "A4:C1:38:12:E1:4F",
            Transport = TransportKind.Ble,
            BleMode = BleStreamMode.SingleColorAlt,
            Enabled = true,
            SegmentCount = 1,
        };
        var unidentifiedLan = new DeviceConfig
        {
            Id = "unidentified-lan",
            Name = "Unknown LAN Light",
            Sku = "",
            LanDeviceId = "",
            Address = "127.0.0.1",
            Transport = TransportKind.Lan,
            Enabled = true,
            SegmentCount = 4,
        };
        var compatibleLan = new DeviceConfig
        {
            Id = "desk-bars",
            Name = "Desk Bars",
            Sku = "H6056",
            LanDeviceId = FakeGoveeLanDevice.DefaultDeviceId,
            Address = "127.0.0.1",
            Transport = TransportKind.Lan,
            Enabled = true,
            SegmentCount = 10,
        };

        Assert.False(bleDevice.CanPlayDeviceScenes);
        Assert.False(unidentifiedLan.CanPlayDeviceScenes);
        Assert.True(compatibleLan.CanPlayDeviceScenes);

        var config = new AppConfig
        {
            Lighting = new LightingSettings
            {
                Mode = LightingMode.DeviceScene,
                SolidColor = new Rgb(220, 90, 30),
                Brightness = 1.0,
                DeviceScene = sceneSelection,
            },
            Devices = [compatibleLan, bleDevice, unidentifiedLan],
        };

        // 1. Start directly in global DeviceScene with no per-light overrides (e.g. legacy config or newly added BLE light).
        engine.Start(config);
        Assert.False(engine.HasOutputFor("desk-bars"));
        Assert.True(engine.HasOutputFor("bedside-ble"));
        Assert.True(engine.HasOutputFor("unidentified-lan"));

        var deadline = DateTime.UtcNow + Timeout;
        while (DateTime.UtcNow < deadline && !bleLink.Frames.Any(f => f.Length >= 3 && f[0] == 0x33 && f[1] == 0x05))
        {
            await Task.Delay(25, ct);
        }

        Assert.Contains(bleLink.Frames, f => f.Length >= 3 && f[0] == 0x33 && f[1] == 0x05);
        Assert.Equal(0, capture.CreateCount);

        // 2. Lighting-only fast path update while in global DeviceScene keeps incompatible slots alive and streaming.
        var updated = config.Clone();
        updated.Lighting.SolidColor = new Rgb(40, 120, 240);
        engine.UpdateConfig(updated);

        Assert.False(engine.HasOutputFor("desk-bars"));
        Assert.True(engine.HasOutputFor("bedside-ble"));
        Assert.True(engine.HasOutputFor("unidentified-lan"));
        Assert.Equal(0, capture.CreateCount);
    }
}
