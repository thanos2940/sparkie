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
    public async Task LightOutputFactory_PowerOffAsync_powers_off_eight_healthy_idle_ble_lights_without_pre_gate_timeout()
    {
        var powerOffFrame = GoveeBle.Power(false);
        var clock = new SimulatedClock();
        var tracker = new ConnectTracker();
        var links = new Dictionary<string, FakeBleLink>(StringComparer.OrdinalIgnoreCase);
        var devices = new List<DeviceConfig>(8);
        for (var i = 0; i < 8; i++)
        {
            var address = $"A4:C1:38:11:22:{i:X2}";
            links[address] = new FakeBleLink
            {
                ConnectDelay = TimeSpan.FromMilliseconds(2000),
                TimeProvider = clock,
                Tracker = tracker,
            };
            devices.Add(new DeviceConfig { Name = $"Ble-{i}", Address = address, Transport = TransportKind.Ble });
        }

        var platform = new DelegateBluetoothPlatform((address, highThroughput) => links[address].Create(address, highThroughput));
        var factory = new LightOutputFactory(_client, platform, NullLog.Instance) { TimeProvider = clock };

        var tasks = devices
            .Select(device => factory.PowerOffAsync(device, TestContext.Current.CancellationToken))
            .ToArray();

        await AdvanceUntilCompletedAsync(clock, Task.WhenAll(tasks), TimeSpan.FromMilliseconds(250), maxSteps: 200);

        Assert.All(tasks, t => Assert.True(t.IsCompletedSuccessfully, $"Expected task to succeed, status={t.Status}, ex={t.Exception}"));
        Assert.Equal(1, tracker.MaxConcurrent);
        foreach (var (address, link) in links)
        {
            Assert.Contains(link.Frames, f => f.SequenceEqual(powerOffFrame));
            Assert.Equal(1, link.Connects);
            Assert.Equal(address, link.Address);
        }
    }

    [Fact]
    public async Task LightOutputFactory_PowerOffAsync_powers_off_four_healthy_ble_lights_behind_two_timed_out_lights()
    {
        var powerOffFrame = GoveeBle.Power(false);
        var clock = new SimulatedClock();
        var tracker = new ConnectTracker();
        var failingLinks = new Dictionary<string, HangingConnectBleLink>(StringComparer.OrdinalIgnoreCase);
        var healthyLinks = new Dictionary<string, FakeBleLink>(StringComparer.OrdinalIgnoreCase);
        var failingDevices = new List<DeviceConfig>(2);
        var healthyDevices = new List<DeviceConfig>(4);

        for (var i = 0; i < 2; i++)
        {
            var address = $"A4:C1:38:22:00:{i:X2}";
            failingLinks[address] = new HangingConnectBleLink(address, clock, tracker);
            failingDevices.Add(new DeviceConfig { Name = $"Offline-{i}", Address = address, Transport = TransportKind.Ble });
        }

        for (var i = 0; i < 4; i++)
        {
            var address = $"A4:C1:38:22:11:{i:X2}";
            healthyLinks[address] = new FakeBleLink
            {
                ConnectDelay = TimeSpan.FromMilliseconds(500),
                TimeProvider = clock,
                Tracker = tracker,
            };
            healthyDevices.Add(new DeviceConfig { Name = $"Healthy-{i}", Address = address, Transport = TransportKind.Ble });
        }

        var platform = new DelegateBluetoothPlatform((address, _) =>
            failingLinks.TryGetValue(address, out var failing) ? failing : healthyLinks[address]);
        var factory = new LightOutputFactory(_client, platform, NullLog.Instance) { TimeProvider = clock };

        var failingTasks = failingDevices
            .Select(device => factory.PowerOffAsync(device, TestContext.Current.CancellationToken))
            .ToArray();

        // Ensure the first failing light is holding the gate before queuing the healthy lights.
        await failingLinks[failingDevices[0].Address].ConnectEntered.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        var healthyTasks = healthyDevices
            .Select(device => factory.PowerOffAsync(device, TestContext.Current.CancellationToken))
            .ToArray();

        var allSettled = Task.WhenAll(failingTasks.Concat(healthyTasks).Select(static async t =>
        {
            try
            {
                await t;
            }
            catch
            {
                // Inspected individually below.
            }
        }));

        await AdvanceUntilCompletedAsync(clock, allSettled, TimeSpan.FromMilliseconds(500), maxSteps: 100);

        Assert.Equal(1, tracker.MaxConcurrent);
        foreach (var task in failingTasks)
        {
            Assert.True(task.IsFaulted, $"Expected failing light to fault, status={task.Status}");
            Assert.IsType<TimeoutException>(task.Exception!.InnerException);
        }

        foreach (var failingLink in failingLinks.Values)
        {
            Assert.Equal(1, failingLink.InvalidateCachedServicesCalls);
        }

        foreach (var task in healthyTasks)
        {
            Assert.True(task.IsCompletedSuccessfully, $"Expected healthy light to succeed, status={task.Status}, ex={task.Exception}");
        }

        foreach (var healthyLink in healthyLinks.Values)
        {
            Assert.Contains(healthyLink.Frames, f => f.SequenceEqual(powerOffFrame));
        }
    }

    [Theory]
    [InlineData(BleEncryptionMode.On)]
    [InlineData(BleEncryptionMode.Auto)]
    public async Task BleLightOutput_PowerOffDeviceAsync_marks_intentional_close_before_dispose_and_negotiates_encryption(BleEncryptionMode mode)
    {
        var powerOffFrame = GoveeBle.Power(false);
        var inner = new FakeBleLink { Encrypted = true };
        var events = new List<string>();
        var recordingLink = new RecordingCloseBleLink(inner, events);
        var platform = new DelegateBluetoothPlatform((address, highThroughput) =>
        {
            inner.Create(address, highThroughput);
            return recordingLink;
        });

        var device = new DeviceConfig
        {
            Name = "Encrypted Strip",
            Address = "A4:C1:38:33:44:55",
            Transport = TransportKind.Ble,
            BleEncryption = mode,
        };

        await BleLightOutput.PowerOffDeviceAsync(
            device,
            platform.Links,
            NullLog.Instance,
            new SemaphoreSlim(1, 1),
            TestContext.Current.CancellationToken);

        var markIdx = events.IndexOf("mark-intentional-close");
        var disposeIdx = events.IndexOf("dispose");
        Assert.True(markIdx >= 0, "Expected MarkIntentionalClose() to be called.");
        Assert.True(disposeIdx > markIdx, $"Expected MarkIntentionalClose() before DisposeAsync(); events: {string.Join(", ", events)}");
        Assert.NotEmpty(inner.HandshakeTagLengths);
        Assert.Contains(inner.Frames, f => f.SequenceEqual(powerOffFrame));
    }

    [Fact]
    public async Task BleLightOutput_PowerOffDeviceAsync_cancels_queued_lights_promptly_when_outer_token_cancels()
    {
        var gate = new SemaphoreSlim(1, 1);
        await gate.WaitAsync(TestContext.Current.CancellationToken);

        var links = new List<FakeBleLink>();
        var platform = new DelegateBluetoothPlatform((address, highThroughput) =>
        {
            var link = new FakeBleLink();
            link.Create(address, highThroughput);
            links.Add(link);
            return link;
        });

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var queuedTasks = Enumerable.Range(0, 3)
            .Select(i => BleLightOutput.PowerOffDeviceAsync(
                new DeviceConfig { Name = $"Queued-{i}", Address = $"A4:C1:38:44:55:{i:X2}", Transport = TransportKind.Ble },
                platform.Links,
                NullLog.Instance,
                gate,
                cts.Token))
            .ToArray();

        // Give tasks a moment to enter connectGate.WaitAsync(ct), then cancel the outer token.
        await Task.Delay(30, TestContext.Current.CancellationToken);
        cts.Cancel();

        foreach (var task in queuedTasks)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));
        }

        Assert.All(links, link => Assert.Equal(0, link.Connects));
        gate.Release();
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

    [Theory]
    [InlineData(BleEncryptionMode.Off, false)]
    [InlineData(BleEncryptionMode.Auto, true)]
    [InlineData(BleEncryptionMode.On, true)]
    public async Task BleLightOutput_PowerOffDeviceAsync_requests_one_shot_link_with_expected_notification_flag(
        BleEncryptionMode encryptionMode,
        bool expectedNeedsNotifications)
    {
        var factory = new OneShotRecordingFactory(encrypted: encryptionMode == BleEncryptionMode.On);
        var device = new DeviceConfig
        {
            Name = "Strip",
            Address = "A4:C1:38:11:22:33",
            Transport = TransportKind.Ble,
            BleEncryption = encryptionMode,
        };

        await BleLightOutput.PowerOffDeviceAsync(
            device,
            factory,
            NullLog.Instance,
            new SemaphoreSlim(1, 1),
            TestContext.Current.CancellationToken);

        Assert.Equal(0, factory.StreamingCreateCalls);
        Assert.Equal(1, factory.OneShotCreateCalls);
        Assert.Equal(expectedNeedsNotifications, factory.LastNeedsNotifications);
        Assert.Contains(factory.Link.Frames, f => f.SequenceEqual(GoveeBle.Power(false)));
    }

    private sealed class OneShotRecordingFactory(bool encrypted) : IBleLinkFactory
    {
        public FakeBleLink Link { get; } = new() { Encrypted = encrypted };

        public int StreamingCreateCalls { get; private set; }

        public int OneShotCreateCalls { get; private set; }

        public bool? LastNeedsNotifications { get; private set; }

        public IBleLink Create(string address, bool highThroughput)
        {
            StreamingCreateCalls++;
            return Link.Create(address, highThroughput);
        }

        public IBleLink CreateOneShot(string address, bool needsNotifications)
        {
            OneShotCreateCalls++;
            LastNeedsNotifications = needsNotifications;
            return Link.Create(address, highThroughput: false);
        }
    }

    private static async Task AdvanceUntilCompletedAsync(SimulatedClock clock, Task target, TimeSpan step, int maxSteps)
    {
        for (var i = 0; i < maxSteps && !target.IsCompleted; i++)
        {
            // Allow background continuations (e.g. Task.Run / gate handoff) to arm the next timer.
            for (var spin = 0; spin < 10 && !target.IsCompleted && clock.Armed == 0; spin++)
            {
                await Task.Delay(1);
            }

            if (target.IsCompleted)
            {
                break;
            }

            clock.Move(step);
            clock.FireDue();
            await Task.Delay(1);
        }

        Assert.True(target.IsCompleted, $"Target task did not complete within {maxSteps} simulated steps of {step.TotalMilliseconds:0} ms.");
        await target;
    }

    private sealed class HangingConnectBleLink : BleLinkStubBase
    {
        private readonly TimeProvider _timeProvider;
        private readonly ConnectTracker _tracker;
        private int _invalidations;

        public HangingConnectBleLink(string address, TimeProvider timeProvider, ConnectTracker tracker)
        {
            Address = address;
            _timeProvider = timeProvider;
            _tracker = tracker;
        }

        public TaskCompletionSource ConnectEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int InvalidateCachedServicesCalls => Volatile.Read(ref _invalidations);

        public override async Task ConnectAsync(CancellationToken ct)
        {
            _tracker.Enter();
            try
            {
                ConnectEntered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, _timeProvider, ct);
            }
            finally
            {
                _tracker.Exit();
            }
        }

        public override void InvalidateCachedServices() => Interlocked.Increment(ref _invalidations);
    }

    private sealed class RecordingCloseBleLink(FakeBleLink inner, List<string> events) : IBleLink
    {
        public string Address => inner.Address;

        public int MaxWriteLength => inner.MaxWriteLength;

        public event Action<byte[]>? Notification
        {
            add => inner.Notification += value;
            remove => inner.Notification -= value;
        }

        public event Action? Disconnected
        {
            add => inner.Disconnected += value;
            remove => inner.Disconnected -= value;
        }

        public Task ConnectAsync(CancellationToken ct) => inner.ConnectAsync(ct);

        public Task<byte[]?> ReadVersionAsync(CancellationToken ct) => inner.ReadVersionAsync(ct);

        public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct) => inner.WriteAsync(data, ct);

        public void MarkIntentionalClose()
        {
            events.Add("mark-intentional-close");
        }

        public ValueTask DisposeAsync()
        {
            events.Add("dispose");
            return inner.DisposeAsync();
        }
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
