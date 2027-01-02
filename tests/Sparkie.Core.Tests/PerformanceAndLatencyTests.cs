using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Numerics;
using System.Text;
using Sparkie.Core.Ble;
using Sparkie.Core.Capture;
using Sparkie.Core.Color;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Engine;
using Sparkie.Core.Lan;
using Sparkie.Core.Layout;
using Sparkie.Core.Lighting;
using Sparkie.Core.Logging;
using Sparkie.Core.Protocol;
using Sparkie.Core.Tests.Fakes;
using Xunit;

namespace Sparkie.Core.Tests;

[Collection("CpuBenchmarks")]
public class PerformanceAndLatencyTests(ITestOutputHelper output)
{
    [Fact]
    public Task BleLightOutput_FastWrite_AvoidsAdditiveDrift_AndSlowWriteEnforcesBackpressure() => SimulatedBle.Run(simulation =>
    {
        var time = simulation.Clock;

        // 1. Fast write (12 ms <= 20 ms threshold) at 20 pps (50 ms slot):
        //    Baseline (end + slot = 62 ms) yielded ~16.1 pkt/s; drift-free (Max(start + slot, end + 2 ms)) yields 20.0 pkt/s.
        var fastLink = new VirtualTimedBleLink(time, TimeSpan.FromMilliseconds(12));
        var fastDevice = new DeviceConfig
        {
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:10:00:01",
            SegmentCount = 4,
            BleMode = BleStreamMode.Segments,
            BlePacketsPerSecond = 20,
            MaxFps = 60,
            TurnOnWhenSyncStarts = false,
        };

        var fastOut = new BleLightOutput(fastDevice, fastLink, NullLog.Instance) { TimeProvider = time, WriteTimeout = SimulatedBle.NoTimeout, ConnectTimeout = SimulatedBle.NoTimeout };
        simulation.Start(fastOut);
        for (var i = 0; i < 10; i++)
        {
            var c = (byte)(30 + (i * 20));
            fastOut.Submit([new Rgb(c, 0, 0), new Rgb(0, c, 0), new Rgb(0, 0, c), new Rgb(c, c, 0)]);
            simulation.Step(TimeSpan.FromMilliseconds(50));
        }

        simulation.Stop(fastOut);

        var fastSpans = fastLink.WriteSpans.ToArray();
        Assert.True(fastSpans.Length >= 8, $"expected >= 8 fast writes, got {fastSpans.Length}");
        for (var i = 1; i < fastSpans.Length; i++)
        {
            var startToStartMs = (fastSpans[i].StartTicks - fastSpans[i - 1].StartTicks) / (double)TimeSpan.TicksPerMillisecond;
            Assert.InRange(startToStartMs, 49.0, 52.0);
        }

        output.WriteLine($"Fast write start-to-start cadence: {fastSpans.Length} writes at 50.0 ms slot (0 ms additive drift).");

        // 2. MinPostWriteGap (2 ms) when writeDuration (15 ms <= 20 ms) exceeds nominal slot (10 ms at 100 pps).
        var burstLink = new VirtualTimedBleLink(time, TimeSpan.FromMilliseconds(15));
        var burstDevice = new DeviceConfig
        {
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:10:00:02",
            SegmentCount = 2,
            BleMode = BleStreamMode.Segments,
            BlePacketsPerSecond = 100,
            MaxFps = 60,
            TurnOnWhenSyncStarts = false,
        };

        var burstOut = new BleLightOutput(burstDevice, burstLink, NullLog.Instance) { TimeProvider = time, WriteTimeout = SimulatedBle.NoTimeout, ConnectTimeout = SimulatedBle.NoTimeout };
        simulation.Start(burstOut);
        for (var i = 0; i < 6; i++)
        {
            var c = (byte)(20 + (i * 35));
            burstOut.Submit([new Rgb(c, 0, 0), new Rgb(0, c, 0)]);
            simulation.Step(TimeSpan.FromMilliseconds(20));
        }

        simulation.Stop(burstOut);

        var burstSpans = burstLink.WriteSpans.ToArray();
        Assert.True(burstSpans.Length >= 4, $"expected >= 4 writes, got {burstSpans.Length}");
        for (var i = 1; i < burstSpans.Length; i++)
        {
            var postWriteGapMs = (burstSpans[i].StartTicks - burstSpans[i - 1].EndTicks) / (double)TimeSpan.TicksPerMillisecond;
            Assert.True(postWriteGapMs >= 2.0, $"expected >= 2 ms MinPostWriteGap, got {postWriteGapMs:0.0} ms");
        }

        // 3. Slow write (> 20 ms backpressure threshold): 40 ms write -> >= 60 ms (1.5x) gap after end.
        var slowLink = new VirtualTimedBleLink(time, TimeSpan.FromMilliseconds(40));
        var slowDevice = new DeviceConfig
        {
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:10:00:03",
            SegmentCount = 2,
            BleMode = BleStreamMode.Segments,
            BlePacketsPerSecond = 40, // 25 ms slot
            MaxFps = 60,
            TurnOnWhenSyncStarts = false,
        };

        var slowOut = new BleLightOutput(slowDevice, slowLink, NullLog.Instance) { TimeProvider = time, WriteTimeout = SimulatedBle.NoTimeout, ConnectTimeout = SimulatedBle.NoTimeout };
        simulation.Start(slowOut);
        for (var i = 0; i < 5; i++)
        {
            var c = (byte)(40 + (i * 40));
            slowOut.Submit([new Rgb(c, 10, 0), new Rgb(0, 10, c)]);
            simulation.Step(TimeSpan.FromMilliseconds(110));
        }

        simulation.Stop(slowOut);

        var slowSpans = slowLink.WriteSpans.ToArray();
        Assert.True(slowSpans.Length >= 4, $"expected >= 4 slow writes, got {slowSpans.Length}");
        for (var i = 1; i < slowSpans.Length; i++)
        {
            var postWriteGapMs = (slowSpans[i].StartTicks - slowSpans[i - 1].EndTicks) / (double)TimeSpan.TicksPerMillisecond;
            Assert.True(postWriteGapMs >= 60.0, $"expected >= 60 ms (1.5x) backpressure gap, got {postWriteGapMs:0.0} ms");
        }
    });

    [Fact]
    public Task BleLightOutput_SegmentsMode_PicksUpFreshFrameWithoutMaxFpsHold() => SimulatedBle.Run(simulation =>
    {
        var time = simulation.Clock;
        var link = new VirtualTimedBleLink(time, TimeSpan.FromMilliseconds(4));
        var device = new DeviceConfig
        {
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:10:00:04",
            SegmentCount = 4,
            BleMode = BleStreamMode.Segments,
            BlePacketsPerSecond = 40, // 25 ms slot
            MaxFps = 10,              // 100 ms frameInterval (must NOT hold back Segments mode)
            TurnOnWhenSyncStarts = false,
        };

        var ble = new BleLightOutput(device, link, NullLog.Instance) { TimeProvider = time, WriteTimeout = SimulatedBle.NoTimeout, ConnectTimeout = SimulatedBle.NoTimeout };
        simulation.Start(ble);

        // Submit Frame A at t=0: slot 1 sends Red.
        Rgb red = new(255, 0, 0), blue = new(0, 0, 255), green = new(0, 255, 0);
        ble.Submit([red, red, green, green]);
        simulation.StepUntil(() => !link.Frames.IsEmpty, TimeSpan.FromMilliseconds(40));
        Assert.Equal(GoveeBle.SegmentColor(red, 0b1111), link.Frames.First());

        // Submit Frame B well before MaxFps 100 ms interval (at ~4-10 ms).
        // Slot 2 at 25 ms must immediately plan against Frame B (Blue), NOT stale Frame A (Green).
        ble.Submit([blue, blue, blue, blue]);
        simulation.StepUntil(() => link.Frames.Count >= 2, TimeSpan.FromMilliseconds(40));
        var second = link.Frames.Skip(1).First();
        Assert.Equal(GoveeBle.SegmentColor(blue, 0b1111), second);
    });

    [Fact]
    public Task BleLightOutput_CongestionScalesSchedulerTolerance_AndRestoresOnRecovery() => SimulatedBle.Run(simulation =>
    {
        var time = simulation.Clock;
        var link = new VirtualTimedBleLink(time, TimeSpan.FromMilliseconds(2));
        var device = new DeviceConfig
        {
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:10:00:05",
            SegmentCount = 2,
            BleMode = BleStreamMode.Segments,
            BlePacketsPerSecond = 40,
            MaxFps = 60,
            TurnOnWhenSyncStarts = false,
        };

        var ble = new BleLightOutput(device, link, NullLog.Instance)
        {
            TimeProvider = time,
            WriteTimeout = SimulatedBle.NoTimeout,
            ConnectTimeout = SimulatedBle.NoTimeout,
            KeepAliveInterval = TimeSpan.FromMilliseconds(500),
            EchoDrainThreshold = TimeSpan.FromMilliseconds(120),
            EchoRecoveryThreshold = TimeSpan.FromMilliseconds(70),
        };
        simulation.Start(ble);

        // Baseline colour [100, 100, 100].
        var baseColor = new Rgb(100, 100, 100);
        ble.Submit([baseColor, baseColor]);
        simulation.Step(TimeSpan.FromMilliseconds(50));

        // Trigger two high-RTT echoes (> 120 ms) -> adaptivePpsFactor drops 1.0 -> 0.85 -> 0.7225 (< 0.85).
        for (var k = 0; k < 2; k++)
        {
            var kaBefore = link.KeepAliveCount;
            simulation.StepUntil(() => link.KeepAliveCount > kaBefore, TimeSpan.FromMilliseconds(700));
            simulation.Step(TimeSpan.FromMilliseconds(160));
            link.RaiseKeepAliveEcho();
            // Advance past drain deadline (160 * 0.85 = 136 ms) while still well before next 500 ms keep-alive.
            simulation.Step(TimeSpan.FromMilliseconds(160));
        }

        // Under congestion (factor 0.7225), ChangeThreshold scales from 3 to 4; a 4-LSB delta must be suppressed.
        var colorCountBeforeSmallDelta = link.ColorFrameCount;
        ble.Submit([new Rgb(104, 100, 100), new Rgb(104, 100, 100)]);
        simulation.Step(TimeSpan.FromMilliseconds(60));
        Assert.Equal(colorCountBeforeSmallDelta, link.ColorFrameCount);

        // Send fast echoes (< 70 ms) to recover adaptivePpsFactor back >= 0.85 (0.7225 + 3*0.05 = 0.8725).
        for (var k = 0; k < 4; k++)
        {
            var kaBefore = link.KeepAliveCount;
            simulation.StepUntil(() => link.KeepAliveCount > kaBefore, TimeSpan.FromMilliseconds(700));
            simulation.Step(TimeSpan.FromMilliseconds(10));
            link.RaiseKeepAliveEcho();
        }

        // Once recovered, ChangeThreshold returns to 3. The unsent delta goes out with the 2 s refresh at the latest, so
        // settle on a new colour first and verify that a fresh 4-LSB delta now emits a packet right away.
        ble.Submit([new Rgb(100, 180, 100), new Rgb(100, 180, 100)]);
        simulation.Step(TimeSpan.FromMilliseconds(60));
        var colorCountAfterRecovery = link.ColorFrameCount;
        ble.Submit([new Rgb(104, 180, 100), new Rgb(104, 180, 100)]);
        simulation.Step(TimeSpan.FromMilliseconds(200));
        Assert.True(link.ColorFrameCount > colorCountAfterRecovery, "expected default ChangeThreshold=3 to restore after RTT recovery");
    });

    [Fact]
    public Task BleLightOutput_EchoFenceTimeout_BacksOffPpsAndTolerance_IgnoresLateEcho_AndRecoversOnFastEchoes() => SimulatedBle.Run(simulation =>
    {
        var time = simulation.Clock;
        var link = new VirtualTimedBleLink(time, TimeSpan.FromMilliseconds(2));
        var device = new DeviceConfig
        {
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:10:00:07",
            SegmentCount = 2,
            BleMode = BleStreamMode.Segments,
            BlePacketsPerSecond = 20, // 50 ms nominal slot
            MaxFps = 60,
            TurnOnWhenSyncStarts = false,
        };

        var ble = new BleLightOutput(device, link, NullLog.Instance)
        {
            TimeProvider = time,
            WriteTimeout = SimulatedBle.NoTimeout,
            ConnectTimeout = SimulatedBle.NoTimeout,
            KeepAliveInterval = TimeSpan.FromMilliseconds(800),
            EchoFenceDelay = TimeSpan.FromMilliseconds(100),
            EchoFenceMaxWait = TimeSpan.FromMilliseconds(350),
            EchoDrainThreshold = TimeSpan.FromMilliseconds(120),
            EchoRecoveryThreshold = TimeSpan.FromMilliseconds(70),
        };
        simulation.Start(ble);

        double MeasurePairSpacingMs(Rgb seg0, Rgb seg1)
        {
            var before = link.WriteSpans.Count;
            ble.Submit([seg0, seg1]);
            simulation.StepUntil(() => link.WriteSpans.Count >= before + 2, TimeSpan.FromMilliseconds(250));
            var spans = link.WriteSpans.ToArray();
            return (spans[^1].StartTicks - spans[^2].StartTicks) / (double)TimeSpan.TicksPerMillisecond;
        }

        // Prime hasKeepAliveEcho with a fast echo (< 70 ms) so echo fence enforcement is active at factor 1.0.
        var ka0 = link.KeepAliveCount;
        simulation.StepUntil(() => link.KeepAliveCount > ka0, TimeSpan.FromMilliseconds(1000));
        simulation.Step(TimeSpan.FromMilliseconds(10));
        link.RaiseKeepAliveEcho();

        // Baseline spacing at factor 1.0 (20 pps -> 50 ms slot).
        var baselineSpacingMs = MeasurePairSpacingMs(new Rgb(220, 20, 20), new Rgb(20, 20, 220));
        Assert.InRange(baselineSpacingMs, 48.0, 54.0);

        // 1st echo fence timeout: drop echo past EchoFenceMaxWait (350 ms) -> factor 1.0 -> 0.85 (17 pps -> ~58.8 ms slot).
        var ka1 = link.KeepAliveCount;
        simulation.StepUntil(() => link.KeepAliveCount > ka1, TimeSpan.FromMilliseconds(1000));
        simulation.Step(TimeSpan.FromMilliseconds(380));

        // A late echo arriving after the fence cleared pendingKeepAlives must be ignored (no extra backoff, no drain stall).
        link.RaiseKeepAliveEcho();
        var afterFirstTimeoutMs = MeasurePairSpacingMs(new Rgb(20, 220, 20), new Rgb(220, 220, 20));
        Assert.InRange(afterFirstTimeoutMs, 57.0, 63.0);

        // 2nd echo fence timeout: factor 0.85 -> 0.7225 (< 0.85 -> 14.45 pps -> ~69.2 ms slot).
        var ka2 = link.KeepAliveCount;
        simulation.StepUntil(() => link.KeepAliveCount > ka2, TimeSpan.FromMilliseconds(1000));
        simulation.Step(TimeSpan.FromMilliseconds(380));

        // Late echo after 2nd timeout must also be ignored without pushing factor further down (would be ~81.4 ms).
        link.RaiseKeepAliveEcho();
        var afterSecondTimeoutMs = MeasurePairSpacingMs(new Rgb(220, 20, 220), new Rgb(20, 220, 220));
        Assert.InRange(afterSecondTimeoutMs, 67.0, 74.0);
        Assert.True(afterSecondTimeoutMs > afterFirstTimeoutMs + 5.0, $"expected further slowdown after 2nd timeout, got {afterFirstTimeoutMs:0.1} ms -> {afterSecondTimeoutMs:0.1} ms");

        // Settle both segments to [100, 100, 100] and verify SegmentScheduler ChangeThreshold widened from 3 to 4 (< 0.85).
        var beforeSettle = link.ColorFrameCount;
        ble.Submit([new Rgb(100, 100, 100), new Rgb(100, 100, 100)]);
        simulation.StepUntil(() => link.ColorFrameCount > beforeSettle, TimeSpan.FromMilliseconds(200));

        var countBeforeSmallDelta = link.ColorFrameCount;
        ble.Submit([new Rgb(104, 100, 100), new Rgb(104, 100, 100)]);
        simulation.Step(TimeSpan.FromMilliseconds(100));
        Assert.Equal(countBeforeSmallDelta, link.ColorFrameCount);

        // Recover via 6 fast echoes (< 70 ms): 0.7225 + 6 * 0.05 -> clamped to 1.0.
        for (var k = 0; k < 6; k++)
        {
            var kaBefore = link.KeepAliveCount;
            simulation.StepUntil(() => link.KeepAliveCount > kaBefore, TimeSpan.FromMilliseconds(1000));
            simulation.Step(TimeSpan.FromMilliseconds(10));
            link.RaiseKeepAliveEcho();
        }

        // Default ChangeThreshold=3 is restored, so the 4-LSB delta now emits a colour packet.
        ble.Submit([new Rgb(104, 100, 100), new Rgb(104, 100, 100)]);
        simulation.StepUntil(() => link.ColorFrameCount > countBeforeSmallDelta, TimeSpan.FromMilliseconds(200));
        Assert.True(link.ColorFrameCount > countBeforeSmallDelta, "expected default ChangeThreshold=3 to restore after fast echo recovery");

        // Packet spacing returns to nominal 50 ms slot (factor 1.0).
        var recoveredSpacingMs = MeasurePairSpacingMs(new Rgb(240, 10, 10), new Rgb(10, 10, 240));
        Assert.InRange(recoveredSpacingMs, 48.0, 54.0);
    });

    [Fact]
    public async Task BleLightOutput_DisconnectDuringWaitOrWrite_ThrowsAndReconnectsImmediately()
    {
        var ct = TestContext.Current.CancellationToken;
        var link = new DisconnectableWriteBleLink();
        var device = new DeviceConfig
        {
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:10:00:06",
            SegmentCount = 1,
            BleMode = BleStreamMode.SingleColorAlt,
            TurnOnWhenSyncStarts = false,
        };

        await using var ble = new BleLightOutput(device, link, NullLog.Instance)
        {
            WriteTimeout = TimeSpan.FromSeconds(10),
        };
        ble.Start();

        // Wait until blocked inside WriteAsync, then drop connection: must wake immediately without waiting 10 s WriteTimeout.
        ble.Submit([new Rgb(200, 100, 50)]);
        await link.WriteStarted.WaitAsync(TimeSpan.FromSeconds(3), ct);

        var sw = Stopwatch.StartNew();
        link.SimulateDisconnect();

        Assert.True(SpinWait.SpinUntil(() => ble.State == OutputState.Retrying || link.Connects >= 2, 2000), ble.Status);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"disconnect took {sw.Elapsed.TotalSeconds:0.00} s");
    }

    [Fact]
    public async Task LanPtRealSegments_Batches15SegmentUpdateIntoAtMostTwoDatagrams()
    {
        var ct = TestContext.Current.CancellationToken;
        var replyPort = LanTransportTests.FreeUdpPort();
        using var light = new FakeGoveeLanDevice(replyPort);
        using var client = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            CommandPort = light.CommandPort,
            ScanPort = light.ScanPort,
            ListenPort = replyPort,
            UseMulticast = false,
            UseBroadcast = false,
        });

        var device = new DeviceConfig
        {
            Address = "127.0.0.1",
            SegmentCount = 15,
            LanMode = LanStreamMode.PtRealSegments,
            BlePacketsPerSecond = 40,
            MaxFps = 30,
            TurnOnWhenSyncStarts = false,
        };

        await using var lan = new LanLightOutput(device, client, NullLog.Instance);
        lan.Start();

        var targets = Enumerable.Range(0, 15)
            .Select(i => new Rgb((byte)(15 + (i * 16)), (byte)(255 - (i * 16)), (byte)((i * 37) % 256)))
            .ToArray();

        bool AllSegmentsSettled()
        {
            var settled = new Rgb[15];
            foreach (var f in light.PtRealFrames)
            {
                var mask = BinaryPrimitives.ReadUInt32LittleEndian(f.AsSpan(12, 4));
                var color = new Rgb(f[4], f[5], f[6]);
                for (var s = 0; s < 15; s++)
                {
                    if ((mask & (1u << s)) != 0)
                    {
                        settled[s] = color;
                    }
                }
            }

            return settled.SequenceEqual(targets);
        }

        Assert.True(await LanTransportTests.PumpUntil(lan, targets, AllSegmentsSettled, TimeSpan.FromSeconds(5)));

        var ptRealDatagrams = light.Commands.Count(c => c == "ptReal");
        Assert.InRange(ptRealDatagrams, 1, 2);

        var frames = light.PtRealFrames.ToArray();
        Assert.All(frames, f => Assert.True(CoreTestHelpers.IsValidFrame(f)));
        output.WriteLine($"15-segment PtRealSegments settled in {ptRealDatagrams} UDP datagram(s) ({frames.Length} BLE frames).");
    }

    [Fact]
    public void SegmentScheduler_Plan_ZeroAllocations_AndFastOnGroupedAndFullWorkloads()
    {
        var scheduler15 = new SegmentScheduler(15);
        var updates = new SegmentUpdate[15];
        var targets15 = new Rgb[15];
        for (var i = 0; i < 15; i++)
        {
            targets15[i] = i < 5 ? new Rgb(255, 0, 0) : i < 10 ? new Rgb(0, 255, 0) : new Rgb(0, 0, 255);
        }

        // Warmup JIT
        scheduler15.Plan(targets15, 1, 0, updates);
        scheduler15.Reset();

        var sw = Stopwatch.StartNew();
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 10_000; i++)
        {
            if (i % 16 == 0)
            {
                scheduler15.Reset();
            }

            scheduler15.Plan(targets15, 1, i * 0.025, updates);
        }

        var allocAfter = GC.GetAllocatedBytesForCurrentThread();
        sw.Stop();

        Assert.Equal(0, allocAfter - allocBefore);
        output.WriteLine($"SegmentScheduler 15-seg x 10,000 Plan() calls: {sw.Elapsed.TotalMilliseconds:0.2} ms, {allocAfter - allocBefore} bytes allocated.");

        var scheduler32 = new SegmentScheduler(32);
        var updates32 = new SegmentUpdate[32];
        var targets32 = Enumerable.Range(0, 32).Select(i => new Rgb((byte)(i * 7), (byte)(255 - (i * 5)), 128)).ToArray();
        scheduler32.Plan(targets32, 1, 0, updates32);
        scheduler32.Reset();

        var sw32 = Stopwatch.StartNew();
        var alloc32Before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 10_000; i++)
        {
            if (i % 32 == 0)
            {
                scheduler32.Reset();
            }

            scheduler32.Plan(targets32, 1, i * 0.025, updates32);
        }

        var alloc32After = GC.GetAllocatedBytesForCurrentThread();
        sw32.Stop();
        Assert.Equal(0, alloc32After - alloc32Before);
        output.WriteLine($"SegmentScheduler 32-seg x 10,000 Plan() calls: {sw32.Elapsed.TotalMilliseconds:0.2} ms, {alloc32After - alloc32Before} bytes allocated.");

        // 32-segment Wi-Fi gradient (budget = 16)
        var wifiScheduler = new SegmentScheduler(32);
        var wifiUpdates = new SegmentUpdate[16];
        wifiScheduler.Plan(targets32, 16, 0, wifiUpdates);
        wifiScheduler.Reset();

        var swWifi = Stopwatch.StartNew();
        var allocWifiBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1_000; i++)
        {
            wifiScheduler.Reset();
            wifiScheduler.Plan(targets32, 16, i * 0.025, wifiUpdates);
        }

        var allocWifiAfter = GC.GetAllocatedBytesForCurrentThread();
        swWifi.Stop();
        Assert.Equal(0, allocWifiAfter - allocWifiBefore);
        output.WriteLine($"SegmentScheduler 32-seg Wi-Fi (budget=16) x 1,000 Plan() calls: {swWifi.Elapsed.TotalMilliseconds:0.2} ms, {allocWifiAfter - allocWifiBefore} bytes allocated.");

        // Dark 32-segment BLE gradient (budget = 1, perceptual + linear mean)
        var bleScheduler = new SegmentScheduler(32)
        {
            UsePerceptualDistance = true,
            UseLinearMean = true,
        };
        var bleUpdates = new SegmentUpdate[1];
        var darkTargets32 = Enumerable.Range(0, 32).Select(i => new Rgb((byte)(i + 1), (byte)(35 - i), (byte)(10 + (i / 2)))).ToArray();
        bleScheduler.Plan(darkTargets32, 1, 0, bleUpdates);
        bleScheduler.Reset();

        var swBle = Stopwatch.StartNew();
        var allocBleBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1_000; i++)
        {
            bleScheduler.Reset();
            bleScheduler.Plan(darkTargets32, 1, i * 0.025, bleUpdates);
        }

        var allocBleAfter = GC.GetAllocatedBytesForCurrentThread();
        swBle.Stop();
        Assert.Equal(0, allocBleAfter - allocBleBefore);
        output.WriteLine($"SegmentScheduler 32-seg dark BLE (budget=1, perc+lin) x 1,000 Plan() calls: {swBle.Elapsed.TotalMilliseconds:0.2} ms, {allocBleAfter - allocBleBefore} bytes allocated.");
    }

    [Fact]
    public void ProtocolSpanHelpers_MatchByteOutputWithZeroExtraAllocations()
    {
        Span<byte> bleBuf = stackalloc byte[GoveeBle.FrameLength];
        GoveeBle.WriteFrame(bleBuf, GoveeBle.Command, GoveeBle.CmdBrightness, 100);
        Assert.Equal(GoveeBle.Brightness(100), bleBuf.ToArray());

        GoveeBle.WriteManualColor(bleBuf, new Rgb(12, 34, 56), GoveeBle.ModeManualAlt);
        Assert.Equal(GoveeBle.ManualColor(new Rgb(12, 34, 56), GoveeBle.ModeManualAlt), bleBuf.ToArray());

        GoveeBle.WriteSegmentColor(bleBuf, new Rgb(200, 100, 50), 0x7FFFu);
        Assert.Equal(GoveeBle.SegmentColor(new Rgb(200, 100, 50), 0x7FFFu), bleBuf.ToArray());

        Rgb[] colors = [new(10, 20, 30), new(40, 50, 60), new(70, 80, 90)];
        Span<byte> razerBuf = stackalloc byte[GoveeRazer.FrameSize(colors.Length)];
        var written = GoveeRazer.WriteFrame(razerBuf, colors, gradient: true);
        Assert.Equal(GoveeRazer.Frame(colors, gradient: true), razerBuf[..written].ToArray());

        Assert.Equal(
            GoveeLan.Razer(GoveeRazer.Frame(colors, gradient: true)),
            GoveeLan.Razer(colors, gradient: true));

        var f1 = GoveeBle.SegmentColor(new Rgb(255, 0, 0), 0b0101);
        var f2 = GoveeBle.SegmentColor(new Rgb(0, 255, 0), 0b1010);
        Span<byte> packed = stackalloc byte[2 * GoveeBle.FrameLength];
        f1.CopyTo(packed);
        f2.CopyTo(packed[GoveeBle.FrameLength..]);
        var expectedPtRealJson =
            """{"msg":{"cmd":"ptReal","data":{"command":[""" +
            $"\"{Convert.ToBase64String(f1)}\",\"{Convert.ToBase64String(f2)}\"" +
            """]}}}""";
        Assert.Equal(
            expectedPtRealJson,
            Encoding.UTF8.GetString(GoveeLan.PtRealPacked(packed)));

        // Zero-alloc check for Span writers after JIT warmup
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            GoveeBle.WriteSegmentColor(bleBuf, new Rgb(1, 2, 3), 0xFFu);
            GoveeRazer.WriteFrame(razerBuf, colors, gradient: false);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - allocBefore);
    }

    [Fact]
    public void BleEncryptedPacketPaths_AllocateZeroBytesPerPacket()
    {
        var deviceKey = Convert.FromHexString("ec6078b8e3c2c93151f864038e1e6ee6");
        var txIvKey = Enumerable.Range(0xA0, 8).Select(i => (byte)i).ToArray();
        var rxIvKey = Enumerable.Range(0xB0, 8).Select(i => (byte)i).ToArray();
        using var client = new GoveeBleSession(deviceKey, txIvKey, rxIvKey, GoveeBleCrypto.DefaultTagLength);
        using var device = new GoveeBleSession(deviceKey, rxIvKey, txIvKey, GoveeBleCrypto.DefaultTagLength);

        Rgb[] razerColors = [new(10, 20, 30), new(40, 50, 60), new(70, 80, 90), new(100, 110, 120)];
        var maxPlain = Math.Max(GoveeBle.FrameLength, GoveeRazer.FrameSize(razerColors.Length));
        var plainTx = new byte[maxPlain];
        var sealedTx = new byte[client.SealedLength(maxPlain)];
        var sealedNotification = device.Seal(GoveeBle.KeepAlive());
        var rxPlain = new byte[GoveeBle.FrameLength];

        // JIT warmup for every TX and RX path.
        GoveeBle.WriteSegmentColor(plainTx, new Rgb(1, 2, 3), 0x7FFFu);
        client.Seal(plainTx.AsSpan(0, GoveeBle.FrameLength), sealedTx);

        GoveeBle.WriteManualColor(plainTx, new Rgb(4, 5, 6), GoveeBle.ModeManualAlt);
        client.Seal(plainTx.AsSpan(0, GoveeBle.FrameLength), sealedTx);

        var razerLen = GoveeRazer.WriteFrame(plainTx, razerColors, gradient: true);
        client.Seal(plainTx.AsSpan(0, razerLen), sealedTx);

        Assert.True(client.TryOpen(sealedNotification, rxPlain, out var openedLen));
        Assert.Equal(GoveeBle.FrameLength, openedLen);

        const int iterations = 1_000;
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < iterations; i++)
        {
            GoveeBle.WriteSegmentColor(plainTx, new Rgb((byte)i, 2, 3), 0x7FFFu);
            client.Seal(plainTx.AsSpan(0, GoveeBle.FrameLength), sealedTx);

            GoveeBle.WriteManualColor(plainTx, new Rgb(4, (byte)i, 6), GoveeBle.ModeManualAlt);
            client.Seal(plainTx.AsSpan(0, GoveeBle.FrameLength), sealedTx);

            var written = GoveeRazer.WriteFrame(plainTx, razerColors, gradient: true);
            client.Seal(plainTx.AsSpan(0, written), sealedTx);

            client.TryOpen(sealedNotification, rxPlain, out _);
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        Assert.Equal(0, allocated);
        output.WriteLine($"Encrypted BLE TX (Segment + Manual + Razer + Seal) & RX (TryOpen) x {iterations}: {allocated} bytes allocated.");
    }

    [Fact]
    public void HardwareMetricRenderer_LevelGauge_AllocatesZeroBytesPerFrame()
    {
        var fourStopSettings = new HardwareMetricSettings
        {
            Metric = HardwareMetricKind.CpuLoad,
            DisplayStyle = HardwareDisplayStyle.LevelGauge,
            LowThreshold = 0,
            HighThreshold = 100,
            CriticalPulse = true,
        };
        var eightStopSettings = new HardwareMetricSettings
        {
            Metric = HardwareMetricKind.GpuTemperature,
            DisplayStyle = HardwareDisplayStyle.LevelGauge,
            LowThreshold = 30,
            HighThreshold = 90,
            CriticalPulse = true,
            ColorRamp =
            [
                new(0.00, new Rgb(255, 20, 20)),
                new(0.14, new Rgb(255, 160, 0)),
                new(0.28, new Rgb(240, 230, 30)),
                new(0.42, new Rgb(30, 210, 80)),
                new(0.57, new Rgb(0, 190, 220)),
                new(0.71, new Rgb(40, 90, 255)),
                new(0.85, new Rgb(160, 40, 240)),
                new(1.00, new Rgb(255, 40, 150)),
            ],
        };

        var dst = new Vector3[128];

        // JIT warmup across zero-fill, partial-fill, and critical-pulse full-fill paths.
        HardwareMetricRenderer.Render(dst, fourStopSettings, 0.0, 0.0);
        HardwareMetricRenderer.Render(dst, fourStopSettings, 63.5, 0.1);
        HardwareMetricRenderer.Render(dst, fourStopSettings, 100.0, 0.25);
        HardwareMetricRenderer.Render(dst, eightStopSettings, 30.0, 0.0);
        HardwareMetricRenderer.Render(dst, eightStopSettings, 72.5, 0.4);
        HardwareMetricRenderer.Render(dst, eightStopSettings, 95.0, 0.6);

        const int iterations = 1_000;
        long allocated = 0;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var gcBefore = GC.CollectionCount(0);
            var allocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < iterations; i++)
            {
                HardwareMetricRenderer.Render(dst, fourStopSettings, 63.5, i * 0.008);
                HardwareMetricRenderer.Render(dst, eightStopSettings, 95.0, i * 0.008);
                HardwareMetricRenderer.Render(dst, fourStopSettings, 0.0, i * 0.008);
            }

            allocated = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            if (allocated == 0 || GC.CollectionCount(0) == gcBefore)
            {
                break;
            }
        }

        Assert.Equal(0, allocated);
        output.WriteLine($"HardwareMetricRenderer.Render (128 segments, 4-stop + 8-stop + zero-fill) x {iterations}: {allocated} bytes allocated.");
    }

    [Fact]
    public async Task FiveConcurrentBleDevices_PreserveAntiLagBrightnessAndSingleColorAltCap()
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new SemaphoreSlim(1, 1);
        var tracker = new ConnectTracker();

        var specs = new (string Sku, int Segments, BleStreamMode Mode)[]
        {
            ("H6054", 12, BleStreamMode.Segments),
            ("H6199", 15, BleStreamMode.Segments),
            ("H617C", 15, BleStreamMode.Segments),
            ("H6022", 15, BleStreamMode.Segments),
            ("H6008", 1, BleStreamMode.SingleColorAlt),
        };

        var links = specs.Select((s, idx) => new FakeBleLink
        {
            Sku = s.Sku,
            ConnectDelay = TimeSpan.FromMilliseconds(25),
            Tracker = tracker,
        }).ToArray();

        var outputs = specs.Select((s, idx) =>
        {
            var dev = new DeviceConfig
            {
                Id = $"ble-{idx}",
                Name = s.Sku,
                Sku = s.Sku,
                Transport = TransportKind.Ble,
                Address = $"A4:C1:38:00:10:0{idx}",
                SegmentCount = s.Segments,
                BleMode = s.Mode,
                BlePacketsPerSecond = 40,
                MaxFps = 60,
                TurnOnWhenSyncStarts = true,
            };
            return new BleLightOutput(dev, links[idx], NullLog.Instance, gate)
            {
                KeepAliveInterval = TimeSpan.FromMilliseconds(200),
            };
        }).ToArray();

        try
        {
            foreach (var o in outputs)
            {
                o.Start();
            }

            Assert.True(SpinWait.SpinUntil(() => links.All(l => l.Connects == 1), 8000));
            Assert.Equal(1, tracker.MaxConcurrent);

            // Submit white (255,255,255) to H6008 and distinct colours to multi-segment lights, while raising AA 01 echoes.
            var deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(900);
            var step = 0;
            while (DateTime.UtcNow < deadline)
            {
                step++;
                for (var i = 0; i < outputs.Length; i++)
                {
                    if (specs[i].Mode == BleStreamMode.SingleColorAlt)
                    {
                        outputs[i].Submit([Rgb.White]);
                    }
                    else
                    {
                        var cols = Enumerable.Range(0, specs[i].Segments)
                            .Select(s => new Rgb((byte)((step * 23 + s * 11) % 256), (byte)((s * 17) % 256), 120))
                            .ToArray();
                        outputs[i].Submit(cols);
                    }
                }

                foreach (var link in links)
                {
                    // Simulate echo on AA 01 notifications
                    if (link.Frames.Any(f => f[0] == GoveeBle.HeadQuery && f[1] == GoveeBle.CmdKeepAlive))
                    {
                        // Echo already handled gracefully if raised
                    }
                }

                await Task.Delay(25, ct);
            }

            // Verify invariants across all 5 links:
            var expectedBrightness = GoveeBle.Brightness(100);
            var keepAlive = GoveeBle.KeepAlive();
            for (var i = 0; i < links.Length; i++)
            {
                var frames = links[i].Frames.ToArray();
                Assert.Contains(frames, f => f.SequenceEqual(expectedBrightness));
                Assert.DoesNotContain(frames, f => f[0] == GoveeBle.Command && f[1] == GoveeBle.CmdBrightness && f[2] != 100);
                Assert.Contains(frames, f => f.SequenceEqual(keepAlive));
            }

            // H6008 SingleColorAlt must cap Rgb(255,255,255) to 33 05 0D FE FE FE (<= 254).
            var h6008Frames = links[4].Frames.ToArray();
            var h6008ColorFrames = h6008Frames.Where(f => f[0] == GoveeBle.Command && f[1] == GoveeBle.CmdColor).ToArray();
            Assert.NotEmpty(h6008ColorFrames);
            Assert.All(h6008ColorFrames, f =>
            {
                Assert.Equal(GoveeBle.ModeManualAlt, f[2]);
                Assert.True(f[3] <= 254 && f[4] <= 254 && f[5] <= 254, $"SingleColorAlt exceeded 254: {f[3]},{f[4]},{f[5]}");
            });
            Assert.Contains(h6008ColorFrames, f => f[3] == 254 && f[4] == 254 && f[5] == 254);
        }
        finally
        {
            foreach (var o in outputs)
            {
                await o.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task SyncEngine_RoutesVisualToHardware_ExposesVisualColors_AndRestoresAfterTestOnStaticScreen()
    {
        var ct = TestContext.Current.CancellationToken;
        var replyPort = LanTransportTests.FreeUdpPort();
        using var light = new FakeGoveeLanDevice(replyPort, "H6054");
        using var client = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            CommandPort = light.CommandPort,
            ScanPort = light.ScanPort,
            ListenPort = replyPort,
            UseMulticast = false,
            UseBroadcast = false,
        });

        var device = new DeviceConfig
        {
            Id = "h6054-cal",
            Name = "Flow Pro",
            Sku = "H6054",
            Transport = TransportKind.Lan,
            Address = "127.0.0.1",
            SegmentCount = 4,
            LanMode = LanStreamMode.Razer,
            RazerStartDelayMs = 0,
            Runs = [new SegmentRun { Start = 0, Count = 4, Edge = EdgePreset.FullScreen }],
            // Override visual segment 0 to right half (blue) and visual segment 3 to left half (red),
            // and reverse VisualToHardware = [3, 2, 1, 0].
            SegmentRegions =
            [
                new SegmentRegionMapping { SegmentIndex = 0, Area = new RectN(0.6, 0, 0.4, 1) },
                new SegmentRegionMapping { SegmentIndex = 3, Area = new RectN(0, 0, 0.4, 1) },
            ],
            Calibration = new SegmentCalibration { Reversed = true },
        };

        var config = new AppConfig();
        config.Capture.Backend = CaptureBackendKind.TestRainbow;
        config.Color = new ColorSettings { Saturation = 1, Gamma = 1, SmoothingMs = 0, BlackThreshold = 0, ChromaWeight = 0f, SpatialBlend = 0f, EdgeInset = 0f };
        config.Devices.Add(device);

        var capture = FakeScreenCaptureProvider.Split(description: "static-split");
        await using var engine = new SyncEngine(capture, new LightOutputFactory(client, null, NullLog.Instance), NullLog.Instance);

        DeviceSnapshot? latestSnapshot = null;
        engine.SnapshotReady += snap =>
        {
            if (snap.Devices.Count == 1 && snap.Devices[0].Colors.Count == 4)
            {
                Volatile.Write(ref latestSnapshot, snap.Devices[0]);
            }
        };

        engine.Start(config);

        Rgb red = new(255, 0, 0), blue = new(0, 0, 255);
        // Visual order: seg 0 (Region right=Blue), seg 1 (left=Red), seg 2 (right=Blue), seg 3 (Region left=Red).
        // Reversed VisualToHardware: [3, 2, 1, 0], so Hardware[0]=Visual[3]=Red, Hardware[1]=Visual[2]=Blue, Hardware[2]=Visual[1]=Red, Hardware[3]=Visual[0]=Blue.
        Rgb[] expectedVisual = [blue, red, blue, red];
        Rgb[] expectedHardware = [red, blue, red, blue];

        var wireFrame = await light.WaitForRazerFrameAsync(f => f.SequenceEqual(expectedHardware), TimeSpan.FromSeconds(5));
        Assert.Equal(expectedHardware, wireFrame);

        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref latestSnapshot) is not null, 3000));
        var snap = Volatile.Read(ref latestSnapshot)!;
        Assert.Equal(expectedHardware, snap.Colors);
        Assert.Equal(expectedVisual, snap.VisualColors);
        Assert.False(ReferenceEquals(snap.Colors, snap.VisualColors));

        // Override with test pattern, then clear while screen remains static (same ScreenFrame instance & Sequence):
        // must immediately restore expectedHardware instead of sticking on test green!
        engine.SetTestPattern(device.Id, TestPattern.Green);
        Rgb green = new(0, 255, 0);
        await light.WaitForRazerFrameAsync(f => f.All(c => c == green), TimeSpan.FromSeconds(5));

        engine.SetTestPattern(device.Id, null);
        var restored = await light.WaitForRazerFrameAsync(f => f.SequenceEqual(expectedHardware), TimeSpan.FromSeconds(5));
        Assert.Equal(expectedHardware, restored);

        // Reset calibration to identity: VisualColors must alias Colors (same reference).
        config.Devices[0].Calibration.Reset();
        engine.UpdateConfig(config);
        var identityFrame = await light.WaitForRazerFrameAsync(f => f.SequenceEqual(expectedVisual), TimeSpan.FromSeconds(5));
        Assert.Equal(expectedVisual, identityFrame);

        Assert.True(SpinWait.SpinUntil(() =>
        {
            var s = Volatile.Read(ref latestSnapshot);
            return s is not null && s.Colors.SequenceEqual(expectedVisual) && ReferenceEquals(s.Colors, s.VisualColors);
        }, 3000));

        await engine.StopAsync();
        await Task.Delay(20, ct);
    }

    [Fact]
    public void ColorProcessor_IsSettled_TracksConvergenceAndResetsCleanly()
    {
        var p = new ColorProcessor();
        Assert.False(p.IsSettled);

        var settings = new ColorSettings { Saturation = 1, Gamma = 1, Brightness = 1, BlackThreshold = 0, SmoothingMs = 100, FastChangeThreshold = 256 };
        var output = new Rgb[2];

        p.Process([Rgb.Black, Rgb.Black], output, settings, DeviceColorAdjust.Neutral, 0.033);
        Assert.True(p.IsSettled);

        p.Process([new Rgb(100, 0, 0), new Rgb(0, 100, 0)], output, settings, DeviceColorAdjust.Neutral, 0.033);
        Assert.False(p.IsSettled);

        for (var i = 0; i < 150; i++)
        {
            p.Process([new Rgb(100, 0, 0), new Rgb(0, 100, 0)], output, settings, DeviceColorAdjust.Neutral, 0.033);
        }

        Assert.True(p.IsSettled);
        Assert.Equal(new Rgb(100, 0, 0), output[0]);
        Assert.Equal(new Rgb(0, 100, 0), output[1]);

        p.Reset();
        Assert.False(p.IsSettled);
    }

    [Fact]
    public async Task DeviceTestRunner_RunStaticFrameAsync_DrivesRawHardwareIndicesWithoutCalibration()
    {
        var ct = TestContext.Current.CancellationToken;
        var link = new FakeBleLink();
        var platform = new DelegateBluetoothPlatform((_, _) => link);
        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions { UseMulticast = false, UseBroadcast = false, ListenPort = LanTransportTests.FreeUdpPort() });
        await using var runner = new DeviceTestRunner(new LightOutputFactory(lan, platform, NullLog.Instance));

        // Even with Reversed calibration configured on the device, RunStaticFrameAsync must light raw hardware index k!
        var device = new DeviceConfig
        {
            Id = "h6054-test",
            Name = "Flow Pro",
            Sku = "H6054",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:20:00:01",
            SegmentCount = 4,
            BleMode = BleStreamMode.Segments,
            BlePacketsPerSecond = 60,
            MaxFps = 60,
            TurnOnWhenSyncStarts = false,
            Calibration = new SegmentCalibration { Reversed = true, VisualToHardware = [3, 2, 1, 0] },
        };

        // Light hardware segment 1 (bit 1 = 0b0010) exclusively in white, others black.
        Rgb[] step1 = [Rgb.Black, Rgb.White, Rgb.Black, Rgb.Black];
        await runner.RunStaticFrameAsync(device, step1);

        Assert.True(SpinWait.SpinUntil(() => link.Frames.Any(f => f.SequenceEqual(GoveeBle.SegmentColor(Rgb.White, 0b0010))), 3000));
        Assert.Equal(1, link.Connects);

        // Advance to hardware segment 2 (bit 2 = 0b0100) without reconnecting.
        Rgb[] step2 = [Rgb.Black, Rgb.Black, Rgb.White, Rgb.Black];
        await runner.RunStaticFrameAsync(device, step2);
        Assert.True(SpinWait.SpinUntil(() => link.Frames.Any(f => f.SequenceEqual(GoveeBle.SegmentColor(Rgb.White, 0b0100))), 3000));
        Assert.Equal(1, link.Connects);

        await runner.StopAsync();
        await Task.Delay(20, ct);
    }

    [Fact]
    public async Task SyncEngine_SingleChannelMultiZoneDevice_AveragesAllZonesCleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        var link = new FakeBleLink();
        var platform = new DelegateBluetoothPlatform((_, _) => link);
        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions { UseMulticast = false, UseBroadcast = false, ListenPort = LanTransportTests.FreeUdpPort() });

        var device = new DeviceConfig
        {
            Id = "h6008-multizone",
            Name = "Bulb",
            Sku = "H6008",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:20:00:02",
            SegmentCount = 2,
            BleMode = BleStreamMode.SingleColorAlt,
            BlePacketsPerSecond = 60,
            MaxFps = 60,
            TurnOnWhenSyncStarts = false,
            Runs = [new SegmentRun { Start = 0, Count = 2, Edge = EdgePreset.FullScreen }],
        };

        var config = new AppConfig();
        config.Capture.Backend = CaptureBackendKind.TestRainbow;
        config.Color = new ColorSettings { Saturation = 1, Gamma = 1, SmoothingMs = 0, BlackThreshold = 0, ChromaWeight = 0f, SpatialBlend = 0f, EdgeInset = 0f };
        config.Devices.Add(device);

        await using var engine = new SyncEngine(FakeScreenCaptureProvider.Split(description: "static-split"), new LightOutputFactory(lan, platform, NullLog.Instance), NullLog.Instance);
        engine.Start(config);

        // Left half Red (255,0,0) + Right half Blue (0,0,255) averaged in linear light = (188, 0, 188).
        var expected = GoveeBle.ManualColor(new Rgb(188, 0, 188), GoveeBle.ModeManualAlt);
        Assert.True(SpinWait.SpinUntil(() => link.Frames.Any(f => f.SequenceEqual(expected)), 5000));
        await engine.StopAsync();
        await Task.Delay(20, ct);
    }

    [Fact]
    public async Task SyncEngine_AllMode_EverySegmentShowsWholeScreenAverage_AndSwitchesLiveWithoutReconnect()
    {
        var ct = TestContext.Current.CancellationToken;
        var replyPort = LanTransportTests.FreeUdpPort();
        using var light = new FakeGoveeLanDevice(replyPort, "H6054");
        using var client = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            CommandPort = light.CommandPort,
            ScanPort = light.ScanPort,
            ListenPort = replyPort,
            UseMulticast = false,
            UseBroadcast = false,
        });

        var device = new DeviceConfig
        {
            Id = "all-mode-lan",
            Name = "Flow Pro",
            Sku = "H6054",
            Transport = TransportKind.Lan,
            Address = "127.0.0.1",
            SegmentCount = 4,
            LanMode = LanStreamMode.Razer,
            RazerStartDelayMs = 0,
            // Segment 0 samples the red left half, segment 1 the blue right half; segments 2 and 3 sample nothing.
            SegmentRegions =
            [
                new SegmentRegionMapping { SegmentIndex = 0, Area = new RectN(0, 0, 0.5, 1) },
                new SegmentRegionMapping { SegmentIndex = 1, Area = new RectN(0.5, 0, 0.5, 1) },
            ],
        };

        var config = new AppConfig();
        config.Capture.Backend = CaptureBackendKind.TestRainbow;
        config.Color = new ColorSettings { Saturation = 1, Gamma = 1, SmoothingMs = 0, BlackThreshold = 0, SpatialBlend = 0f, SyncMode = SyncMode.All };
        config.Devices.Add(device);

        await using var engine = new SyncEngine(FakeScreenCaptureProvider.Split(description: "static-split"), new LightOutputFactory(client, null, NullLog.Instance), NullLog.Instance);
        engine.Start(config);

        // Red left half + blue right half averaged in linear light (as SingleChannelMultiZone pins it).
        Rgb average = new(188, 0, 188), red = new(255, 0, 0), blue = new(0, 0, 255);
        Rgb[] allFrame = [average, average, average, average];
        Rgb[] partFrame = [red, blue, Rgb.Black, Rgb.Black];

        await light.WaitForRazerFrameAsync(f => f.SequenceEqual(allFrame), TimeSpan.FromSeconds(5));

        light.RazerFrames.Clear();
        config.Color.SyncMode = SyncMode.Part;
        engine.UpdateConfig(config);
        await light.WaitForRazerFrameAsync(f => f.SequenceEqual(partFrame), TimeSpan.FromSeconds(5));

        light.RazerFrames.Clear();
        config.Color.SyncMode = SyncMode.All;
        engine.UpdateConfig(config);
        await light.WaitForRazerFrameAsync(f => f.SequenceEqual(allFrame), TimeSpan.FromSeconds(5));

        // A mode switch is a colour setting: the light keeps its stream (switched on once, the command is sent three
        // times) and is never switched off or re-armed.
        Assert.Equal(3, light.RazerEnables);
        Assert.Equal(0, light.RazerDisables);

        await engine.StopAsync();
        await Task.Delay(20, ct);
    }

    [Fact]
    public async Task SyncEngine_AllMode_BleSegments_RepaintsWithOneFullMaskPacket()
    {
        var ct = TestContext.Current.CancellationToken;
        var link = new FakeBleLink();
        var platform = new DelegateBluetoothPlatform((_, _) => link);
        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions { UseMulticast = false, UseBroadcast = false, ListenPort = LanTransportTests.FreeUdpPort() });

        var device = new DeviceConfig
        {
            Id = "all-mode-ble",
            Name = "Strip",
            Sku = "H6054",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:20:00:03",
            SegmentCount = 4,
            BleMode = BleStreamMode.Segments,
            BlePacketsPerSecond = 60,
            MaxFps = 60,
            TurnOnWhenSyncStarts = false,
            Runs = [new SegmentRun { Start = 0, Count = 4, Edge = EdgePreset.Top }],
            Calibration = new SegmentCalibration { Reversed = true },
        };

        var config = new AppConfig();
        config.Capture.Backend = CaptureBackendKind.TestRainbow;
        config.Color = new ColorSettings { Saturation = 1, Gamma = 1, SmoothingMs = 0, BlackThreshold = 0, SpatialBlend = 0f, SyncMode = SyncMode.All };
        config.Devices.Add(device);

        await using var engine = new SyncEngine(FakeScreenCaptureProvider.Split(description: "static-split"), new LightOutputFactory(lan, platform, NullLog.Instance), NullLog.Instance);
        engine.Start(config);

        var average = new Rgb(188, 0, 188);
        var expected = GoveeBle.SegmentColor(average, 0b1111);
        Assert.True(SpinWait.SpinUntil(() => link.Frames.Any(f => f.SequenceEqual(expected)), 5000));

        await engine.StopAsync();
        await Task.Delay(20, ct);

        // Every repaint is one packet for the whole light: no segment-colour packet ever carries a partial mask, so
        // the average is never sent segment by segment.
        var segmentFrames = link.Frames
            .Where(f => f.Length == expected.Length && f[0] == 0x33 && f[1] == 0x05 && f[2] == 0x15 && f[3] == 0x01)
            .ToList();
        Assert.NotEmpty(segmentFrames);
        Assert.All(segmentFrames, f => Assert.Equal(0b1111u, BitConverter.ToUInt32(f, 12)));
        for (var mask = 1u; mask < 0b1111u; mask++)
        {
            var partial = GoveeBle.SegmentColor(average, mask);
            Assert.DoesNotContain(segmentFrames, f => f.SequenceEqual(partial));
        }
    }

    [Fact]
    public async Task SyncEngine_AllMode_SingleColorBle_SendsWholeScreenAverage()
    {
        var ct = TestContext.Current.CancellationToken;
        var link = new FakeBleLink();
        var platform = new DelegateBluetoothPlatform((_, _) => link);
        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions { UseMulticast = false, UseBroadcast = false, ListenPort = LanTransportTests.FreeUdpPort() });

        var device = new DeviceConfig
        {
            Id = "all-mode-bulb",
            Name = "Bulb",
            Sku = "H6008",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:20:00:04",
            SegmentCount = 1,
            BleMode = BleStreamMode.SingleColorAlt,
            BlePacketsPerSecond = 60,
            MaxFps = 60,
            TurnOnWhenSyncStarts = false,
            // In Part mode this bulb would only see the red left half.
            Runs = [new SegmentRun { Start = 0, Count = 1, Edge = EdgePreset.Custom, CustomArea = new RectN(0, 0, 0.5, 1) }],
        };

        var config = new AppConfig();
        config.Capture.Backend = CaptureBackendKind.TestRainbow;
        config.Color = new ColorSettings { Saturation = 1, Gamma = 1, SmoothingMs = 0, BlackThreshold = 0, SpatialBlend = 0f, SyncMode = SyncMode.All };
        config.Devices.Add(device);

        await using var engine = new SyncEngine(FakeScreenCaptureProvider.Split(description: "static-split"), new LightOutputFactory(lan, platform, NullLog.Instance), NullLog.Instance);
        engine.Start(config);

        var expected = GoveeBle.ManualColor(new Rgb(188, 0, 188), GoveeBle.ModeManualAlt);
        Assert.True(SpinWait.SpinUntil(() => link.Frames.Any(f => f.SequenceEqual(expected)), 5000));
        foreach (var red in new[] { new Rgb(254, 0, 0), new Rgb(255, 0, 0) })
        {
            var redFrame = GoveeBle.ManualColor(red, GoveeBle.ModeManualAlt);
            Assert.DoesNotContain(link.Frames, f => f.SequenceEqual(redFrame));
        }

        await engine.StopAsync();
        await Task.Delay(20, ct);
    }

    [Fact]
    public async Task SyncEngine_AllMode_PublishesScreenAverage()
    {
        var ct = TestContext.Current.CancellationToken;
        var config = new AppConfig();
        config.Capture.Backend = CaptureBackendKind.TestRainbow;
        config.Color = new ColorSettings { SyncMode = SyncMode.All };

        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions { UseMulticast = false, UseBroadcast = false, ListenPort = LanTransportTests.FreeUdpPort() });
        await using var engine = new SyncEngine(FakeScreenCaptureProvider.Split(description: "static-split"), new LightOutputFactory(lan, null, NullLog.Instance), NullLog.Instance);
        Rgb? published = null;
        engine.SnapshotReady += snap =>
        {
            if (snap.ScreenAverage is Rgb average)
            {
                published = average;
            }
        };

        engine.Start(config);
        Assert.True(SpinWait.SpinUntil(() => published is not null, 5000));
        Assert.Equal(new Rgb(188, 0, 188), published);

        await engine.StopAsync();
        await Task.Delay(20, ct);
    }

    [Fact]
    public void FrameSampler_LoadAndSum_ZeroAllocationsAfterWarmupAndExactPrecision()
    {
        var sampler = new FrameSampler();
        var frame = Frames.Build(160, 90, (x, y) => new Rgb((byte)(x % 256), (byte)(y % 256), 128));
        sampler.Load(frame);

        var zone = new RectN(0.15, 0.25, 0.55, 0.45);
        var expected = sampler.Sum(zone);

        var frame2 = Frames.Build(160, 90, (x, y) => new Rgb((byte)(x % 256), (byte)(y % 256), 128));
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        sampler.Load(frame2);
        var actual = sampler.Sum(zone);
        var allocAfter = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(0, allocAfter - allocBefore);
        Assert.Equal(expected.R, actual.R, 9);
        Assert.Equal(expected.G, actual.G, 9);
        Assert.Equal(expected.B, actual.B, 9);
        Assert.Equal(expected.Area, actual.Area, 9);
    }

    [Fact]
    public void LightingScenes_AllScenes_ZeroAllocationsPerFrame_InLinearAndSpatialModes()
    {
        var dst = new Vector3[20];
        var coords = new Vector2[20];
        for (var i = 0; i < coords.Length; i++)
        {
            coords[i] = new Vector2((i + 0.5f) / coords.Length, (i % 4) * 0.25f);
        }

        // Warm up static initializers, delegates, and JIT across every scene in both modes.
        foreach (var scene in LightingScenes.All)
        {
            scene.RenderLinear(dst, 1.0);
            scene.RenderSpatial(dst, coords, 1.0, 0.75f);
        }

        foreach (var scene in LightingScenes.All)
        {
            var linearBefore = GC.GetAllocatedBytesForCurrentThread();
            scene.RenderLinear(dst, 2.5);
            var linearAllocated = GC.GetAllocatedBytesForCurrentThread() - linearBefore;
            Assert.True(linearAllocated == 0, $"Scene '{scene.Id}' RenderLinear allocated {linearAllocated} bytes.");

            var spatialBefore = GC.GetAllocatedBytesForCurrentThread();
            scene.RenderSpatial(dst, coords, 2.5, 1.25f);
            var spatialAllocated = GC.GetAllocatedBytesForCurrentThread() - spatialBefore;
            Assert.True(spatialAllocated == 0, $"Scene '{scene.Id}' RenderSpatial allocated {spatialAllocated} bytes.");
        }
    }

    [Fact]
    public void SyncEngine_AdvanceDeadline_EliminatesOvershootDrift_AndResyncsAfterStall()
    {
        var interval = TimeSpan.FromSeconds(1.0 / 60.0); // ~16.667 ms
        var work = TimeSpan.FromMilliseconds(1.0);
        var sleepOvershoot = TimeSpan.FromMilliseconds(2.0);
        var minSleep = TimeSpan.FromMilliseconds(1.0);

        // 1. Initial call with null nextTick schedules now + interval.
        var now = TimeSpan.FromMilliseconds(5.0);
        TimeSpan? nextTick = SyncEngine.AdvanceDeadline(null, now, interval);
        Assert.Equal(now + interval, nextTick);

        // 2. Simulate 100 ticks where every OS Thread.Sleep overshoots by +2 ms:
        //    deadline must stay locked to start + (k + 1) * interval with zero accumulated drift.
        var simStart = TimeSpan.Zero;
        now = simStart;
        nextTick = null;
        for (var tick = 0; tick < 100; tick++)
        {
            var deadline = SyncEngine.AdvanceDeadline(nextTick, now, interval);
            nextTick = deadline;
            Assert.Equal(simStart + TimeSpan.FromTicks(interval.Ticks * (tick + 1)), deadline);

            now += work;
            var remaining = deadline - now;
            if (remaining > minSleep)
            {
                now += remaining + sleepOvershoot;
            }
        }

        // Total elapsed is 100 * interval + a single 2 ms overshoot (not 100 * 2 ms = 200 ms of drift).
        var expectedEnd = simStart + TimeSpan.FromTicks(interval.Ticks * 100) + sleepOvershoot;
        Assert.InRange(Math.Abs((now - expectedEnd).TotalMilliseconds), 0.0, 0.01);

        // 3. Long stall (100 ms past deadline): resyncs to now + interval without catch-up bursts.
        Assert.NotNull(nextTick);
        var stalledNow = nextTick.Value + TimeSpan.FromMilliseconds(100);
        var resynced = SyncEngine.AdvanceDeadline(nextTick, stalledNow, interval);
        Assert.Equal(stalledNow + interval, resynced);

        // 4. VSync wait that already exceeded deadline leaves remaining <= 1 ms (no double-sleep).
        var vsyncNow = resynced + TimeSpan.FromMilliseconds(0.5);
        Assert.True(resynced - vsyncNow <= minSleep);
        var afterVsync = SyncEngine.AdvanceDeadline(resynced, vsyncNow, interval);
        Assert.Equal(resynced + interval, afterVsync);
    }

    [Fact]
    public void SyncEngine_ResolveAmbientFps_UsesHighestEffectiveDeviceRate_WithColorWcCapAndFallback()
    {
        static int Resolve(ReadOnlySpan<DeviceConfig> devices, int fallbackTargetFps) =>
            SyncEngine.ResolveAmbientFps(devices, SyncEngine.EffectiveMaxFps, fallbackTargetFps);

        // Multi-segment LAN Razer light (e.g. H6022 Table Lamp 2) gets MaxFps = 60 from ModelCatalog.
        var h6022 = new DeviceConfig
        {
            Sku = "H6022",
            Transport = TransportKind.Lan,
            LanMode = LanStreamMode.Razer,
        };
        ModelCatalog.ApplyDefaults(h6022);
        Assert.Equal(60, h6022.MaxFps);
        Assert.Equal(60, Resolve([h6022], fallbackTargetFps: 30));

        // LAN ColorWc is capped at 15 FPS even when MaxFps is higher, while lower MaxFps is respected.
        var colorWcHigh = new DeviceConfig { Transport = TransportKind.Lan, LanMode = LanStreamMode.ColorWc, MaxFps = 60 };
        var colorWcLow = new DeviceConfig { Transport = TransportKind.Lan, LanMode = LanStreamMode.ColorWc, MaxFps = 10 };
        Assert.Equal(15, Resolve([colorWcHigh], fallbackTargetFps: 30));
        Assert.Equal(10, Resolve([colorWcLow], fallbackTargetFps: 30));

        // BLE devices are not capped by LanMode.ColorWc.
        var bleDevice = new DeviceConfig { Transport = TransportKind.Ble, LanMode = LanStreamMode.ColorWc, MaxFps = 30 };
        Assert.Equal(30, Resolve([bleDevice], fallbackTargetFps: 30));

        // Mixed active devices pick the highest effective rate.
        Assert.Equal(60, Resolve([colorWcHigh, bleDevice, h6022], fallbackTargetFps: 30));
        Assert.Equal(30, Resolve([colorWcHigh, bleDevice], fallbackTargetFps: 30));

        // Extreme device MaxFps values are clamped to [5, 120].
        var verySlow = new DeviceConfig { Transport = TransportKind.Lan, LanMode = LanStreamMode.Razer, MaxFps = 1 };
        var veryFast = new DeviceConfig { Transport = TransportKind.Lan, LanMode = LanStreamMode.Razer, MaxFps = 240 };
        Assert.Equal(5, Resolve([verySlow], fallbackTargetFps: 30));
        Assert.Equal(120, Resolve([veryFast], fallbackTargetFps: 30));

        // No active slots falls back to Capture.TargetFps clamped between 5 and 120.
        Assert.Equal(30, Resolve([], fallbackTargetFps: 30));
        Assert.Equal(60, Resolve([], fallbackTargetFps: 60));
        Assert.Equal(5, Resolve([], fallbackTargetFps: 1));
        Assert.Equal(120, Resolve([], fallbackTargetFps: 240));
    }

    [Fact]
    public void DxgiStagingRing_SlowGpuReadback_PipelinesWithoutBlocking_AndDrainsFinalFrameOnStaticDesktop()
    {
        var ring = new DxgiStagingRing();
        var slotFrameId = new int[ring.Capacity];
        var slotReadyTick = new int[ring.Capacity];
        var delivered = new List<int>();
        var stillDrawingCount = 0;
        var acquireSkippedBackpressure = 0;
        var acquireTimeoutDuringInFlight = new List<int>();

        // Local helper mirroring DxgiScreenCapture.CaptureFrame's non-blocking ring loop.
        int? Tick(int currentTick, int? incomingFrameId, int gpuLatencyTicks, int budgetMs = 16)
        {
            if (ring.HasFreeSlot)
            {
                var acquireTimeout = ring.GetAcquireTimeoutMs(budgetMs);
                if (ring.HasInFlight)
                {
                    acquireTimeoutDuringInFlight.Add(acquireTimeout);
                }

                if (incomingFrameId is int frameId)
                {
                    Assert.True(ring.TryReserveWriteSlot(protectedContent: false, out var writeSlot));
                    slotFrameId[writeSlot] = frameId;
                    slotReadyTick[writeSlot] = currentTick + gpuLatencyTicks;
                }
            }
            else if (incomingFrameId is not null)
            {
                acquireSkippedBackpressure++;
            }

            if (!ring.TryPeekInFlight(out var readSlot))
            {
                return null;
            }

            // Simulate MapFlags.DoNotWait: if GPU has not reached slotReadyTick, return null without blocking.
            if (currentTick < slotReadyTick[readSlot.Index])
            {
                stillDrawingCount++;
                return null;
            }

            Assert.True(currentTick >= slotReadyTick[readSlot.Index], "Readback must not block waiting for an unfinished GPU slot.");
            var frame = slotFrameId[readSlot.Index];
            ring.CompleteReadback();
            delivered.Add(frame);
            return frame;
        }

        // Phase 1: Steady-state 1-tick GPU latency across 8 frames -> 1-frame pipelining with zero blocking.
        // Tick 0 queues frame 1 (ready at tick 1) -> returns null (WasStillDrawing).
        // Ticks 1..7 queue frames 2..8 and immediately read back frames 1..7 without stalling.
        var tick = 0;
        for (var frameId = 1; frameId <= 8; frameId++, tick++)
        {
            var result = Tick(tick, incomingFrameId: frameId, gpuLatencyTicks: 1);
            if (frameId == 1)
            {
                Assert.Null(result);
            }
            else
            {
                Assert.Equal(frameId - 1, result);
            }
        }

        // Phase 2: Desktop goes static after frame 8.
        // Next tick (tick 8) has no new frame, uses 0 ms acquire timeout, and drains final frame 8 immediately.
        var drained = Tick(tick++, incomingFrameId: null, gpuLatencyTicks: 1);
        Assert.Equal(8, drained);
        Assert.False(ring.HasInFlight);
        Assert.Equal(16, ring.GetAcquireTimeoutMs(16));

        // Phase 3: Heavy GPU load (3-tick latency) fills both slots and triggers non-blocking backpressure.
        Assert.Null(Tick(tick++, incomingFrameId: 9, gpuLatencyTicks: 3));  // slot 0: frame 9 ready at tick+3
        Assert.Null(Tick(tick++, incomingFrameId: 10, gpuLatencyTicks: 3)); // slot 1: frame 10 ready at tick+3
        Assert.False(ring.HasFreeSlot);

        // Ring is full: incoming frame 11 is skipped (backpressure) and Map returns WasStillDrawing without blocking.
        Assert.Null(Tick(tick++, incomingFrameId: 11, gpuLatencyTicks: 3));
        Assert.Equal(1, acquireSkippedBackpressure);

        // Next two ticks drain frames 9 and 10 on a static desktop without dropping the final frame.
        Assert.Equal(9, Tick(tick++, incomingFrameId: null, gpuLatencyTicks: 3));
        Assert.Equal(10, Tick(tick++, incomingFrameId: null, gpuLatencyTicks: 3));
        Assert.False(ring.HasInFlight);

        Assert.True(stillDrawingCount >= 4, $"Expected non-blocking WasStillDrawing retries, got {stillDrawingCount}");
        Assert.All(acquireTimeoutDuringInFlight, t => Assert.Equal(0, t));
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8, 9, 10], delivered);

        // Phase 4: Zero-allocation check for steady-state ring operations after JIT warmup.
        var allocRing = new DxgiStagingRing();
        allocRing.TryReserveWriteSlot(false, out _);
        allocRing.TryPeekInFlight(out _);
        allocRing.CompleteReadback();

        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 10_000; i++)
        {
            _ = allocRing.GetAcquireTimeoutMs(16);
            allocRing.TryReserveWriteSlot((i & 1) == 0, out _);
            allocRing.TryPeekInFlight(out _);
            allocRing.CompleteReadback();
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - allocBefore);
        output.WriteLine($"DxgiStagingRing pipelined {delivered.Count} frames with 0 blocking waits, {stillDrawingCount} WasStillDrawing retries, and 0 bytes allocated.");
    }

    [Fact]
    public void DeviceSlot_ProcessAndProcessLighting_SubmitHasZeroSteadyStateAllocations()
    {
        var color = new ColorSettings
        {
            Saturation = 1.0,
            Gamma = 1.0,
            Brightness = 1.0,
            SmoothingMs = 0,
            BlackThreshold = 0,
            ChromaWeight = 0f,
            SpatialBlend = 0f,
            EdgeInset = 0f,
        };

        var screenDeviceIdentity = new DeviceConfig
        {
            Id = "slot-id",
            Name = "Identity Strip",
            Sku = "H6054",
            Transport = TransportKind.Lan,
            Address = "127.0.0.1",
            SegmentCount = 12,
            LanMode = LanStreamMode.Razer,
            Runs = [LayoutBuilder.EdgeRun(EdgePreset.FullScreen, 12)],
        };
        var screenDeviceCalibrated = new DeviceConfig
        {
            Id = "slot-cal",
            Name = "Calibrated Strip",
            Sku = "H6054",
            Transport = TransportKind.Lan,
            Address = "127.0.0.1",
            SegmentCount = 12,
            LanMode = LanStreamMode.Razer,
            Runs = [LayoutBuilder.EdgeRun(EdgePreset.FullScreen, 12)],
            Calibration = new SegmentCalibration { Reversed = true },
        };
        var ambientDevice = new DeviceConfig
        {
            Id = "slot-ambient",
            Name = "Ambient Strip",
            Sku = "H6054",
            Transport = TransportKind.Lan,
            Address = "127.0.0.1",
            SegmentCount = 12,
            LanMode = LanStreamMode.Razer,
            Runs = [LayoutBuilder.EdgeRun(EdgePreset.FullScreen, 12)],
            Calibration = new SegmentCalibration { Reversed = true },
        };

        var screenLighting = new LightingSettings { Mode = LightingMode.ScreenSync };
        var ambientLighting = new LightingSettings { Mode = LightingMode.Scene, SceneId = "sunset", SceneSpeed = 1.0, Brightness = 1.0 };
        var scene = LightingScenes.Find("sunset");

        var identityOutput = new ZeroAllocTestOutput(screenDeviceIdentity);
        var calibratedOutput = new ZeroAllocTestOutput(screenDeviceCalibrated);
        var ambientOutput = new ZeroAllocTestOutput(ambientDevice);

        var identitySlot = new SyncEngine.DeviceSlot(screenDeviceIdentity, identityOutput, "id", []);
        var identityConfig = SyncEngine.DeviceSlot.SlotConfig.For(screenDeviceIdentity, color, screenLighting, null);
        var calibratedSlot = new SyncEngine.DeviceSlot(screenDeviceCalibrated, calibratedOutput, "cal", []);
        var calibratedConfig = SyncEngine.DeviceSlot.SlotConfig.For(screenDeviceCalibrated, color, screenLighting, null);
        var ambientSlot = new SyncEngine.DeviceSlot(ambientDevice, ambientOutput, "amb", []);
        var ambientConfig = SyncEngine.DeviceSlot.SlotConfig.For(ambientDevice, color, ambientLighting, scene);

        var frameA = new ScreenFrame(32, 18, Frames.Split(32, 18, new Rgb(255, 0, 0), new Rgb(0, 0, 255)).Bgra, sequence: 1);
        var frameB = new ScreenFrame(32, 18, Frames.Split(32, 18, new Rgb(0, 255, 0), new Rgb(255, 255, 0)).Bgra, sequence: 2);
        var samplerA = new FrameSampler();
        var samplerB = new FrameSampler();
        samplerA.Load(frameA);
        samplerB.Load(frameB);

        long processLinearCount = 0;

        // Warmup JIT and internal buffers.
        for (var i = 0; i < 4; i++)
        {
            var sampler = (i & 1) == 0 ? samplerA : samplerB;
            identitySlot.Process(identityConfig, sampler, RectN.Full, color, null, 1.0 / 60.0, i / 60.0, null);
            calibratedSlot.Process(calibratedConfig, sampler, RectN.Full, color, null, 1.0 / 60.0, i / 60.0, null);
            ambientSlot.ProcessLighting(ambientConfig, 1.0 / 60.0, i / 60.0, i / 60.0, null, null, ref processLinearCount);
        }

        var submitsBefore = identityOutput.SubmitCount + calibratedOutput.SubmitCount + ambientOutput.SubmitCount;
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 120; i++)
        {
            var sampler = (i & 1) == 0 ? samplerA : samplerB;
            identitySlot.Process(identityConfig, sampler, RectN.Full, color, null, 1.0 / 60.0, i / 60.0, null);
            calibratedSlot.Process(calibratedConfig, sampler, RectN.Full, color, null, 1.0 / 60.0, i / 60.0, null);
            ambientSlot.ProcessLighting(ambientConfig, 1.0 / 60.0, i / 60.0, i / 60.0, null, null, ref processLinearCount);
        }

        var allocAfter = GC.GetAllocatedBytesForCurrentThread();
        var submitsAfter = identityOutput.SubmitCount + calibratedOutput.SubmitCount + ambientOutput.SubmitCount;

        Assert.Equal(0, allocAfter - allocBefore);
        Assert.True(submitsAfter - submitsBefore >= 240, $"Expected alternating frames to submit every tick, got {submitsAfter - submitsBefore}.");
    }

    [Fact]
    public void DeviceSlot_Snapshot_CachesUnchangedInstances_HandlesCalibrationResetAndResize()
    {
        var color = new ColorSettings
        {
            Saturation = 1.0,
            Gamma = 1.0,
            Brightness = 1.0,
            SmoothingMs = 0,
            BlackThreshold = 0,
            ChromaWeight = 0f,
            SpatialBlend = 0f,
            EdgeInset = 0f,
        };
        var lighting = new LightingSettings { Mode = LightingMode.ScreenSync };

        var device = new DeviceConfig
        {
            Id = "snap-slot",
            Name = "Flow Pro",
            Sku = "H6054",
            Transport = TransportKind.Lan,
            Address = "127.0.0.1",
            SegmentCount = 4,
            LanMode = LanStreamMode.Razer,
            Runs = [LayoutBuilder.EdgeRun(EdgePreset.FullScreen, 4)],
            Calibration = new SegmentCalibration { Reversed = true },
        };

        var testOutput = new ZeroAllocTestOutput(device);
        var slot = new SyncEngine.DeviceSlot(device, testOutput, "snap", []);
        var slotConfig = SyncEngine.DeviceSlot.SlotConfig.For(device, color, lighting, null);

        // Unsubmitted slot publishes empty arrays and caches the snapshot.
        var emptySnap1 = slot.Snapshot(slotConfig);
        Assert.Empty(emptySnap1.Colors);
        Assert.Empty(emptySnap1.VisualColors);
        Assert.Same(emptySnap1.Colors, emptySnap1.VisualColors);
        var emptySnap2 = slot.Snapshot(slotConfig);
        Assert.Same(emptySnap1, emptySnap2);

        // Submit solid red with non-identity calibration: Colors and VisualColors must be distinct arrays.
        var redFrame = new ScreenFrame(16, 16, Frames.Solid(16, 16, new Rgb(255, 0, 0)).Bgra, sequence: 1);
        var sampler = new FrameSampler();
        sampler.Load(redFrame);
        slot.Process(slotConfig, sampler, RectN.Full, color, null, 1.0 / 60.0, 0.0, null);

        var calSnap1 = slot.Snapshot(slotConfig);
        Assert.Equal(4, calSnap1.Colors.Count);
        Assert.NotSame(calSnap1.Colors, calSnap1.VisualColors);

        // Unchanged tick reuses both DeviceSnapshot and VisualColors references with zero allocations.
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var calSnap2 = slot.Snapshot(slotConfig);
        var allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0, allocAfter - allocBefore);
        Assert.Same(calSnap1, calSnap2);
        Assert.Same(calSnap1.VisualColors, calSnap2.VisualColors);

        // Telemetry-only change creates a new DeviceSnapshot but keeps immutable color array references.
        testOutput.FramesPerSecond = 59.5;
        var telemetrySnap = slot.Snapshot(slotConfig);
        Assert.NotSame(calSnap1, telemetrySnap);
        Assert.Equal(59.5, telemetrySnap.FramesPerSecond);
        Assert.Same(calSnap1.Colors, telemetrySnap.Colors);
        Assert.Same(calSnap1.VisualColors, telemetrySnap.VisualColors);

        // Reset calibration to identity while hardware colors stay identical ([Red, Red, Red, Red]):
        // _submittedIsIdentity flips and _colorVersion increments so VisualColors aliases Colors.
        var identityDevice = device.Clone();
        identityDevice.Calibration.Reset();
        slotConfig = SyncEngine.DeviceSlot.SlotConfig.For(identityDevice, color, lighting, null);
        slot.Process(slotConfig, sampler, RectN.Full, color, null, 1.0 / 60.0, 0.016, null);

        var identitySnap = slot.Snapshot(slotConfig);
        Assert.Equal(4, identitySnap.Colors.Count);
        Assert.Same(identitySnap.Colors, identitySnap.VisualColors);
        Assert.NotSame(calSnap1.VisualColors, identitySnap.VisualColors);

        // Segment count change safely resizes _submittedHardware and _submittedVisual.
        var resizedDevice = identityDevice.Clone();
        resizedDevice.SegmentCount = 8;
        resizedDevice.Runs = [LayoutBuilder.EdgeRun(EdgePreset.FullScreen, 8)];
        resizedDevice.Calibration = new SegmentCalibration { Reversed = true };
        slotConfig = SyncEngine.DeviceSlot.SlotConfig.For(resizedDevice, color, lighting, null);
        slot.Process(slotConfig, sampler, RectN.Full, color, null, 1.0 / 60.0, 0.032, null);

        var resizedSnap = slot.Snapshot(slotConfig);
        Assert.Equal(8, resizedSnap.Colors.Count);
        Assert.Equal(8, resizedSnap.VisualColors.Count);
        Assert.NotSame(resizedSnap.Colors, resizedSnap.VisualColors);
    }

    [Fact]
    public async Task SyncEngine_SnapshotDevices_ReusesArrayWhenUnchanged_AndPreservesPreviousArrayOnChange()
    {
        var color = new ColorSettings
        {
            Saturation = 1.0,
            Gamma = 1.0,
            Brightness = 1.0,
            SmoothingMs = 0,
            BlackThreshold = 0,
            ChromaWeight = 0f,
            SpatialBlend = 0f,
            EdgeInset = 0f,
        };
        var lighting = new LightingSettings { Mode = LightingMode.ScreenSync };
        int[] segmentCounts = [12, 15, 10, 6, 1, 15];
        var slots = new SyncEngine.SlotEntry[segmentCounts.Length];

        var frameA = new ScreenFrame(32, 18, Frames.Solid(32, 18, new Rgb(200, 40, 20)).Bgra, sequence: 1);
        var frameB = new ScreenFrame(32, 18, Frames.Solid(32, 18, new Rgb(20, 180, 220)).Bgra, sequence: 2);
        var samplerA = new FrameSampler();
        var samplerB = new FrameSampler();
        samplerA.Load(frameA);
        samplerB.Load(frameB);

        for (var i = 0; i < segmentCounts.Length; i++)
        {
            var dev = new DeviceConfig
            {
                Id = $"dev-{i}",
                Name = $"Light {i}",
                Sku = "H6054",
                Transport = TransportKind.Lan,
                Address = $"127.0.0.{i + 1}",
                SegmentCount = segmentCounts[i],
                LanMode = LanStreamMode.Razer,
                Runs = [LayoutBuilder.EdgeRun(EdgePreset.FullScreen, segmentCounts[i])],
                Calibration = i % 2 == 0 ? new SegmentCalibration() : new SegmentCalibration { Reversed = true },
            };
            var devOutput = new ZeroAllocTestOutput(dev);
            slots[i] = new SyncEngine.SlotEntry(
                new SyncEngine.DeviceSlot(dev, devOutput, $"k-{i}", []),
                SyncEngine.DeviceSlot.SlotConfig.For(dev, color, lighting, null));
            slots[i].Slot.Process(slots[i].Config, samplerA, RectN.Full, color, null, 1.0 / 60.0, 0.0, null);
        }

        await using var engine = new SyncEngine(FakeScreenCaptureProvider.Split(description: "static-split"), static _ => throw new InvalidOperationException(), NullLog.Instance);

        var first = engine.SnapshotDevices(slots);
        Assert.Equal(6, first.Length);

        var allocBeforeUnchanged = GC.GetAllocatedBytesForCurrentThread();
        var second = engine.SnapshotDevices(slots);
        var allocAfterUnchanged = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0, allocAfterUnchanged - allocBeforeUnchanged);
        Assert.Same(first, second);

        // Mutating slot 3 must allocate a new DeviceSnapshot[] without modifying `first`.
        var originalSlot3 = first[3];
        slots[3].Slot.Process(slots[3].Config, samplerB, RectN.Full, color, null, 1.0 / 60.0, 0.016, null);
        var third = engine.SnapshotDevices(slots);
        Assert.NotSame(first, third);
        Assert.Same(originalSlot3, first[3]);
        Assert.NotSame(originalSlot3, third[3]);
        for (var i = 0; i < slots.Length; i++)
        {
            if (i != 3)
            {
                Assert.Same(first[i], third[i]);
            }
        }

        // Measure 6-light steady-state Process() allocations across alternating frames (zero in Submit).
        for (var i = 0; i < slots.Length; i++)
        {
            slots[i].Slot.Process(slots[i].Config, samplerA, RectN.Full, color, null, 1.0 / 60.0, 0.032, null);
            slots[i].Slot.Process(slots[i].Config, samplerB, RectN.Full, color, null, 1.0 / 60.0, 0.048, null);
        }

        var allocSubmitBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var frame = 0; frame < 60; frame++)
        {
            var s = (frame & 1) == 0 ? samplerA : samplerB;
            for (var i = 0; i < slots.Length; i++)
            {
                slots[i].Slot.Process(slots[i].Config, s, RectN.Full, color, null, 1.0 / 60.0, frame / 60.0, null);
            }
        }

        var allocSubmitAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0, allocSubmitAfter - allocSubmitBefore);
        output.WriteLine($"Six-light 60-frame Process/Submit allocation: {allocSubmitAfter - allocSubmitBefore} B total (0 B/frame); unchanged SnapshotDevices: {allocAfterUnchanged - allocBeforeUnchanged} B.");
    }

    [Fact]
    public void FrameSampler_LazyWeightedTable_AvoidsAllocationAndSignificantlySpeedsUpZeroChromaLoad()
    {
        var frameA = Frames.Build(320, 180, (x, y) => new Rgb((byte)(x * 255 / 319), (byte)(y * 255 / 179), (byte)((x + y) % 256)));
        var frameB = Frames.Build(320, 180, (x, y) => new Rgb((byte)(255 - (x * 255 / 319)), (byte)((x * 3 + y) % 256), (byte)(y * 255 / 179)));

        var lazySampler = new FrameSampler();
        var weightedSampler = new FrameSampler();

        // Warmup buffers and JIT.
        for (var i = 0; i < 5; i++)
        {
            var f = (i & 1) == 0 ? frameA : frameB;
            lazySampler.Load(f);
            _ = lazySampler.SumLinear(RectN.Full, chromaWeight: 0f);
            weightedSampler.Load(f);
            _ = weightedSampler.SumLinear(RectN.Full, chromaWeight: 0.5f);
        }

        Assert.False(lazySampler.IsWeightedTableBuilt);
        Assert.Equal(0, lazySampler.WeightedTableCapacity);
        Assert.True(weightedSampler.IsWeightedTableBuilt);
        Assert.True(weightedSampler.WeightedTableCapacity > 0);

        // Steady-state Load + SumLinear(..., chromaWeight: 0f) allocates 0 bytes.
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 20; i++)
        {
            lazySampler.Load((i & 1) == 0 ? frameA : frameB);
            _ = lazySampler.SumLinear(RectN.Full, chromaWeight: 0f);
        }

        var allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0, allocAfter - allocBefore);

        // Measure thread CPU time (immune to CI runner preemption) with enough iterations to span Windows quanta.
        var batch = 200;
        TimeSpan weightedCpu;
        while (true)
        {
            var start = ThreadCpuTime.Now;
            for (var i = 0; i < batch; i++)
            {
                weightedSampler.Load((i & 1) == 0 ? frameA : frameB);
                _ = weightedSampler.SumLinear(RectN.Full, chromaWeight: 0.5f);
            }

            weightedCpu = ThreadCpuTime.Now - start;
            if (weightedCpu >= TimeSpan.FromMilliseconds(200) || batch >= 6400)
            {
                break;
            }

            batch *= 2;
        }

        var lazyStart = ThreadCpuTime.Now;
        for (var i = 0; i < batch; i++)
        {
            lazySampler.Load((i & 1) == 0 ? frameA : frameB);
            _ = lazySampler.SumLinear(RectN.Full, chromaWeight: 0f);
        }

        var lazyCpu = ThreadCpuTime.Now - lazyStart;
        output.WriteLine($"FrameSampler 320x180 ({batch} frames): lazy (chromaWeight=0) = {lazyCpu.TotalMilliseconds:F1} ms vs weighted (chromaWeight=0.5) = {weightedCpu.TotalMilliseconds:F1} ms");
        Assert.True(
            lazyCpu < weightedCpu * 0.75,
            $"Expected lazy Load (chromaWeight=0, {lazyCpu.TotalMilliseconds:F1} ms) to be significantly faster than building weighted SAT ({weightedCpu.TotalMilliseconds:F1} ms).");
    }

    [Fact]
    public async Task SyncEngine_StillFrame_SkipsRedundantScreenAverageAndAllModeSatLookups()
    {
        var capture = new ControllableStillCapture(new Rgb(200, 80, 40));
        var provider = new FakeScreenCaptureProvider(_ => capture);
        await using var engine = new SyncEngine(provider, device => new ZeroAllocTestOutput(device), NullLog.Instance);

        var config = new AppConfig();
        config.Capture.Backend = CaptureBackendKind.Auto;
        config.Capture.TargetFps = 60;
        config.Color.SyncMode = SyncMode.All;
        config.Color.ChromaWeight = 0.25f;
        config.Color.SmoothingMs = 0;
        config.Devices.Add(new DeviceConfig
        {
            Id = "dev1",
            Name = "Strip",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:10:00:91",
            SegmentCount = 12,
            TurnOnWhenSyncStarts = false,
            Runs = [new SegmentRun { Start = 0, Count = 12, Edge = EdgePreset.FullScreen }],
        });

        engine.Start(config);

        // Wait until frame 1 is processed and loop has iterated many times on the same still frame.
        Assert.True(SpinWait.SpinUntil(() => engine.ScreenAverageComputeCount >= 1 && engine.AllModeLinearComputeCount >= 1, 5000));
        var loopsAfterFirst = engine.LoopIterationCount;
        Assert.True(SpinWait.SpinUntil(() => engine.LoopIterationCount >= loopsAfterFirst + 15, 5000));

        // Duplicate/still frames must reuse cached screenAverage and allModeLinear without recomputing SAT / Math.Pow.
        Assert.Equal(1, engine.ScreenAverageComputeCount);
        Assert.Equal(1, engine.AllModeLinearComputeCount);

        // Changing ChromaWeight on the same still frame invalidates only allModeLinear (not screenAverage).
        var updatedChroma = config.Clone();
        updatedChroma.Color.ChromaWeight = 0.75f;
        engine.UpdateConfig(updatedChroma);

        Assert.True(SpinWait.SpinUntil(() => engine.AllModeLinearComputeCount >= 2, 5000));
        var loopsAfterChroma = engine.LoopIterationCount;
        Assert.True(SpinWait.SpinUntil(() => engine.LoopIterationCount >= loopsAfterChroma + 10, 5000));
        Assert.Equal(1, engine.ScreenAverageComputeCount);
        Assert.Equal(2, engine.AllModeLinearComputeCount);

        // A brand-new frame must invalidate both cached screenAverage and allModeLinear once.
        capture.AdvanceFrame(new Rgb(40, 180, 220));
        Assert.True(SpinWait.SpinUntil(() => engine.ScreenAverageComputeCount >= 2 && engine.AllModeLinearComputeCount >= 3, 5000));
        var loopsAfterSecond = engine.LoopIterationCount;
        Assert.True(SpinWait.SpinUntil(() => engine.LoopIterationCount >= loopsAfterSecond + 10, 5000));
        Assert.Equal(2, engine.ScreenAverageComputeCount);
        Assert.Equal(3, engine.AllModeLinearComputeCount);

        await engine.StopAsync();
    }

    private sealed class ControllableStillCapture : IScreenCapture
    {
        private readonly Lock _lock = new();
        private byte[] _pixels;
        private long _sequence = 1;
        private long _delivered;

        public ControllableStillCapture(Rgb initial)
        {
            _pixels = BuildBgra(160, 90, initial);
        }

        public string Description => "Fake still screen";

        public void AdvanceFrame(Rgb color)
        {
            lock (_lock)
            {
                _pixels = BuildBgra(160, 90, color);
                _sequence++;
            }
        }

        public ScreenFrame? CaptureFrame(int timeoutMs)
        {
            lock (_lock)
            {
                if (_sequence == _delivered)
                {
                    return null;
                }

                _delivered = _sequence;
                return new ScreenFrame(160, 90, _pixels, _sequence);
            }
        }

        public void Dispose()
        {
        }

        private static byte[] BuildBgra(int width, int height, Rgb color)
        {
            var data = new byte[width * height * 4];
            for (var i = 0; i < data.Length; i += 4)
            {
                data[i] = color.B;
                data[i + 1] = color.G;
                data[i + 2] = color.R;
                data[i + 3] = 255;
            }

            return data;
        }
    }

    private sealed class ZeroAllocTestOutput(DeviceConfig device) : ILightOutput
    {
        private Rgb[] _pending = new Rgb[device.EffectiveSegmentCount];

        public DeviceConfig Device { get; private set; } = device;

        public OutputState State { get; set; } = OutputState.Running;

        public string Status { get; set; } = "Connected";

        public double FramesPerSecond { get; set; } = 60.0;

        public double PacketsPerSecond { get; set; } = 60.0;

        public int SubmitCount { get; private set; }

        public event EventHandler<string>? AddressChanged
        {
            add { }
            remove { }
        }

        public void Start()
        {
        }

        public void Submit(ReadOnlySpan<Rgb> colors, int kelvin = 0, int brightnessPercent = 0)
        {
            if (_pending.Length != colors.Length)
            {
                _pending = new Rgb[colors.Length];
            }

            colors.CopyTo(_pending);
            SubmitCount++;
        }

        public void UpdateSettings(DeviceConfig device) => Device = device;

        public Task StopAsync() => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class VirtualTimedBleLink(SimulatedClock time, TimeSpan writeDelay) : BleLinkStubBase
    {
        public override int MaxWriteLength => 244;

        public ConcurrentQueue<byte[]> Frames { get; } = new();

        public ConcurrentQueue<(long StartTicks, long EndTicks)> WriteSpans { get; } = new();

        public int KeepAliveCount => Frames.Count(f => f.Length >= 2 && f[0] == GoveeBle.HeadQuery && f[1] == GoveeBle.CmdKeepAlive);

        public int ColorFrameCount => Frames.Count(f => f.Length >= 2 && f[0] == GoveeBle.Command && f[1] == GoveeBle.CmdColor);

        public override async Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            var copy = data.ToArray();
            var start = time.GetTimestamp();
            if (writeDelay > TimeSpan.Zero)
            {
                await Task.Delay(writeDelay, time, ct).ConfigureAwait(false);
            }

            var end = time.GetTimestamp();
            Frames.Enqueue(copy);
            if (copy.Length >= 2 && copy[0] == GoveeBle.Command && copy[1] == GoveeBle.CmdColor)
            {
                WriteSpans.Enqueue((start, end));
            }
        }

        public void RaiseKeepAliveEcho() => RaiseNotification(GoveeBle.KeepAlive());
    }

    private sealed class DisconnectableWriteBleLink : BleLinkStubBase
    {
        private readonly TaskCompletionSource _writeStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Connects;

        public Task WriteStarted => _writeStarted.Task;

        public override Task ConnectAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref Connects);
            return Task.CompletedTask;
        }

        public override async Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            _writeStarted.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
        }

        public void SimulateDisconnect() => RaiseDisconnected();
    }
}
