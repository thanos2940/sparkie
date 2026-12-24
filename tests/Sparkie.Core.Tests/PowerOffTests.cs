using System.Net;
using System.Net.Sockets;
using Sparkie.Core.Ble;
using Sparkie.Core.Capture;
using Sparkie.Core.Color;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Engine;
using Sparkie.Core.Lan;
using Sparkie.Core.Logging;
using Sparkie.Core.Protocol;
using Sparkie.Core.Tests.Fakes;
using Xunit;

namespace Sparkie.Core.Tests;

public sealed class PowerOffTests : IDisposable
{
    private readonly int _replyPort = FreeUdpPort();
    private readonly FakeGoveeLanDevice _light;
    private readonly GoveeLanClient _client;

    public PowerOffTests()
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
    public async Task LanLightOutput_PowerOffAsync_disables_razer_then_sends_turn_off()
    {
        var device = new DeviceConfig { Address = "127.0.0.1", SegmentCount = 3, LanMode = LanStreamMode.Razer, RazerStartDelayMs = 0 };
        await using var output = new LanLightOutput(device, _client, NullLog.Instance);
        output.Start();
        Rgb[] colors = [new(255, 0, 0), new(0, 255, 0), new(0, 0, 255)];
        Assert.True(await PumpUntil(output, colors, () => _light.RazerFrames.Any(f => f.SequenceEqual(colors))));

        await output.PowerOffAsync(TestContext.Current.CancellationToken);

        Assert.True(SpinWait.SpinUntil(() => _light.TurnValues.Contains(false), 2000));
        var events = _light.CommandEvents.ToArray();
        var lastRazerDisable = Array.LastIndexOf(events, "razer:disable");
        var lastTurnOff = Array.LastIndexOf(events, "turn:0");
        Assert.True(lastRazerDisable >= 0, "Expected razer:disable before turn:0");
        Assert.True(lastTurnOff > lastRazerDisable, $"Expected turn:0 after razer:disable; events: {string.Join(", ", events)}");
    }

    [Fact]
    public async Task LanLightOutput_StopAsync_omits_turn_off()
    {
        var device = new DeviceConfig { Address = "127.0.0.1", SegmentCount = 3, LanMode = LanStreamMode.Razer, RazerStartDelayMs = 0 };
        await using var output = new LanLightOutput(device, _client, NullLog.Instance);
        output.Start();
        Rgb[] colors = [new(255, 0, 0), new(0, 255, 0), new(0, 0, 255)];
        Assert.True(await PumpUntil(output, colors, () => _light.RazerFrames.Any(f => f.SequenceEqual(colors))));

        await output.StopAsync();

        Assert.True(SpinWait.SpinUntil(() => _light.RazerDisables >= 3, 2000));
        Assert.DoesNotContain(false, _light.TurnValues);
    }

    [Fact]
    public async Task BleLightOutput_PowerOffAsync_sends_razer_disable_then_power_off_while_StopAsync_omits_power_off()
    {
        var powerOffFrame = GoveeBle.Power(false);
        var razerDisable = GoveeRazer.Disable.ToArray();

        // Active BLE RazerExperimental session -> PowerOffAsync sends GoveeRazer.Disable then GoveeBle.Power(false).
        var link = new FakeBleLink { EchoKeepAlives = true };
        var device = new DeviceConfig { Address = link.Address, Transport = TransportKind.Ble, BleMode = BleStreamMode.RazerExperimental, SegmentCount = 3 };
        await using (var output = new BleLightOutput(device, link, NullLog.Instance))
        {
            output.Start();
            output.Submit([new Rgb(255, 0, 0), new Rgb(0, 255, 0), new Rgb(0, 0, 255)]);
            Assert.True(SpinWait.SpinUntil(() => output.State == OutputState.Running && link.Frames.Count >= 3, 5000));

            await output.PowerOffAsync(TestContext.Current.CancellationToken);
        }

        var frames = link.Frames.ToArray();
        var disableIdx = Array.FindLastIndex(frames, f => f.SequenceEqual(razerDisable));
        var powerOffIdx = Array.FindLastIndex(frames, f => f.SequenceEqual(powerOffFrame));
        Assert.True(disableIdx >= 0, "Expected GoveeRazer.Disable on teardown");
        Assert.True(powerOffIdx > disableIdx, "Expected GoveeBle.Power(false) after GoveeRazer.Disable");

        // Normal StopAsync omits GoveeBle.Power(false).
        var stopLink = new FakeBleLink { EchoKeepAlives = true };
        await using (var stopOutput = new BleLightOutput(device, stopLink, NullLog.Instance))
        {
            stopOutput.Start();
            stopOutput.Submit([new Rgb(255, 0, 0), new Rgb(0, 255, 0), new Rgb(0, 0, 255)]);
            Assert.True(SpinWait.SpinUntil(() => stopOutput.State == OutputState.Running && stopLink.Frames.Count >= 3, 5000));

            await stopOutput.StopAsync();
        }

        Assert.Contains(stopLink.Frames, f => f.SequenceEqual(razerDisable));
        Assert.DoesNotContain(stopLink.Frames, f => f.SequenceEqual(powerOffFrame));
    }

    [Fact]
    public async Task BleLightOutput_PowerOffAsync_works_on_encrypted_session()
    {
        var powerOffFrame = GoveeBle.Power(false);
        var link = new FakeBleLink { Encrypted = true, EchoKeepAlives = true };
        var device = new DeviceConfig { Address = link.Address, Transport = TransportKind.Ble, BleMode = BleStreamMode.SingleColor, SegmentCount = 1 };

        await using var output = new BleLightOutput(device, link, NullLog.Instance);
        output.Start();
        output.Submit([new Rgb(100, 150, 200)]);
        Assert.True(SpinWait.SpinUntil(() => output.State == OutputState.Running && link.Frames.Count >= 2, 5000));

        await output.PowerOffAsync(TestContext.Current.CancellationToken);

        Assert.Contains(link.Frames, f => f.SequenceEqual(powerOffFrame));
    }

    [Fact]
    public async Task LightOutputFactory_PowerOffAsync_powers_off_idle_lan_and_ble_lights_using_connect_gate()
    {
        var powerOffFrame = GoveeBle.Power(false);
        var tracker = new ConnectTracker();
        var bleLink = new FakeBleLink { Encrypted = true, ConnectDelay = TimeSpan.FromMilliseconds(40), Tracker = tracker };
        var platform = new DelegateBluetoothPlatform((_, _) => bleLink);
        var factory = new LightOutputFactory(_client, platform, NullLog.Instance);

        var lanDevice = new DeviceConfig { Name = "Lan", Address = "127.0.0.1", Transport = TransportKind.Lan };
        var bleDeviceA = new DeviceConfig { Name = "BleA", Address = "A4:C1:38:11:22:33", Transport = TransportKind.Ble };
        var bleDeviceB = new DeviceConfig { Name = "BleB", Address = "A4:C1:38:11:22:44", Transport = TransportKind.Ble };

        await Task.WhenAll(
            factory.PowerOffAsync(lanDevice, TestContext.Current.CancellationToken),
            factory.PowerOffAsync(bleDeviceA, TestContext.Current.CancellationToken),
            factory.PowerOffAsync(bleDeviceB, TestContext.Current.CancellationToken));

        Assert.True(SpinWait.SpinUntil(() => _light.TurnValues.Contains(false), 2000));
        Assert.Equal(2, bleLink.Frames.Count(f => f.SequenceEqual(powerOffFrame)));
        Assert.Equal(1, tracker.MaxConcurrent);
    }

    [Fact]
    public async Task SyncEngine_StopAndPowerOffAsync_powers_off_active_outputs_while_StopAsync_does_not()
    {
        var lanDevice = new DeviceConfig { Id = "lan-1", Name = "Desk Strip", Address = "127.0.0.1", Transport = TransportKind.Lan, LanMode = LanStreamMode.Razer, RazerStartDelayMs = 0, Enabled = true };
        var config = new AppConfig { Devices = [lanDevice] };
        var factory = new LightOutputFactory(_client, null, NullLog.Instance);

        // Normal StopAsync leaves lights powered on.
        await using (var engine = new SyncEngine(new PortableCaptureProvider(), factory, NullLog.Instance))
        {
            engine.Start(config);
            Assert.True(SpinWait.SpinUntil(() => !_light.RazerFrames.IsEmpty, 5000));
            await engine.StopAsync();
        }

        Assert.DoesNotContain(false, _light.TurnValues);

        // StopAndPowerOffAsync sends turn:0 after stopping the loop.
        var framesBefore = _light.RazerFrames.Count;
        await using (var engine = new SyncEngine(new PortableCaptureProvider(), factory, NullLog.Instance))
        {
            engine.Start(config);
            Assert.True(SpinWait.SpinUntil(() => _light.RazerFrames.Count > framesBefore, 5000));
            var results = await engine.StopAndPowerOffAsync(TestContext.Current.CancellationToken);
            var result = Assert.Single(results);
            Assert.Equal("lan-1", result.DeviceId);
            Assert.True(result.Succeeded);
        }

        Assert.True(SpinWait.SpinUntil(() => _light.TurnValues.Contains(false), 2000));
    }

    [Fact]
    public async Task SyncEngine_StopAndPowerOffAsync_returns_per_device_failures_and_timeouts()
    {
        var okDevice = new DeviceConfig { Id = "ok-1", Name = "Desk Strip", Address = "127.0.0.1", Transport = TransportKind.Lan, Enabled = true };
        var failDevice = new DeviceConfig { Id = "fail-1", Name = "Wall Light", Address = "127.0.0.2", Transport = TransportKind.Lan, Enabled = true };
        var timeoutDevice = new DeviceConfig { Id = "timeout-1", Name = "Corner Lamp", Address = "A4:C1:38:00:00:01", Transport = TransportKind.Ble, Enabled = true };
        var config = new AppConfig { Devices = [okDevice, failDevice, timeoutDevice] };

        var outputs = new Dictionary<string, StubLightOutput>(StringComparer.Ordinal);
        await using var engine = new SyncEngine(
            new PortableCaptureProvider(),
            device =>
            {
                var stub = new StubLightOutput(device, ct => device.Id switch
                {
                    "fail-1" => Task.FromException(new InvalidOperationException("Socket unreachable")),
                    "timeout-1" => Task.Delay(Timeout.Infinite, ct),
                    _ => Task.CompletedTask,
                });
                outputs[device.Id] = stub;
                return stub;
            },
            NullLog.Instance)
        {
            PowerOffTimeout = TimeSpan.FromMilliseconds(80),
        };

        engine.Start(config);
        Assert.True(SpinWait.SpinUntil(() => outputs.Count == 3, 5000));

        var results = await engine.StopAndPowerOffAsync(TestContext.Current.CancellationToken);
        Assert.Equal(3, results.Count);

        var ok = Assert.Single(results, r => r.DeviceId == "ok-1");
        Assert.True(ok.Succeeded);
        Assert.False(ok.TimedOut);

        var failed = Assert.Single(results, r => r.DeviceId == "fail-1");
        Assert.False(failed.Succeeded);
        Assert.False(failed.TimedOut);
        Assert.Equal("Socket unreachable", failed.ErrorMessage);

        var timedOut = Assert.Single(results, r => r.DeviceId == "timeout-1");
        Assert.False(timedOut.Succeeded);
        Assert.True(timedOut.TimedOut);
        Assert.Equal(TransportKind.Ble, timedOut.Transport);

        Assert.All(outputs.Values, output => Assert.True(output.Disposed));
    }

    [Fact]
    public async Task SyncEngine_PowerOffDevicesAsync_returns_per_device_outcomes_without_swallowing_errors()
    {
        var activeKeep = new DeviceConfig { Id = "keep-1", Name = "Monitor", Address = "127.0.0.1", Transport = TransportKind.Lan, Enabled = true };
        var activeFail = new DeviceConfig { Id = "fail-2", Name = "Corner Lamp", Address = "A4:C1:38:00:00:02", Transport = TransportKind.Ble, Enabled = true };
        var config = new AppConfig { Devices = [activeKeep, activeFail] };

        var outputs = new Dictionary<string, StubLightOutput>(StringComparer.Ordinal);
        await using var engine = new SyncEngine(
            new PortableCaptureProvider(),
            device =>
            {
                var stub = new StubLightOutput(
                    device,
                    _ => device.Id == "fail-2"
                        ? Task.FromException(new TimeoutException("Bluetooth write timed out"))
                        : Task.CompletedTask);
                outputs[device.Id] = stub;
                return stub;
            },
            NullLog.Instance);

        engine.Start(config);
        Assert.True(SpinWait.SpinUntil(() => outputs.Count == 2, 5000));

        var updated = config.Clone();
        updated.Devices[1].Enabled = false;
        var results = await engine.PowerOffDevicesAsync(["fail-2"], updated, TestContext.Current.CancellationToken);

        var result = Assert.Single(results);
        Assert.Equal("fail-2", result.DeviceId);
        Assert.False(result.Succeeded);
        Assert.True(result.TimedOut);
        Assert.True(outputs["fail-2"].Disposed);
        Assert.False(outputs["keep-1"].Disposed);
    }

    private sealed class StubLightOutput(DeviceConfig device, Func<CancellationToken, Task> onPowerOff) : ILightOutput
    {
        public DeviceConfig Device { get; } = device;
        public OutputState State => OutputState.Running;
        public string Status => "Running";
        public double FramesPerSecond => 30;
        public double PacketsPerSecond => 30;
        public bool Disposed { get; private set; }

        public event EventHandler<string>? AddressChanged { add { } remove { } }

        public void Start()
        {
        }

        public void Submit(ReadOnlySpan<Rgb> colors, int kelvin = 0, int brightnessPercent = 0)
        {
        }

        public void UpdateSettings(DeviceConfig device)
        {
        }

        public Task StopAsync() => Task.CompletedTask;

        public Task PowerOffAsync(CancellationToken ct = default) => onPowerOff(ct);

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    public void Dispose()
    {
        _client.Dispose();
        _light.Dispose();
    }

    private static async Task<bool> PumpUntil(LanLightOutput output, Rgb[] colors, Func<bool> done, int timeoutMs = 4000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            output.Submit(colors);
            if (done())
            {
                return true;
            }

            await Task.Delay(25);
        }

        return done();
    }

    private static int FreeUdpPort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }
}
