using System.Diagnostics;
using System.Net;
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

public class DatagramPacerTests
{
    [Fact]
    public async Task Sends_RunInOrderAndAtLeastTheSpacingApart()
    {
        var ct = TestContext.Current.CancellationToken;
        var pacer = new DatagramPacer(TimeSpan.FromMilliseconds(15));
        var stamps = new List<(int Index, long Time)>();
        var sends = Enumerable.Range(0, 6).Select(i => pacer.SendAsync(
            () =>
            {
                lock (stamps)
                {
                    stamps.Add((i, Stopwatch.GetTimestamp()));
                }

                return true;
            },
            ct).AsTask()).ToArray();
        await Task.WhenAll(sends);

        Assert.Equal([0, 1, 2, 3, 4, 5], stamps.Select(s => s.Index));
        for (var i = 1; i < stamps.Count; i++)
        {
            Assert.True(Stopwatch.GetElapsedTime(stamps[i - 1].Time, stamps[i].Time) >= TimeSpan.FromMilliseconds(15));
        }
    }

    [Fact]
    public async Task FirstSend_AndSendsAfterAPause_GoOutImmediately()
    {
        var ct = TestContext.Current.CancellationToken;
        var pacer = new DatagramPacer(TimeSpan.FromMilliseconds(100));
        var clock = Stopwatch.StartNew();
        await pacer.SendAsync(() => true, ct);
        Assert.True(clock.Elapsed < TimeSpan.FromMilliseconds(50), $"first send took {clock.Elapsed.TotalMilliseconds:0.0} ms");

        await Task.Delay(120, ct);
        clock.Restart();
        await pacer.SendAsync(() => true, ct);
        Assert.True(clock.Elapsed < TimeSpan.FromMilliseconds(50), $"send after pause took {clock.Elapsed.TotalMilliseconds:0.0} ms");
    }
}

public sealed class LanConnectionTests : IDisposable
{
    private readonly int _replyPort = LanTransportTests.FreeUdpPort();
    private readonly FakeGoveeLanDevice _light;
    private readonly GoveeLanClient _client;

    public LanConnectionTests()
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
    public async Task CommandsToOneLight_ArriveSpacedOut()
    {
        // Firmware drops a datagram that lands right behind another, so even a burst must arrive spaced.
        var ct = TestContext.Current.CancellationToken;
        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => _client.SendAsync(IPAddress.Loopback, GoveeLan.Turn(true), ct).AsTask()));
        Assert.True(SpinWait.SpinUntil(() => _light.Commands.Count >= 6, 2000));
        AssertSpaced(_light.CommandGaps());
    }

    [Fact]
    public async Task RazerOutput_SwitchesStreamingOnAndOffThreeTimes_WithEveryDatagramSpaced()
    {
        var device = new DeviceConfig { Address = "127.0.0.1", SegmentCount = 2, RazerStartDelayMs = 0 };
        await using var output = new LanLightOutput(device, _client, NullLog.Instance);
        output.Start();
        Rgb[] colors = [new(10, 20, 30), new(40, 50, 60)];
        Assert.True(await LanTransportTests.PumpUntil(output, colors, () => _light.RazerFrames.Count >= 5));
        Assert.Equal(3, _light.RazerEnables);

        await output.StopAsync();
        Assert.True(SpinWait.SpinUntil(() => _light.RazerDisables >= 3, 2000), $"disables: {_light.RazerDisables}");

        // Turn on, status query, three enables, frames and three disables: no two back to back.
        AssertSpaced(_light.CommandGaps());
    }

    [Fact]
    public async Task Output_FindsALightThatMovedToANewAddress()
    {
        // The light is configured at an address nothing answers on; it is really at 127.0.0.1.
        _client.ExtraScanTargets = [IPAddress.Loopback];
        var device = new DeviceConfig
        {
            Address = "127.0.0.2",
            LanDeviceId = FakeGoveeLanDevice.DefaultDeviceId,
            SegmentCount = 1,
            RazerStartDelayMs = 0,
        };
        await using var output = new LanLightOutput(device, _client, NullLog.Instance);
        var moved = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        output.AddressChanged += (_, address) => moved.TrySetResult(address);
        output.Start();

        Assert.Equal("127.0.0.1", await moved.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.True(await LanTransportTests.PumpUntil(output, [new Rgb(7, 7, 7)], () => _light.RazerFrames.Any(f => f[0] == new Rgb(7, 7, 7))));
        Assert.Equal(IPAddress.Loopback, output.CurrentAddress);
        Assert.Equal(OutputState.Running, output.State);
    }

    [Fact]
    public async Task Output_LearnsTheDeviceIdOfALightAddedByAddress()
    {
        var device = new DeviceConfig { Address = "127.0.0.1", SegmentCount = 1, RazerStartDelayMs = 0 };
        await using var output = new LanLightOutput(device, _client, NullLog.Instance);
        var seen = new TaskCompletionSource<LanDeviceInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        _client.DeviceDiscovered += info => seen.TrySetResult(info);
        output.Start();
        output.Submit([new Rgb(1, 1, 1)]);

        // The app saves the id from this event, so the light can be found again if its address changes.
        var info = await seen.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(FakeGoveeLanDevice.DefaultDeviceId, info.DeviceId);
        Assert.Contains("scan", _light.Commands);
    }

    [Fact]
    public async Task Status_ClearsOnceALightThatMissedTheFirstQueryAnswers()
    {
        // The status query at the start goes unanswered (say it was lost on a busy network); later ones are answered.
        _light.AnswerDevStatus = false;
        var device = new DeviceConfig { Address = "127.0.0.1", SegmentCount = 1, RazerStartDelayMs = 0 };
        await using var output = new LanLightOutput(device, _client, NullLog.Instance);
        output.Start();
        Rgb[] colors = [new(5, 5, 5)];

        Assert.True(await LanTransportTests.PumpUntil(output, colors, () => output.Status == "Sending (light hasn't replied)"), output.Status);
        Assert.True(await LanTransportTests.PumpUntil(output, colors, () => output.Status == "Wi-Fi segment streaming", TimeSpan.FromSeconds(8)), output.Status);

        // Once it answers, its device id is asked for too, so it can be found again if its address changes.
        Assert.True(SpinWait.SpinUntil(() => _light.Commands.Contains("scan"), 3000));
    }

    [Fact]
    public async Task RazerOutput_StreamsPromptlyWhenStatusProbeIsUnansweredAndDeviceIdIsSet()
    {
        const int startDelayMs = 100;
        _light.AnswerDevStatus = false;
        _light.AnswerStatus = false;
        var device = new DeviceConfig
        {
            Address = "127.0.0.1",
            LanDeviceId = FakeGoveeLanDevice.DefaultDeviceId,
            SegmentCount = 2,
            LanMode = LanStreamMode.Razer,
            RazerStartDelayMs = startDelayMs,
            TurnOnWhenSyncStarts = true,
        };
        await using var output = new LanLightOutput(device, _client, NullLog.Instance);
        var sw = Stopwatch.StartNew();
        output.Start();
        Rgb[] colors = [new(12, 34, 56), new(78, 90, 12)];
        Assert.True(await LanTransportTests.PumpUntil(output, colors, () => !_light.RazerFrames.IsEmpty, TimeSpan.FromSeconds(5)));
        sw.Stop();

        // Streaming must start well before the 1.5 s StartReplyTimeout (and 3.0 s RelocateTimeout).
        Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(1000), $"first frame took {sw.Elapsed.TotalMilliseconds:0} ms");
        Assert.Contains("turn", _light.Commands);
        Assert.Contains("brightness", _light.Commands);
        Assert.True(_light.RazerEnables >= 3, $"expected 3 enables, got {_light.RazerEnables}");

        var enableTimes = _light.RazerEnableTimestamps.ToArray();
        var frameTimes = _light.RazerFrameTimestamps.ToArray();
        Assert.True(frameTimes[0] > enableTimes[2], "expected first frame to arrive after all 3 enables");
        var delayAfterThirdEnable = Stopwatch.GetElapsedTime(enableTimes[2], frameTimes[0]);
        Assert.True(
            delayAfterThirdEnable >= TimeSpan.FromMilliseconds(70),
            $"expected at least ~{startDelayMs} ms delay after 3rd enable, got {delayAfterThirdEnable.TotalMilliseconds:0} ms");
        AssertSpaced(_light.CommandGaps());
    }

    [Fact]
    public async Task Locate_ReturnsNullWhenNothingAnswers()
    {
        var found = await _client.LocateAsync("11:22:33:44:55:66:77:88", TimeSpan.FromMilliseconds(400), TestContext.Current.CancellationToken);
        Assert.Null(found);
    }

    public void Dispose()
    {
        _client.Dispose();
        _light.Dispose();
    }

    internal static void AssertSpaced(IReadOnlyList<TimeSpan> gaps)
    {
        // Sent 15 ms apart; allow for the receiving thread waking late on a busy machine. Unpaced sends land within 1 ms.
        var tight = gaps.Where(g => g < TimeSpan.FromMilliseconds(5)).ToList();
        Assert.True(tight.Count == 0, $"{tight.Count} of {gaps.Count} gaps under 5 ms: " + string.Join(", ", tight.Select(g => $"{g.TotalMilliseconds:0.0} ms")));
    }
}

public class BleConnectionTests
{
    [Fact]
    public async Task Writes_AreSpacedEvenlyAtThePacketRate()
    {
        var link = new FakeBleLink();
        var device = new DeviceConfig { Transport = TransportKind.Ble, Address = "A4:C1:38:11:22:33", SegmentCount = 8, BlePacketsPerSecond = 40, MaxFps = 60 };
        await using var output = new BleLightOutput(device, link, NullLog.Instance);
        output.Start();

        // Every frame changes every segment, so there is always more to send than the budget allows.
        var frame = 0;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(1.2);
        while (DateTime.UtcNow < deadline)
        {
            frame++;
            output.Submit(Enumerable.Range(0, 8).Select(i => new Rgb((byte)(frame * 40 % 256), (byte)(i * 30), 0)).ToArray());
            await Task.Delay(15, TestContext.Current.CancellationToken);
        }

        var gaps = link.WriteGaps();
        Assert.True(gaps.Count >= 10, $"only {gaps.Count + 1} writes");
        Assert.All(gaps, gap => Assert.True(gap >= TimeSpan.FromMilliseconds(22), $"burst: {gap.TotalMilliseconds:0.0} ms between writes"));
    }

    [Fact]
    public async Task Lights_ConnectOneAtATime()
    {
        var tracker = new ConnectTracker();
        var gate = new SemaphoreSlim(1, 1);
        var links = Enumerable.Range(0, 3).Select(_ => new FakeBleLink { ConnectDelay = TimeSpan.FromMilliseconds(150), Tracker = tracker }).ToArray();
        var outputs = links.Select((link, i) => new BleLightOutput(
            new DeviceConfig { Transport = TransportKind.Ble, Address = $"A4:C1:38:00:00:0{i}", SegmentCount = 1, TurnOnWhenSyncStarts = false },
            link,
            NullLog.Instance,
            gate)).ToArray();
        try
        {
            foreach (var output in outputs)
            {
                output.Start();
            }

            Assert.True(SpinWait.SpinUntil(() => links.All(l => l.Connects == 1), 5000));
            Assert.Equal(1, tracker.MaxConcurrent);
        }
        finally
        {
            foreach (var output in outputs)
            {
                await output.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task ALightThatNeverAnswers_HoldsUpTheOthersOnlyBriefly()
    {
        var gate = new SemaphoreSlim(1, 1);
        var stuck = new FakeBleLink { ConnectDelay = TimeSpan.FromMinutes(5) };
        var healthy = new FakeBleLink();
        await using var first = new BleLightOutput(
            new DeviceConfig { Transport = TransportKind.Ble, Address = "A4:C1:38:00:00:01", TurnOnWhenSyncStarts = false }, stuck, NullLog.Instance, gate);
        await using var second = new BleLightOutput(
            new DeviceConfig { Transport = TransportKind.Ble, Address = "A4:C1:38:00:00:02", TurnOnWhenSyncStarts = false }, healthy, NullLog.Instance, gate);

        first.Start();
        Assert.True(SpinWait.SpinUntil(() => gate.CurrentCount == 0, 2000));
        second.Start();
        Assert.True(SpinWait.SpinUntil(() => second.Status.StartsWith("Waiting for another", StringComparison.Ordinal), 2000));

        // The stuck light times out and releases the gate so the healthy light connects without waiting 20 s or stampeding.
        Assert.True(SpinWait.SpinUntil(() => healthy.Connects == 1, 12_000), second.Status);
        Assert.Equal(0, stuck.Connects);
    }

    [Fact]
    public async Task RateChanges_ApplyWithoutReconnecting()
    {
        var link = new FakeBleLink();
        var device = new DeviceConfig { Transport = TransportKind.Ble, Address = "A4:C1:38:11:22:33", SegmentCount = 2, BlePacketsPerSecond = 40 };
        await using var output = new BleLightOutput(device, link, NullLog.Instance);
        output.Start();
        Assert.True(await LanTransportTests.PumpUntil(output, [new Rgb(1, 0, 0), new Rgb(0, 1, 0)], () => link.Frames.Count >= 4));

        var slower = device.Clone();
        slower.BlePacketsPerSecond = 5;
        output.UpdateSettings(slower);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        var before = link.Frames.Count;
        var colour = 0;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(1);
        while (DateTime.UtcNow < deadline)
        {
            colour = (colour + 50) % 250;
            output.Submit([new Rgb((byte)colour, 0, 0), new Rgb(0, (byte)colour, 0)]);
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        Assert.InRange(link.Frames.Count - before, 1, 8);
        Assert.Equal(1, link.Connects);
    }
}

public sealed class EngineConnectionTests : IDisposable
{
    private readonly int _replyPort = LanTransportTests.FreeUdpPort();
    private readonly FakeGoveeLanDevice _light;
    private readonly GoveeLanClient _client;

    public EngineConnectionTests()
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
    public async Task LiveSettingChanges_DoNotReconnect()
    {
        var config = Config(new DeviceConfig { Name = "Bar", Address = "127.0.0.1", SegmentCount = 2, RazerStartDelayMs = 0 });
        await using var engine = new SyncEngine(new SolidProvider(), new LightOutputFactory(_client, null, NullLog.Instance), NullLog.Instance);
        engine.Start(config);
        await _light.WaitForRazerFrameAsync(f => f.Length == 2, TimeSpan.FromSeconds(5));
        Assert.False(_light.LastGradient);

        // Gradient, rates, segment count and start options used to restart the light; now they apply in place.
        var light = config.Devices[0];
        light.RazerGradient = true;
        light.MaxFps = 20;
        light.SegmentCount = 3;
        light.Runs = [new SegmentRun { Start = 0, Count = 3, Edge = EdgePreset.FullScreen }];
        light.RazerStartDelayMs = 500;
        light.TurnOnWhenSyncStarts = false;
        engine.UpdateConfig(config);

        await _light.WaitForRazerFrameAsync(f => f.Length == 3, TimeSpan.FromSeconds(5));
        Assert.True(SpinWait.SpinUntil(() => _light.LastGradient, 2000));
        Assert.Equal(0, _light.RazerDisables);
        Assert.Equal(3, _light.RazerEnables);
    }

    [Fact]
    public async Task MovedLight_IsNotReconnectedWhenItsNewAddressIsSaved()
    {
        _client.ExtraScanTargets = [IPAddress.Loopback];
        var config = Config(new DeviceConfig
        {
            Name = "Bar",
            Address = "127.0.0.2",
            LanDeviceId = FakeGoveeLanDevice.DefaultDeviceId,
            SegmentCount = 2,
            RazerStartDelayMs = 0,
        });
        await using var engine = new SyncEngine(new SolidProvider(), new LightOutputFactory(_client, null, NullLog.Instance), NullLog.Instance);
        engine.Start(config);
        await _light.WaitForRazerFrameAsync(f => f.Length == 2, TimeSpan.FromSeconds(10));

        // The app saves the address the light answered from; the running output already uses it.
        var output = Assert.Single(engine.Outputs);
        config.Devices[0].Address = "127.0.0.1";
        engine.UpdateConfig(config);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.Same(output, Assert.Single(engine.Outputs));
        Assert.Equal(0, _light.RazerDisables);
    }

    [Fact]
    public async Task PreciseTiming_IsHeldOnlyWhileSyncing()
    {
        var timing = new CountingTiming();
        var config = Config(new DeviceConfig { Address = "127.0.0.1", SegmentCount = 1, RazerStartDelayMs = 0 });
        await using var engine = new SyncEngine(new SolidProvider(), new LightOutputFactory(_client, null, NullLog.Instance), NullLog.Instance, timing);
        Assert.Equal(0, timing.Active);

        engine.Start(config);
        Assert.Equal(1, timing.Active);

        await engine.StopAsync();
        Assert.Equal(0, timing.Active);
        Assert.Equal(1, timing.Begun);
    }

    public void Dispose()
    {
        _client.Dispose();
        _light.Dispose();
    }

    private static AppConfig Config(DeviceConfig device)
    {
        var config = new AppConfig();
        config.Capture.Backend = CaptureBackendKind.TestRainbow;
        config.Color = new ColorSettings { Saturation = 1, Gamma = 1, SmoothingMs = 0, BlackThreshold = 0 };
        if (device.Runs.Count == 0)
        {
            device.Runs = [new SegmentRun { Start = 0, Count = device.SegmentCount, Edge = EdgePreset.FullScreen }];
        }

        config.Devices.Add(device);
        return config;
    }

    private sealed class CountingTiming : IPrecisionTiming
    {
        private int _active;
        private int _begun;

        public int Active => Volatile.Read(ref _active);

        public int Begun => Volatile.Read(ref _begun);

        public IDisposable Begin()
        {
            Interlocked.Increment(ref _begun);
            Interlocked.Increment(ref _active);
            return new Period(this);
        }

        private sealed class Period(CountingTiming owner) : IDisposable
        {
            private int _disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    Interlocked.Decrement(ref owner._active);
                }
            }
        }
    }

    private sealed class SolidProvider : IScreenCaptureProvider
    {
        public IReadOnlyList<CaptureBackendKind> SupportedBackends { get; } = [CaptureBackendKind.TestRainbow];

        public IReadOnlyList<MonitorDescriptor> GetMonitors() => [];

        public IScreenCapture Create(CaptureSettings settings) => new Capture();

        private sealed class Capture : IScreenCapture
        {
            public string Description => "solid";

            public ScreenFrame? CaptureFrame(int timeoutMs) => Frames.Split(32, 18, new Rgb(200, 100, 0), new Rgb(200, 100, 0));

            public void Dispose()
            {
            }
        }
    }
}
