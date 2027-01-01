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

        Assert.True(
            SpinWait.SpinUntil(() => light.RazerDisables >= 3, Timeout),
            $"Expected all 3 GoveeRazer.Disable packets before handing off to native device scene, got {light.RazerDisables}.");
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
        Assert.True(
            SpinWait.SpinUntil(() => light.RazerDisables >= disablesAfterRelease + 3, Timeout),
            $"Expected all 3 GoveeRazer.Disable packets on second handoff, got {light.RazerDisables} (was {disablesAfterRelease}).");
        var disablesBeforeStop = light.RazerDisables;
        var turnsBeforeStop = light.TurnValues.Count;

        await engine.StopAsync();
        await Task.Delay(100, ct);
        Assert.Equal(disablesBeforeStop, light.RazerDisables);
        Assert.Equal(turnsBeforeStop, light.TurnValues.Count);
        Assert.True(turnsBeforeStop >= turnsAfterRelease);
    }
}
