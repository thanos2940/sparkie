using System.Net;
using System.Net.Sockets;
using Sparkie.Core.Ble;
using Sparkie.Core.Capture;
using Sparkie.Core.Color;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Engine;
using Sparkie.Core.Lan;
using Sparkie.Core.Layout;
using Sparkie.Core.Logging;
using Sparkie.Core.Protocol;
using Sparkie.Core.Tests.Fakes;
using Xunit;

namespace Sparkie.Core.Tests;

public sealed class LanTransportTests : IDisposable
{
    private readonly int _replyPort = FreeUdpPort();
    private readonly FakeGoveeLanDevice _light;
    private readonly GoveeLanClient _client;

    public LanTransportTests()
    {
        _light = new FakeGoveeLanDevice(_replyPort);
        _client = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            CommandPort = _light.CommandPort,
            ScanPort = _light.ScanPort,
            ListenPort = _replyPort,
            UseMulticast = false,
            UseBroadcast = false,
        });
    }

    [Fact]
    public async Task Scan_DiscoversLight()
    {
        var found = new TaskCompletionSource<LanDeviceInfo>();
        _client.DeviceDiscovered += info => found.TrySetResult(info);
        _client.Scan([IPAddress.Loopback]);
        var info = await found.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal("H6056", info.Sku);
        Assert.Equal(IPAddress.Loopback, info.Address);
        Assert.True(_client.ListeningForBroadcasts);
    }

    [Fact]
    public async Task QueryStatus_GetsReplyOnSendingSocket()
    {
        var status = await _client.QueryStatusAsync(IPAddress.Loopback, TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.NotNull(status);
        Assert.Equal(80, status.Brightness);
        Assert.Equal(new Rgb(1, 2, 3), status.Color);
    }

    [Fact]
    public async Task RazerOutput_EnablesStreamsFramesAndDisablesOnStop()
    {
        var device = new DeviceConfig { Address = "127.0.0.1", SegmentCount = 3, LanMode = LanStreamMode.Razer, RazerStartDelayMs = 0 };
        await using var output = new LanLightOutput(device, _client, NullLog.Instance);
        output.Start();
        Rgb[] colors = [new(255, 0, 0), new(0, 255, 0), new(0, 0, 255)];
        var frame = await PumpUntil(output, colors, () => _light.RazerFrames.Any(f => f.SequenceEqual(colors)));
        Assert.True(frame);
        Assert.True(_light.RazerEnables >= 1);
        Assert.Contains("turn", _light.Commands);
        Assert.Equal(OutputState.Running, output.State);

        await output.StopAsync();
        Assert.True(SpinWait.SpinUntil(() => _light.RazerDisables >= 3, 2000));
    }

    [Fact]
    public async Task RazerOutput_KeepsAliveWithoutNewFrames()
    {
        var device = new DeviceConfig { Address = "127.0.0.1", SegmentCount = 1, RazerStartDelayMs = 0 };
        await using var output = new LanLightOutput(device, _client, NullLog.Instance);
        output.Start();
        output.Submit([new Rgb(9, 9, 9)]);
        await Task.Delay(2600, TestContext.Current.CancellationToken);
        Assert.True(_light.RazerFrames.Count >= 2, $"expected keep-alive resends, got {_light.RazerFrames.Count}");
    }

    [Fact]
    public async Task ColorWcOutput_SendsAverageColour()
    {
        var device = new DeviceConfig { Address = "127.0.0.1", SegmentCount = 2, LanMode = LanStreamMode.ColorWc, TurnOnWhenSyncStarts = false };
        await using var output = new LanLightOutput(device, _client, NullLog.Instance);
        output.Start();
        Assert.True(await PumpUntil(output, [new Rgb(200, 0, 0)], () => _light.Commands.Contains("colorwc")));
        Assert.DoesNotContain("razer", _light.Commands);
    }

    [Fact]
    public async Task PtRealOutput_SendsMaskedSegmentFrames()
    {
        var device = new DeviceConfig { Address = "127.0.0.1", SegmentCount = 4, LanMode = LanStreamMode.PtRealSegments };
        await using var output = new LanLightOutput(device, _client, NullLog.Instance);
        output.Start();
        Rgb[] colors = [new(255, 0, 0), new(255, 0, 0), new(0, 0, 255), new(0, 0, 255)];
        Assert.True(await PumpUntil(output, colors, () => _light.PtRealFrames.Count >= 2));
        var frames = _light.PtRealFrames.ToArray();
        Assert.All(frames, f => Assert.True(GoveeBle.IsValidFrame(f)));
        Assert.Contains(frames, f => f[4] == 255 && f[12] == 0b0011);
        Assert.Contains(frames, f => f[6] == 255 && f[12] == 0b1100);
    }

    [Fact]
    public async Task RazerOutput_ReArmsWhenLightReportsItLeftStreamingMode()
    {
        var device = new DeviceConfig { Address = "127.0.0.1", SegmentCount = 1, RazerStartDelayMs = 0 };
        await using var output = new LanLightOutput(device, _client, NullLog.Instance);
        output.Start();
        Assert.True(await PumpUntil(output, [new Rgb(1, 1, 1)], () => _light.RazerEnables >= 3 && !_light.RazerFrames.IsEmpty));
        _light.RazerArmed = false; // e.g. someone picked a scene in the Govee app
        var enables = _light.RazerEnables;
        Assert.True(await PumpUntil(output, [new Rgb(1, 1, 1)], () => _light.RazerEnables > enables, TimeSpan.FromSeconds(25)));
    }

    public void Dispose()
    {
        _client.Dispose();
        _light.Dispose();
    }

    internal static async Task<bool> PumpUntil(ILightOutput output, Rgb[] colors, Func<bool> done, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
        while (DateTime.UtcNow < deadline)
        {
            output.Submit(colors);
            if (done())
            {
                return true;
            }

            await Task.Delay(30);
        }

        return done();
    }

    internal static int FreeUdpPort()
    {
        using var s = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)s.Client.LocalEndPoint!).Port;
    }
}

public class BleTransportTests
{
    [Fact]
    public async Task Segments_PlainLight_ReceivesPowerAndMaskedColours()
    {
        var link = new FakeBleLink();
        var device = new DeviceConfig { Transport = TransportKind.Ble, Address = "A4:C1:38:11:22:33", SegmentCount = 4, BleMode = BleStreamMode.Segments };
        await using var output = new BleLightOutput(device, link, NullLog.Instance);
        output.Start();
        Rgb[] colors = [new(255, 0, 0), new(255, 0, 0), new(0, 255, 0), new(0, 0, 255)];
        Assert.True(await LanTransportTests.PumpUntil(output, colors, () => link.Frames.Count >= 4));
        var frames = link.Frames.ToArray();
        Assert.Equal(GoveeBle.Power(true), frames[0]);
        Assert.Contains(frames, f => f[2] == 0x15 && f[4] == 255 && f[12] == 0b0011);
        Assert.Contains(frames, f => f[2] == 0x15 && f[5] == 255 && f[12] == 0b0100);
        Assert.Contains(frames, f => f[2] == 0x15 && f[6] == 255 && f[12] == 0b1000);
    }

    [Fact]
    public async Task SingleColour_UsesSubMode02()
    {
        var link = new FakeBleLink();
        var device = new DeviceConfig { Transport = TransportKind.Ble, Address = "A4:C1:38:11:22:33", SegmentCount = 1, BleMode = BleStreamMode.SingleColor, TurnOnWhenSyncStarts = false };
        await using var output = new BleLightOutput(device, link, NullLog.Instance);
        output.Start();
        Assert.True(await LanTransportTests.PumpUntil(output, [new Rgb(10, 20, 30)], () => !link.Frames.IsEmpty));
        Assert.Equal(GoveeBle.ManualColor(new Rgb(10, 20, 30)), link.Frames.First());
    }

    [Theory]
    [InlineData(16)]
    [InlineData(12)]
    public async Task EncryptedLight_HandshakesThenSendsSealedFrames(int tagLength)
    {
        var link = new FakeBleLink { Encrypted = true, AcceptTagLength = tagLength };
        var device = new DeviceConfig { Transport = TransportKind.Ble, Address = "A4:C1:38:11:22:33", SegmentCount = 2, BleMode = BleStreamMode.Segments };
        await using var output = new BleLightOutput(device, link, NullLog.Instance);
        output.Start();
        Rgb[] colors = [new(1, 2, 3), new(1, 2, 3)];
        Assert.True(await LanTransportTests.PumpUntil(output, colors, () => link.Frames.Count >= 2, TimeSpan.FromSeconds(10)));
        var frames = link.Frames.ToArray();
        Assert.Equal(GoveeBle.Power(true), frames[0]);
        Assert.Equal(GoveeBle.SegmentColor(new Rgb(1, 2, 3), 0b11), frames[1]);
        Assert.EndsWith("(encrypted)", output.Status);
    }

    [Fact]
    public async Task Disconnect_TriggersReconnectAndFullResend()
    {
        var link = new FakeBleLink();
        var device = new DeviceConfig { Transport = TransportKind.Ble, Address = "A4:C1:38:11:22:33", SegmentCount = 2, TurnOnWhenSyncStarts = false };
        await using var output = new BleLightOutput(device, link, NullLog.Instance);
        output.Start();
        Rgb[] colors = [new(50, 0, 0), new(0, 50, 0)];
        Assert.True(await LanTransportTests.PumpUntil(output, colors, () => link.Frames.Count >= 2));
        link.SimulateDisconnect();
        var before = link.Frames.Count;
        Assert.True(await LanTransportTests.PumpUntil(output, colors, () => link.Connects >= 2 && link.Frames.Count >= before + 2, TimeSpan.FromSeconds(8)));
    }
}

public sealed class EngineTests : IDisposable
{
    private readonly int _replyPort = LanTransportTests.FreeUdpPort();
    private readonly FakeGoveeLanDevice _light;
    private readonly GoveeLanClient _client;

    public EngineTests()
    {
        _light = new FakeGoveeLanDevice(_replyPort);
        _client = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            CommandPort = _light.CommandPort,
            ScanPort = _light.ScanPort,
            ListenPort = _replyPort,
            UseMulticast = false,
            UseBroadcast = false,
        });
    }

    [Fact]
    public async Task ScreenHalves_ReachTheLightAsSegmentColours()
    {
        var config = new AppConfig();
        config.Capture.Backend = CaptureBackendKind.TestRainbow;
        config.Color = new ColorSettings { Saturation = 1, Gamma = 1, SmoothingMs = 0, BlackThreshold = 0 };
        config.Devices.Add(new DeviceConfig
        {
            Name = "Bar",
            Address = "127.0.0.1",
            SegmentCount = 2,
            RazerStartDelayMs = 0,
            Runs = [new SegmentRun { Start = 0, Count = 2, Edge = EdgePreset.FullScreen }],
        });

        var snapshots = 0;
        await using var engine = new SyncEngine(new SplitScreenProvider(), new LightOutputFactory(_client, null, NullLog.Instance), NullLog.Instance);
        engine.SnapshotReady += _ => Interlocked.Increment(ref snapshots);
        engine.Start(config);

        var frame = await _light.WaitForRazerFrameAsync(f => f.Length == 2 && f[0] == new Rgb(255, 0, 0) && f[1] == new Rgb(0, 0, 255), TimeSpan.FromSeconds(5));
        Assert.NotNull(frame);

        // Live layout change: reverse the run; colours swap without reconnecting.
        config.Devices[0].Runs[0].Reverse = true;
        engine.UpdateConfig(config);
        await _light.WaitForRazerFrameAsync(f => f.Length == 2 && f[0] == new Rgb(0, 0, 255) && f[1] == new Rgb(255, 0, 0), TimeSpan.FromSeconds(5));
        Assert.Equal(3, _light.RazerEnables); // switched on once (the command is sent three times) and never off
        Assert.Equal(0, _light.RazerDisables);

        // Test pattern override.
        engine.SetTestPattern(config.Devices[0].Id, TestPattern.Green);
        await _light.WaitForRazerFrameAsync(f => f.All(c => c == new Rgb(0, 255, 0)), TimeSpan.FromSeconds(5));
        Assert.True(snapshots > 0);

        await engine.StopAsync();
        Assert.True(SpinWait.SpinUntil(() => _light.RazerDisables >= 1, 2000));
    }

    [Fact]
    public async Task BluetoothDeviceWithoutPlatform_IsReportedUnavailable()
    {
        var config = new AppConfig();
        config.Devices.Add(new DeviceConfig { Transport = TransportKind.Ble, Address = "A4:C1:38:00:00:01", Runs = [new SegmentRun()] });
        await using var engine = new SyncEngine(new SplitScreenProvider(), new LightOutputFactory(_client, null, NullLog.Instance), NullLog.Instance);
        engine.Start(config);
        var output = Assert.Single(engine.Outputs);
        Assert.Equal(OutputState.Unavailable, output.State);
    }

    public void Dispose()
    {
        _client.Dispose();
        _light.Dispose();
    }

    private sealed class SplitScreenProvider : IScreenCaptureProvider
    {
        public IReadOnlyList<CaptureBackendKind> SupportedBackends { get; } = [CaptureBackendKind.TestRainbow];

        public IReadOnlyList<MonitorDescriptor> GetMonitors() => [];

        public IScreenCapture Create(CaptureSettings settings) => new Capture();

        private sealed class Capture : IScreenCapture
        {
            public string Description => "split";

            public ScreenFrame? CaptureFrame(int timeoutMs) => Frames.Split(32, 18, new Rgb(255, 0, 0), new Rgb(0, 0, 255));

            public void Dispose()
            {
            }
        }
    }
}
