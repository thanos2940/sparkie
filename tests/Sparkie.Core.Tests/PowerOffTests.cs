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
    public async Task BleLightOutput_PowerOffDeviceAsync_marks_intentional_close_before_dispose_on_success_and_failure()
    {
        var device = new DeviceConfig { Name = "Strip", Address = "A4:C1:38:11:22:33", Transport = TransportKind.Ble };

        var successLink = new RecordingPowerOffBleLink();
        await BleLightOutput.PowerOffDeviceAsync(device, successLink, NullLog.Instance, null, TestContext.Current.CancellationToken);
        Assert.True(successLink.IntentionalCloseMarked);
        Assert.True(successLink.MarkedBeforeDispose);

        var failedLink = new RecordingPowerOffBleLink { ConnectException = new IOException("Offline") };
        await Assert.ThrowsAsync<IOException>(() =>
            BleLightOutput.PowerOffDeviceAsync(device, failedLink, NullLog.Instance, null, TestContext.Current.CancellationToken));
        Assert.True(failedLink.IntentionalCloseMarked);
        Assert.True(failedLink.MarkedBeforeDispose);

        var prepareFailedLink = new RecordingPowerOffBleLink { PrepareException = new IOException("Discovery failed") };
        await Assert.ThrowsAsync<IOException>(() =>
            BleLightOutput.PowerOffDeviceAsync(device, prepareFailedLink, NullLog.Instance, null, TestContext.Current.CancellationToken));
        Assert.True(prepareFailedLink.IntentionalCloseMarked);
        Assert.True(prepareFailedLink.MarkedBeforeDispose);

        var timedOutLink = new RecordingPowerOffBleLink { ConnectException = new OperationCanceledException("Timed out") };
        await Assert.ThrowsAsync<TimeoutException>(() =>
            BleLightOutput.PowerOffDeviceAsync(device, timedOutLink, NullLog.Instance, null, TestContext.Current.CancellationToken));
        Assert.True(timedOutLink.IntentionalCloseMarked);
        Assert.True(timedOutLink.MarkedBeforeDispose);
    }

    [Fact]
    public async Task LightOutputFactory_PowerOffAsync_marks_intentional_close_and_does_not_mutate_shared_connect_history()
    {
        var currentLink = new RecordingPowerOffBleLink { ConnectException = new IOException("Offline") };
        var platform = new DelegateBluetoothPlatform((_, _) => currentLink);
        var factory = new LightOutputFactory(_client, platform, NullLog.Instance);

        var activeDevice = new DeviceConfig { Name = "Active", Address = "A4:C1:38:11:22:33", Transport = TransportKind.Ble };
        var offlineDevice = new DeviceConfig { Name = "Offline", Address = "A4:C1:38:11:22:44", Transport = TransportKind.Ble };
        await using var activeOutput = Assert.IsType<BleLightOutput>(factory.Create(activeDevice));
        Assert.False(activeOutput.ConnectHistory.LastFailed);

        // Offline power-off connect failure must mark intentional close and leave shared history clean.
        await Assert.ThrowsAsync<IOException>(() => factory.PowerOffAsync(offlineDevice, TestContext.Current.CancellationToken));
        Assert.True(currentLink.IntentionalCloseMarked);
        Assert.True(currentLink.MarkedBeforeDispose);
        Assert.False(activeOutput.ConnectHistory.LastFailed);

        // Offline power-off timeout must also mark intentional close and leave shared history clean.
        currentLink = new RecordingPowerOffBleLink { ConnectException = new OperationCanceledException("Timed out") };
        await Assert.ThrowsAsync<TimeoutException>(() => factory.PowerOffAsync(offlineDevice, TestContext.Current.CancellationToken));
        Assert.True(currentLink.IntentionalCloseMarked);
        Assert.True(currentLink.MarkedBeforeDispose);
        Assert.False(activeOutput.ConnectHistory.LastFailed);

        // A successful one-shot power-off must not clear LastFailed set by an active sync session.
        activeOutput.ConnectHistory.LastFailed = true;
        currentLink = new RecordingPowerOffBleLink();
        await factory.PowerOffAsync(offlineDevice, TestContext.Current.CancellationToken);
        Assert.True(currentLink.IntentionalCloseMarked);
        Assert.True(currentLink.MarkedBeforeDispose);
        Assert.True(activeOutput.ConnectHistory.LastFailed);

        // Idle BleLightOutput.PowerOffAsync (PowerOffIdleAsync) also preserves ConnectHistory and marks intentional close.
        currentLink = new RecordingPowerOffBleLink { ConnectException = new IOException("Offline") };
        activeOutput.ConnectHistory.LastFailed = false;
        await Assert.ThrowsAsync<IOException>(() => activeOutput.PowerOffAsync(TestContext.Current.CancellationToken));
        Assert.True(currentLink.IntentionalCloseMarked);
        Assert.True(currentLink.MarkedBeforeDispose);
        Assert.False(activeOutput.ConnectHistory.LastFailed);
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
            await engine.StopAndPowerOffAsync(TestContext.Current.CancellationToken);
        }

        Assert.True(SpinWait.SpinUntil(() => _light.TurnValues.Contains(false), 2000));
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

    private sealed class RecordingPowerOffBleLink : BleLinkStubBase
    {
        public Exception? PrepareException { get; init; }

        public Exception? ConnectException { get; init; }

        public bool IntentionalCloseMarked { get; private set; }

        public bool MarkedBeforeDispose { get; private set; }

        public override Task PrepareAsync(CancellationToken ct) =>
            PrepareException is { } ex ? Task.FromException(ex) : Task.CompletedTask;

        public override Task ConnectAsync(CancellationToken ct) =>
            ConnectException is { } ex ? Task.FromException(ex) : Task.CompletedTask;

        public override void MarkIntentionalClose() => IntentionalCloseMarked = true;

        public override ValueTask DisposeAsync()
        {
            MarkedBeforeDispose = IntentionalCloseMarked;
            return base.DisposeAsync();
        }
    }
}
