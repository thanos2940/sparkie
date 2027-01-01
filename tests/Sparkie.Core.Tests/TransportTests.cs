using System.Buffers.Binary;
using System.Diagnostics;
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
        Assert.Contains("brightness", _light.Commands);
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
        Assert.DoesNotContain("turn", _light.Commands);
        Assert.DoesNotContain("brightness", _light.Commands);
    }

    [Fact]
    public void Start_DetectsContestedListenPortAndReportsWarning()
    {
        var port = FreeUdpPort();
        using var occupier = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        occupier.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        occupier.Bind(new IPEndPoint(IPAddress.Any, port));

        using var contestedClient = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            ListenPort = port,
            UseMulticast = false,
            UseBroadcast = false,
        });
        contestedClient.Start();

        Assert.True(contestedClient.IsListenPortContested);
        Assert.False(contestedClient.ListeningForBroadcasts);
        Assert.False(string.IsNullOrWhiteSpace(contestedClient.ListenWarning));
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
        Assert.All(frames, f => Assert.True(CoreTestHelpers.IsValidFrame(f)));

        // The first command paints every segment; with the second, the light shows each segment's colour.
        Assert.Equal(0b1111u, BinaryPrimitives.ReadUInt32LittleEndian(frames[0].AsSpan(12, 4)));
        var shown = new Rgb[4];
        foreach (var frame in frames.Take(2))
        {
            var mask = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(12, 4));
            for (var i = 0; i < shown.Length; i++)
            {
                if ((mask & (1u << i)) != 0)
                {
                    shown[i] = new Rgb(frame[4], frame[5], frame[6]);
                }
            }
        }

        Assert.Equal(colors, shown);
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

    [Fact]
    public async Task RazerOutput_ReArmsOnStaticScene_WithoutNewFrames()
    {
        var device = new DeviceConfig { Address = "127.0.0.1", SegmentCount = 1, RazerStartDelayMs = 0 };
        await using var output = new LanLightOutput(device, _client, NullLog.Instance)
        {
            StatusPollPeriod = TimeSpan.FromMilliseconds(150),
            RazerKeepAliveInterval = TimeSpan.FromMilliseconds(400),
        };
        output.Start();
        output.Submit([new Rgb(10, 20, 30)]);
        Assert.True(SpinWait.SpinUntil(() => _light.RazerEnables >= 3 && !_light.RazerFrames.IsEmpty, 5000));

        _light.RazerArmed = false;
        var enables = _light.RazerEnables;
        var frames = _light.RazerFrames.Count;

        // No further Submit calls: the light must still be re-armed and refreshed once statusPoll sees armed == false.
        Assert.True(
            SpinWait.SpinUntil(() => _light.RazerEnables > enables && _light.RazerFrames.Count > frames && _light.RazerArmed, 5000),
            $"expected static-scene re-arm; enables={_light.RazerEnables} (was {enables}), frames={_light.RazerFrames.Count} (was {frames}), armed={_light.RazerArmed}");
    }

    [Fact]
    public async Task RazerOutput_PersistsPendingRearmBeforeFirstFrame_AndSendsEnableWithFirstFrame()
    {
        var device = new DeviceConfig { Address = "127.0.0.1", SegmentCount = 1, RazerStartDelayMs = 0 };
        await using var output = new LanLightOutput(device, _client, NullLog.Instance)
        {
            StatusPollPeriod = TimeSpan.FromMilliseconds(100),
            RazerKeepAliveInterval = TimeSpan.FromMilliseconds(150),
        };
        output.Start();
        Assert.True(SpinWait.SpinUntil(() => _light.RazerEnables >= 3, 5000));

        _light.RazerArmed = false;
        var enables = _light.RazerEnables;
        var statusQueriesBefore = _light.Commands.Count(c => c == "status");

        // Wait until at least two status polls have run while no frame has been submitted (frame.Length == 0),
        // ensuring the first unarmed poll result has been observed and deferred.
        Assert.True(
            SpinWait.SpinUntil(() => _light.Commands.Count(c => c == "status") >= statusQueriesBefore + 2, 5000),
            "expected status polls while waiting for first frame");
        Assert.Equal(enables, _light.RazerEnables);
        Assert.Empty(_light.RazerFrames);

        // Once the first frame arrives, the persisted pending re-arm must send Enable together with that frame.
        output.Submit([new Rgb(42, 84, 126)]);
        Assert.True(
            SpinWait.SpinUntil(() => _light.RazerEnables > enables && !_light.RazerFrames.IsEmpty && _light.RazerArmed, 5000),
            $"expected deferred re-arm with first frame; enables={_light.RazerEnables} (was {enables}), frames={_light.RazerFrames.Count}, armed={_light.RazerArmed}");
    }

    [Fact]
    public async Task RazerOutput_ConfirmedDropoutReArm_SendsThreeEnablesAndWaitsStartDelay()
    {
        const int startDelayMs = 300;
        var device = new DeviceConfig { Address = "127.0.0.1", SegmentCount = 1, RazerStartDelayMs = startDelayMs };
        await using var output = new LanLightOutput(device, _client, NullLog.Instance)
        {
            StatusPollPeriod = TimeSpan.FromMilliseconds(100),
            RazerKeepAliveInterval = TimeSpan.FromMilliseconds(400),
        };
        output.Start();
        output.Submit([new Rgb(10, 20, 30)]);
        Assert.True(SpinWait.SpinUntil(() => _light.RazerEnables >= 3 && !_light.RazerFrames.IsEmpty, 5000));

        var enablesBefore = _light.RazerEnables;
        _light.RazerArmed = false;

        Assert.True(
            SpinWait.SpinUntil(() => _light.RazerEnables >= enablesBefore + 3 && _light.RazerArmed, 5000),
            $"expected 3 re-arm enables after confirmed dropout; enables={_light.RazerEnables} (was {enablesBefore}), armed={_light.RazerArmed}");

        var enableTimes = _light.RazerEnableTimestamps.ToArray();
        var thirdRearmEnableTs = enableTimes[enablesBefore + 2];

        Assert.True(
            SpinWait.SpinUntil(() => _light.RazerFrameTimestamps.Any(t => t > thirdRearmEnableTs), 5000),
            "expected a colour frame after dropout re-arm");

        var firstFrameAfterRearmTs = _light.RazerFrameTimestamps.First(t => t > thirdRearmEnableTs);
        var delayAfterThirdEnable = Stopwatch.GetElapsedTime(thirdRearmEnableTs, firstFrameAfterRearmTs);
        Assert.True(
            delayAfterThirdEnable >= TimeSpan.FromMilliseconds(220),
            $"expected at least ~{startDelayMs} ms delay after 3rd dropout re-arm enable, got {delayAfterThirdEnable.TotalMilliseconds:0} ms");
    }

    [Fact]
    public async Task RazerOutput_TransientDrop_DoesNotDisableStatusPolling()
    {
        _light.AnswerStatus = false;
        _light.AnswerDevStatus = true;

        var device = new DeviceConfig { Address = "127.0.0.1", SegmentCount = 1, RazerStartDelayMs = 0 };
        await using var output = new LanLightOutput(device, _client, NullLog.Instance)
        {
            StatusPollPeriod = TimeSpan.FromMilliseconds(300),
            PollReplyTimeoutDuration = TimeSpan.FromMilliseconds(80),
            RazerKeepAliveInterval = TimeSpan.FromMilliseconds(100),
        };
        output.Start();
        output.Submit([new Rgb(10, 20, 30)]);
        Assert.True(SpinWait.SpinUntil(() => _light.RazerEnables >= 3 && !_light.RazerFrames.IsEmpty, 5000));

        // Simulate a temporary Wi-Fi drop before any status poll succeeds while answering is still true from StartAsync.
        var devStatusBefore = _light.Commands.Count(c => c == "devStatus");
        _light.AnswerDevStatus = false;

        // Wait for more than UnansweredPollsBeforeGivingUp (2) unanswered status polls and their devStatus liveness checks.
        Assert.True(
            SpinWait.SpinUntil(
                () => _light.Commands.Count(c => c == "status") >= 3 &&
                      _light.Commands.Count(c => c == "devStatus") >= devStatusBefore + 3,
                5000),
            $"expected >= 3 status polls and liveness probes during drop; status={_light.Commands.Count(c => c == "status")}, devStatus={_light.Commands.Count(c => c == "devStatus")}");

        // Restore reachability and simulate the light having left Razer streaming mode during the outage.
        var enablesBefore = _light.RazerEnables;
        _light.RazerArmed = false;
        _light.AnswerStatus = true;
        _light.AnswerDevStatus = true;

        // Status polling must still be active and trigger a full 3-enable re-arm.
        Assert.True(
            SpinWait.SpinUntil(() => _light.RazerEnables >= enablesBefore + 3 && _light.RazerArmed, 5000),
            $"expected active status polling to re-arm after transient drop; enables={_light.RazerEnables} (was {enablesBefore}), armed={_light.RazerArmed}");
    }

    [Fact]
    public async Task RazerOutput_AnsweringLightWithoutStatusSupport_FallsBackToBlindRearm()
    {
        var ct = TestContext.Current.CancellationToken;
        _light.AnswerStatus = false;
        _light.AnswerDevStatus = true;

        var device = new DeviceConfig { Address = "127.0.0.1", SegmentCount = 1, RazerStartDelayMs = 0 };
        await using var output = new LanLightOutput(device, _client, NullLog.Instance)
        {
            StatusPollPeriod = TimeSpan.FromMilliseconds(120),
            PollReplyTimeoutDuration = TimeSpan.FromMilliseconds(80),
            BlindRearmPeriod = TimeSpan.FromMilliseconds(250),
            RazerKeepAliveInterval = TimeSpan.FromMilliseconds(100),
        };
        output.Start();
        output.Submit([new Rgb(10, 20, 30)]);
        Assert.True(SpinWait.SpinUntil(() => _light.RazerEnables >= 3 && !_light.RazerFrames.IsEmpty, 5000));
        var enablesAfterStart = _light.RazerEnables;

        // Two unanswered status polls each followed by a fresh devStatus reply should latch statusSupported = false.
        Assert.True(
            SpinWait.SpinUntil(
                () => _light.Commands.Count(c => c == "status") >= 2 &&
                      _light.Commands.Count(c => c == "devStatus") >= 3,
                5000),
            $"expected 2 status polls and 2 follow-up devStatus checks; status={_light.Commands.Count(c => c == "status")}, devStatus={_light.Commands.Count(c => c == "devStatus")}");

        // Give the loop time to process the second devStatus reply and verify blind re-arming is active.
        await Task.Delay(350, ct);
        var statusCountAfterLatch = _light.Commands.Count(c => c == "status");
        Assert.Equal(2, statusCountAfterLatch);

        // Even if status replies are later enabled, polling stays latched off and blind re-arming continues.
        _light.AnswerStatus = true;
        await Task.Delay(350, ct);
        Assert.Equal(2, _light.Commands.Count(c => c == "status"));
        Assert.True(
            _light.RazerEnables > enablesAfterStart,
            $"expected blind re-arm enables after latching statusSupported=false; enables={_light.RazerEnables} (was {enablesAfterStart})");
    }

    [Fact]
    public async Task RazerOutput_GapReArm_SendsThreeEnablesAndWaitsStartDelay()
    {
        const int startDelayMs = 300;
        var device = new DeviceConfig { Address = "127.0.0.1", SegmentCount = 1, RazerStartDelayMs = startDelayMs };
        await using var output = new LanLightOutput(device, _client, NullLog.Instance)
        {
            GapRearmPeriod = TimeSpan.FromMilliseconds(200),
            RazerKeepAliveInterval = TimeSpan.FromMilliseconds(800),
        };
        output.Start();
        output.Submit([new Rgb(1, 2, 3)]);
        Assert.True(SpinWait.SpinUntil(() => _light.RazerEnables >= 3 && !_light.RazerFrames.IsEmpty, 5000));

        var enablesBefore = _light.RazerEnables;
        await Task.Delay(300, TestContext.Current.CancellationToken);

        output.Submit([new Rgb(4, 5, 6)]);
        Assert.True(
            SpinWait.SpinUntil(() => _light.RazerEnables >= enablesBefore + 3, 5000),
            $"expected 3 gap re-arm enables; enables={_light.RazerEnables} (was {enablesBefore})");

        var enableTimes = _light.RazerEnableTimestamps.ToArray();
        var thirdGapEnableTs = enableTimes[enablesBefore + 2];

        Assert.True(
            SpinWait.SpinUntil(() => _light.RazerFrameTimestamps.Any(t => t > thirdGapEnableTs), 5000),
            "expected a colour frame after gap re-arm");

        var firstFrameAfterGapRearmTs = _light.RazerFrameTimestamps.First(t => t > thirdGapEnableTs);
        var delayAfterThirdEnable = Stopwatch.GetElapsedTime(thirdGapEnableTs, firstFrameAfterGapRearmTs);
        Assert.True(
            delayAfterThirdEnable >= TimeSpan.FromMilliseconds(220),
            $"expected at least ~{startDelayMs} ms delay after 3rd gap re-arm enable, got {delayAfterThirdEnable.TotalMilliseconds:0} ms");
    }

    [Fact]
    public async Task RazerOutput_RelocationReArm_SendsThreeEnablesAndWaitsStartDelay()
    {
        const int startDelayMs = 300;
        var device = new DeviceConfig
        {
            Address = "127.0.0.2",
            LanDeviceId = FakeGoveeLanDevice.DefaultDeviceId,
            SegmentCount = 1,
            RazerStartDelayMs = startDelayMs,
        };
        await using var output = new LanLightOutput(device, _client, NullLog.Instance)
        {
            SilenceBeforeRelocatePeriod = TimeSpan.FromMilliseconds(100),
            RelocatePeriod = TimeSpan.FromMilliseconds(100),
            RazerKeepAliveInterval = TimeSpan.FromMilliseconds(200),
        };
        output.Start();

        Assert.True(
            SpinWait.SpinUntil(() => output.State == OutputState.Running, 10_000),
            $"expected output to enter Running state before runtime relocation; state={output.State}");
        Assert.Equal(0, _light.RazerEnables);
        Assert.Empty(_light.RazerFrames);

        // Now let runtime relocation discover the light at 127.0.0.1.
        _client.ExtraScanTargets = [IPAddress.Loopback];
        Assert.True(
            await PumpUntil(output, [new Rgb(7, 8, 9)], () => _light.RazerEnables >= 3 && !_light.RazerFrames.IsEmpty, TimeSpan.FromSeconds(10)),
            $"expected runtime relocation re-arm and frame; enables={_light.RazerEnables}, frames={_light.RazerFrames.Count}, addr={output.CurrentAddress}");

        Assert.Equal(IPAddress.Loopback, output.CurrentAddress);
        var enableTimes = _light.RazerEnableTimestamps.ToArray();
        var frameTimes = _light.RazerFrameTimestamps.ToArray();
        Assert.True(enableTimes.Length >= 3, $"expected at least 3 relocation enables, got {enableTimes.Length}");
        var thirdRelocateEnableTs = enableTimes[2];
        var firstFrameTs = frameTimes[0];
        Assert.True(firstFrameTs > thirdRelocateEnableTs, "expected first frame after relocation to arrive after all 3 enables");

        var delayAfterThirdEnable = Stopwatch.GetElapsedTime(thirdRelocateEnableTs, firstFrameTs);
        Assert.True(
            delayAfterThirdEnable >= TimeSpan.FromMilliseconds(220),
            $"expected at least ~{startDelayMs} ms delay after 3rd relocation re-arm enable, got {delayAfterThirdEnable.TotalMilliseconds:0} ms");
    }

    [Fact]
    public async Task RazerOutput_StaticScene_KeepAliveStaysOnSchedule()
    {
        var device = new DeviceConfig
        {
            Address = "127.0.0.1",
            SegmentCount = 1,
            LanMode = LanStreamMode.Razer,
            RazerStartDelayMs = 0,
            TurnOnWhenSyncStarts = false,
            MaxFps = 60,
        };
        await using var output = new LanLightOutput(device, _client, NullLog.Instance)
        {
            RazerKeepAliveInterval = TimeSpan.FromMilliseconds(200),
        };
        output.Start();
        output.Submit([new Rgb(9, 9, 9)]);
        Assert.True(SpinWait.SpinUntil(() => !_light.RazerFrameTimestamps.IsEmpty, 5000), "expected initial frame");

        var before = _light.RazerFrameTimestamps.Count;
        var targetCount = before + 4;
        Assert.True(
            SpinWait.SpinUntil(() => _light.RazerFrameTimestamps.Count >= targetCount, 5000),
            $"expected 4 static-scene keep-alives, got {_light.RazerFrameTimestamps.Count - before}");

        // Measure on the receiving light's timestamps so test-thread wakeup lag doesn't skew the window.
        // Four 200 ms keep-alives should land near 800 ms — neither spinning (< 550 ms) nor double-sleeping (~1600 ms).
        var stamps = _light.RazerFrameTimestamps.ToArray();
        var elapsed = Stopwatch.GetElapsedTime(stamps[before - 1], stamps[targetCount - 1]);
        Assert.InRange(elapsed, TimeSpan.FromMilliseconds(550), TimeSpan.FromMilliseconds(1450));
    }

    [Fact]
    public async Task ColorWcOutput_SkippedFrames_StillSendKeepAliveOnTime()
    {
        var ct = TestContext.Current.CancellationToken;
        var device = new DeviceConfig
        {
            Address = "127.0.0.1",
            SegmentCount = 1,
            LanMode = LanStreamMode.ColorWc,
            TurnOnWhenSyncStarts = false,
            MaxFps = 15,
        };
        await using var output = new LanLightOutput(device, _client, NullLog.Instance)
        {
            SlowKeepAliveInterval = TimeSpan.FromMilliseconds(900),
        };
        output.Start();
        output.Submit([new Rgb(120, 120, 120)]);
        Assert.True(SpinWait.SpinUntil(() => !_light.ColorWcTimestamps.IsEmpty, 5000), "expected initial colorwc frame");

        // Submit three near-identical frames (distance <= 1 with Max > 30) that ColorWc skips;
        // skipping must not reset the keep-alive wait back to a full 900 ms.
        for (var i = 0; i < 3; i++)
        {
            await Task.Delay(180, ct);
            output.Submit([new Rgb((byte)(120 + (i & 1)), 120, 120)]);
        }

        Assert.True(
            SpinWait.SpinUntil(() => _light.ColorWcTimestamps.Count > 1, 5000),
            "expected ColorWc keep-alive after skipped frames");

        // With remaining keep-alive waits, the resend lands near 900 ms (whereas resetting the full 900 ms wait
        // on the 3rd skip at ~540 ms would exceed 1440 ms). Measured at the light with generous CI headroom.
        var arrivals = _light.ColorWcTimestamps.ToArray();
        Assert.InRange(Stopwatch.GetElapsedTime(arrivals[0], arrivals[1]), TimeSpan.FromMilliseconds(750), TimeSpan.FromMilliseconds(1350));
    }

    [Fact]
    public async Task RazerOutput_LiveMaxFpsIncrease_ClampsNextFrameSlot()
    {
        var device = new DeviceConfig
        {
            Address = "127.0.0.1",
            SegmentCount = 1,
            LanMode = LanStreamMode.Razer,
            RazerStartDelayMs = 0,
            TurnOnWhenSyncStarts = false,
            MaxFps = 1,
        };
        await using var output = new LanLightOutput(device, _client, NullLog.Instance);
        output.Start();
        output.Submit([new Rgb(10, 0, 0)]);
        Assert.True(SpinWait.SpinUntil(() => !_light.RazerFrameTimestamps.IsEmpty, 5000), "expected initial frame");

        // Increase MaxFps live from 1 FPS (1000 ms slot) to 30 FPS (33 ms slot); nextFrameSlot must clamp immediately.
        output.UpdateSettings(new DeviceConfig
        {
            Address = "127.0.0.1",
            SegmentCount = 1,
            LanMode = LanStreamMode.Razer,
            RazerStartDelayMs = 0,
            TurnOnWhenSyncStarts = false,
            MaxFps = 30,
        });

        var before = _light.RazerFrameTimestamps.Count;
        var submitTs = Stopwatch.GetTimestamp();
        output.Submit([new Rgb(0, 200, 0)]);
        Assert.True(
            SpinWait.SpinUntil(() => _light.RazerFrameTimestamps.Count > before, 5000),
            "expected next frame after live MaxFps increase");

        var arrivalTs = _light.RazerFrameTimestamps.ToArray()[before];
        var elapsed = Stopwatch.GetElapsedTime(submitTs, arrivalTs);
        Assert.True(elapsed < TimeSpan.FromMilliseconds(750), $"expected clamped frame slot well under 1000 ms, took {elapsed.TotalMilliseconds:0} ms");
    }

    [Fact]
    public async Task RazerOutput_MonotonicPacing_MaintainsSteadyRateAndResetsAfterIdle()
    {
        var ct = TestContext.Current.CancellationToken;
        var device = new DeviceConfig
        {
            Address = "127.0.0.1",
            SegmentCount = 1,
            LanMode = LanStreamMode.Razer,
            RazerStartDelayMs = 0,
            TurnOnWhenSyncStarts = false,
            MaxFps = 25,
        };
        await using var output = new LanLightOutput(device, _client, NullLog.Instance);
        output.Start();
        output.Submit([new Rgb(1, 0, 0)]);
        Assert.True(SpinWait.SpinUntil(() => !_light.RazerFrameTimestamps.IsEmpty, 5000), "expected initial frame");

        // Drive 12 additional frames continuously at 25 FPS (40 ms/frame -> ~480 ms).
        var before = _light.RazerFrameTimestamps.Count;
        var target = before + 12;
        var sw = Stopwatch.StartNew();
        byte seq = 2;
        while (_light.RazerFrameTimestamps.Count < target && sw.Elapsed < TimeSpan.FromSeconds(5))
        {
            output.Submit([new Rgb(seq++, 10, 20)]);
            await Task.Delay(5, ct);
        }

        Assert.True(_light.RazerFrameTimestamps.Count >= target, $"expected {target} frames, got {_light.RazerFrameTimestamps.Count}");
        var stamps = _light.RazerFrameTimestamps.ToArray();
        // 11 intervals between frame[before] and frame[target - 1] at 40 ms each = 440 ms ideal; allow generous CI upper headroom.
        var batchElapsed = Stopwatch.GetElapsedTime(stamps[before], stamps[target - 1]);
        Assert.InRange(batchElapsed, TimeSpan.FromMilliseconds(360), TimeSpan.FromMilliseconds(1500));

        // Pause longer than minInterval (40 ms) so nextFrameSlot falls behind, then submit frames rapidly;
        // stale nextFrameSlot must reset to sendStart + minInterval instead of bursting.
        await Task.Delay(160, ct);
        var afterPause = _light.RazerFrameTimestamps.Count;
        var burstTarget = afterPause + 4;
        var burstSw = Stopwatch.StartNew();
        while (_light.RazerFrameTimestamps.Count < burstTarget && burstSw.Elapsed < TimeSpan.FromSeconds(5))
        {
            output.Submit([new Rgb(seq++, 30, 40)]);
            await Task.Delay(5, ct);
        }

        Assert.True(_light.RazerFrameTimestamps.Count >= burstTarget, $"expected {burstTarget} frames after pause, got {_light.RazerFrameTimestamps.Count}");
        // First frame after pause sends immediately, followed by 3 paced 40 ms intervals (~120 ms).
        var burstStamps = _light.RazerFrameTimestamps.ToArray();
        var burstElapsed = Stopwatch.GetElapsedTime(burstStamps[afterPause], burstStamps[burstTarget - 1]);
        Assert.True(burstElapsed >= TimeSpan.FromMilliseconds(90), $"expected paced intervals after idle pause, took {burstElapsed.TotalMilliseconds:0} ms");
    }

    [Fact]
    public async Task PtRealOutput_StaticSceneWith24Segments_DrainsAllBatchesWithoutKeepAliveDelay()
    {
        var device = new DeviceConfig
        {
            Address = "127.0.0.1",
            SegmentCount = 24,
            LanMode = LanStreamMode.PtRealSegments,
            TurnOnWhenSyncStarts = false,
            MaxFps = 30,
        };
        await using var output = new LanLightOutput(device, _client, NullLog.Instance);
        output.Start();

        var colors = Enumerable.Range(0, 24)
            .Select(i => new Rgb((byte)(i * 10), (byte)((23 - i) * 10), (byte)((i % 6) * 40)))
            .ToArray();

        var sw = Stopwatch.StartNew();
        output.Submit(colors);

        Assert.True(
            SpinWait.SpinUntil(() => ApplyPtRealFrames(_light.PtRealFrames, 24).SequenceEqual(colors), 5000),
            $"expected 24-segment static scene to converge quickly; got {_light.PtRealFrames.Count} packets in {_light.Commands.Count(c => c == "ptReal")} datagrams");
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"expected convergence well under 10 s keep-alive, took {sw.Elapsed.TotalMilliseconds:0} ms");
        Assert.True(_light.Commands.Count(c => c == "ptReal") >= 2, "expected at least two paced ptReal datagrams (<= 16 packets each)");
        Assert.All(_light.PtRealFrames, f => Assert.True(CoreTestHelpers.IsValidFrame(f)));
    }

    [Fact]
    public async Task RazerOutput_MidSessionRelocation_SendsStartupCommandsBeforeArmingAndRepaintsStaticScene()
    {
        var ct = TestContext.Current.CancellationToken;
        var device = new DeviceConfig
        {
            Address = "127.0.0.2",
            LanDeviceId = FakeGoveeLanDevice.DefaultDeviceId,
            SegmentCount = 2,
            LanMode = LanStreamMode.Razer,
            TurnOnWhenSyncStarts = true,
            RazerStartDelayMs = 150,
        };
        await using var output = new LanLightOutput(device, _client, NullLog.Instance)
        {
            SilenceBeforeRelocatePeriod = TimeSpan.FromMilliseconds(100),
            RelocatePeriod = TimeSpan.FromMilliseconds(100),
            RazerKeepAliveInterval = TimeSpan.FromMilliseconds(250),
            GapRearmPeriod = TimeSpan.FromMilliseconds(200),
        };
        output.Start();

        Assert.True(SpinWait.SpinUntil(() => output.State == OutputState.Running, 10_000));

        // Submit once before relocation so the scene is static during and after the IP change.
        Rgb[] colors = [new(200, 10, 20), new(10, 20, 200)];
        output.Submit(colors);
        await Task.Delay(150, ct);

        _client.ExtraScanTargets = [IPAddress.Loopback];
        Assert.True(
            SpinWait.SpinUntil(() => _light.RazerFrames.Any(f => f.SequenceEqual(colors)), 10_000),
            $"expected static scene repaint after Razer relocation; enables={_light.RazerEnables}, frames={_light.RazerFrames.Count}, addr={output.CurrentAddress}");

        Assert.Equal(IPAddress.Loopback, output.CurrentAddress);
        var commands = _light.Commands.ToArray();
        var turnIndex = Array.IndexOf(commands, "turn");
        var brightnessIndex = Array.IndexOf(commands, "brightness");
        var firstRazerIndex = Array.IndexOf(commands, "razer");
        Assert.True(turnIndex >= 0, "expected turn command on relocation");
        Assert.True(brightnessIndex >= 0, "expected brightness command on relocation");
        Assert.True(firstRazerIndex > turnIndex && firstRazerIndex > brightnessIndex,
            $"expected turn ({turnIndex}) and brightness ({brightnessIndex}) before razer ({firstRazerIndex})");
        Assert.Equal(3, _light.RazerEnables);
    }

    [Fact]
    public async Task ColorWcOutput_MidSessionRelocation_SendsStartupCommandsAndRepaintsStaticScene()
    {
        var ct = TestContext.Current.CancellationToken;
        var device = new DeviceConfig
        {
            Address = "127.0.0.2",
            LanDeviceId = FakeGoveeLanDevice.DefaultDeviceId,
            SegmentCount = 1,
            LanMode = LanStreamMode.ColorWc,
            TurnOnWhenSyncStarts = true,
        };
        await using var output = new LanLightOutput(device, _client, NullLog.Instance)
        {
            SilenceBeforeRelocatePeriod = TimeSpan.FromMilliseconds(100),
            RelocatePeriod = TimeSpan.FromMilliseconds(100),
            SlowKeepAliveInterval = TimeSpan.FromSeconds(10),
        };
        output.Start();

        Assert.True(SpinWait.SpinUntil(() => output.State == OutputState.Running, 10_000));

        Rgb[] colors = [new(120, 60, 30)];
        output.Submit(colors);
        await Task.Delay(150, ct);

        _client.ExtraScanTargets = [IPAddress.Loopback];
        Assert.True(
            await PumpUntil(output, colors, () => _light.Commands.Contains("colorwc"), TimeSpan.FromSeconds(5)),
            $"expected immediate ColorWc repaint after relocation; commands=[{string.Join(",", _light.Commands)}], addr={output.CurrentAddress}");

        Assert.Equal(IPAddress.Loopback, output.CurrentAddress);
        var commands = _light.Commands.ToArray();
        var turnIndex = Array.IndexOf(commands, "turn");
        var brightnessIndex = Array.IndexOf(commands, "brightness");
        var colorWcIndex = Array.IndexOf(commands, "colorwc");
        Assert.True(turnIndex >= 0, "expected turn command on relocation");
        Assert.True(brightnessIndex >= 0, "expected brightness command on relocation");
        Assert.True(colorWcIndex > turnIndex && colorWcIndex > brightnessIndex,
            $"expected turn ({turnIndex}) and brightness ({brightnessIndex}) before colorwc ({colorWcIndex})");
    }

    [Fact]
    public async Task ColorWcOutput_NetworkChange_TriggersPromptProbeAndRelocateWithoutWaitingSilenceTimeout()
    {
        var ct = TestContext.Current.CancellationToken;
        var device = new DeviceConfig
        {
            Address = "127.0.0.2",
            LanDeviceId = FakeGoveeLanDevice.DefaultDeviceId,
            SegmentCount = 1,
            LanMode = LanStreamMode.ColorWc,
            TurnOnWhenSyncStarts = false,
        };

        // Long SilenceBeforeRelocatePeriod (10 min) and long SlowKeepAliveInterval (30 s) ensure
        // relocation can ONLY happen because NetworkChangeGeneration woke the session and triggered a prompt probe.
        await using var output = new LanLightOutput(device, _client, NullLog.Instance)
        {
            SilenceBeforeRelocatePeriod = TimeSpan.FromMinutes(10),
            RelocatePeriod = TimeSpan.FromMinutes(10),
            SlowKeepAliveInterval = TimeSpan.FromSeconds(30),
            PollReplyTimeoutDuration = TimeSpan.FromMilliseconds(150),
        };
        output.Start();

        // Wait for startup initial probe to finish (with no ExtraScanTargets yet, startup relocation returns null).
        Assert.True(SpinWait.SpinUntil(() => output.State == OutputState.Running, 5000));
        Rgb[] colors = [new(180, 90, 45)];
        output.Submit(colors);
        await Task.Delay(250, ct);

        // Now simulate PC resume / Wi-Fi reconnect where the light answers discovery at its new address (127.0.0.1).
        _client.ExtraScanTargets = [IPAddress.Loopback];
        var generationBefore = _client.NetworkChangeGeneration;
        _client.HandleNetworkAddressChanged();
        Assert.Equal(generationBefore + 1, _client.NetworkChangeGeneration);

        Assert.True(
            SpinWait.SpinUntil(() => IPAddress.Loopback.Equals(output.CurrentAddress) && _light.Commands.Contains("colorwc"), 5000),
            $"expected prompt resume relocation without waiting 10 min SilenceBeforeRelocate; addr={output.CurrentAddress}, commands=[{string.Join(",", _light.Commands)}]");
    }

    [Fact]
    public async Task PtRealOutput_MidSessionRelocation_SendsStartupCommandsResetsSchedulerAndRepaintsStaticScene()
    {
        var ct = TestContext.Current.CancellationToken;
        var device = new DeviceConfig
        {
            Address = "127.0.0.2",
            LanDeviceId = FakeGoveeLanDevice.DefaultDeviceId,
            SegmentCount = 4,
            LanMode = LanStreamMode.PtRealSegments,
            TurnOnWhenSyncStarts = true,
        };
        await using var output = new LanLightOutput(device, _client, NullLog.Instance)
        {
            SilenceBeforeRelocatePeriod = TimeSpan.FromMilliseconds(100),
            RelocatePeriod = TimeSpan.FromMilliseconds(100),
            SlowKeepAliveInterval = TimeSpan.FromSeconds(10),
        };
        output.Start();

        Assert.True(SpinWait.SpinUntil(() => output.State == OutputState.Running, 10_000));

        Rgb[] colors = [new(255, 0, 0), new(0, 255, 0), new(0, 0, 255), new(255, 255, 0)];
        output.Submit(colors);
        await Task.Delay(150, ct);

        _client.ExtraScanTargets = [IPAddress.Loopback];
        Assert.True(
            await PumpUntil(output, colors, () => ApplyPtRealFrames(_light.PtRealFrames, 4).SequenceEqual(colors), TimeSpan.FromSeconds(5)),
            $"expected immediate PtRealSegments repaint after relocation; packets={_light.PtRealFrames.Count}, commands=[{string.Join(",", _light.Commands)}], addr={output.CurrentAddress}");

        Assert.Equal(IPAddress.Loopback, output.CurrentAddress);
        var commands = _light.Commands.ToArray();
        var turnIndex = Array.IndexOf(commands, "turn");
        var brightnessIndex = Array.IndexOf(commands, "brightness");
        var ptRealIndex = Array.IndexOf(commands, "ptReal");
        Assert.True(turnIndex >= 0, "expected turn command on relocation");
        Assert.True(brightnessIndex >= 0, "expected brightness command on relocation");
        Assert.True(ptRealIndex > turnIndex && ptRealIndex > brightnessIndex,
            $"expected turn ({turnIndex}) and brightness ({brightnessIndex}) before ptReal ({ptRealIndex})");
    }

    [Fact]
    public async Task LearnDeviceId_RejectsMismatchedSkuAndLogsWarning()
    {
        using var log = new MemoryLog();
        var device = new DeviceConfig
        {
            Address = "127.0.0.1",
            Sku = "H6008",
            SegmentCount = 1,
            LanMode = LanStreamMode.ColorWc,
            TurnOnWhenSyncStarts = false,
        };
        await using var output = new LanLightOutput(device, _client, log);
        output.Start();

        Assert.True(
            SpinWait.SpinUntil(
                () => log.Snapshot().Any(e => e.Level == LogLevel.Warning && e.Message.Contains("127.0.0.1", StringComparison.Ordinal)),
                5_000),
            "expected SKU mismatch warning to be logged");

        var warning = Assert.Single(
            log.Snapshot(),
            e => e.Level == LogLevel.Warning && e.Message.Contains("127.0.0.1", StringComparison.Ordinal));
        Assert.Contains("H6008", warning.Message, StringComparison.Ordinal);
        Assert.Contains("H6056", warning.Message, StringComparison.Ordinal);
        Assert.Null(output.LearnedDeviceId);
    }

    [Fact]
    public async Task LearnDeviceId_AcceptsCaseInsensitiveAndTrimmedSku()
    {
        var replyPort = FreeUdpPort();
        const string expectedId = "11:22:33:44:55:66:77:88";
        using var light = new FakeGoveeLanDevice(replyPort, sku: " H6056 ", deviceId: expectedId);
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
            Sku = "  h6056  ",
            SegmentCount = 1,
            LanMode = LanStreamMode.ColorWc,
            TurnOnWhenSyncStarts = false,
        };
        await using var output = new LanLightOutput(device, client, NullLog.Instance);
        output.Start();

        Assert.True(SpinWait.SpinUntil(() => output.LearnedDeviceId is not null, 5_000), "expected device id to be learned");
        Assert.Equal(expectedId, output.LearnedDeviceId);
    }

    [Fact]
    public async Task LearnDeviceId_AllowsEmptyConfiguredOrProbedSku()
    {
        // Empty configured Device.Sku falls back to learning from a light that reports a SKU.
        var deviceWithoutSku = new DeviceConfig
        {
            Address = "127.0.0.1",
            Sku = "",
            SegmentCount = 1,
            LanMode = LanStreamMode.ColorWc,
            TurnOnWhenSyncStarts = false,
        };
        await using (var output = new LanLightOutput(deviceWithoutSku, _client, NullLog.Instance))
        {
            output.Start();
            Assert.True(SpinWait.SpinUntil(() => output.LearnedDeviceId is not null, 5_000), "expected learning when configured SKU is empty");
            Assert.Equal(FakeGoveeLanDevice.DefaultDeviceId, output.LearnedDeviceId);
        }

        // Blank (whitespace-only) probed info.Sku passes GoveeLanClient's loopback filter and falls back to learning even when Device.Sku is configured.
        var replyPort = FreeUdpPort();
        const string expectedId = "22:33:44:55:66:77:88:99";
        using var lightWithBlankSku = new FakeGoveeLanDevice(replyPort, sku: "   ", deviceId: expectedId);
        using var client = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            CommandPort = lightWithBlankSku.CommandPort,
            ScanPort = lightWithBlankSku.ScanPort,
            ListenPort = replyPort,
            UseMulticast = false,
            UseBroadcast = false,
        });
        var deviceWithSku = new DeviceConfig
        {
            Address = "127.0.0.1",
            Sku = "H6056",
            SegmentCount = 1,
            LanMode = LanStreamMode.ColorWc,
            TurnOnWhenSyncStarts = false,
        };
        await using (var output = new LanLightOutput(deviceWithSku, client, NullLog.Instance))
        {
            output.Start();
            Assert.True(SpinWait.SpinUntil(() => output.LearnedDeviceId is not null, 5_000), "expected learning when probed SKU is empty");
            Assert.Equal(expectedId, output.LearnedDeviceId);
        }
    }

    [Fact]
    public async Task LearnDeviceId_IgnoresWhitespaceDeviceId()
    {
        var ct = TestContext.Current.CancellationToken;
        var replyPort = FreeUdpPort();
        using var light = new FakeGoveeLanDevice(replyPort, sku: "H6056", deviceId: "   ");
        using var client = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            CommandPort = light.CommandPort,
            ScanPort = light.ScanPort,
            ListenPort = replyPort,
            UseMulticast = false,
            UseBroadcast = false,
        });
        var discovered = new TaskCompletionSource<LanDeviceInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.DeviceDiscovered += info => discovered.TrySetResult(info);

        var device = new DeviceConfig
        {
            Address = "127.0.0.1",
            Sku = "H6056",
            SegmentCount = 1,
            LanMode = LanStreamMode.ColorWc,
            TurnOnWhenSyncStarts = false,
        };
        await using var output = new LanLightOutput(device, client, NullLog.Instance);
        output.Start();

        await discovered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await Task.Delay(100, ct);
        Assert.Null(output.LearnedDeviceId);
    }

    [Fact]
    public void SegmentScheduler_HasDirtySegments_IgnoresRefreshInterval()
    {
        var scheduler = new SegmentScheduler(4) { RefreshSeconds = 1.0 };
        var updates = new SegmentUpdate[4];
        Rgb[] targets = [new(255, 0, 0), new(0, 255, 0), new(0, 0, 255), new(255, 255, 0)];

        Assert.True(scheduler.HasDirtySegments(targets));

        // Partial plan (budget 1) leaves remaining segments dirty.
        Assert.Equal(1, scheduler.Plan(targets, 1, 0.0, updates));
        Assert.True(scheduler.HasDirtySegments(targets));

        // Drain the rest: no dirty segments remain, even within ChangeThreshold or after RefreshSeconds.
        scheduler.Plan(targets, 4, 0.0, updates);
        Assert.False(scheduler.HasDirtySegments(targets));
        Assert.False(scheduler.HasDirtySegments([new(253, 0, 0), new(0, 255, 0), new(0, 0, 255), new(255, 255, 0)]));

        // Even when RefreshSeconds has elapsed and Plan would emit a refresh packet, HasDirtySegments stays false.
        Assert.Equal(1, scheduler.Plan(targets, 1, 5.0, updates));
        Assert.False(scheduler.HasDirtySegments(targets));

        // Changing a segment beyond ChangeThreshold or calling Reset makes it dirty again.
        Assert.True(scheduler.HasDirtySegments([new(240, 0, 0), new(0, 255, 0), new(0, 0, 255), new(255, 255, 0)]));
        scheduler.Reset();
        Assert.True(scheduler.HasDirtySegments(targets));
    }

    [Fact]
    public async Task RazerOutput_HealthyStartup_DoesNotDuplicatePrepareOrArm()
    {
        var ct = TestContext.Current.CancellationToken;
        var device = new DeviceConfig
        {
            Address = "127.0.0.1",
            SegmentCount = 2,
            LanMode = LanStreamMode.Razer,
            TurnOnWhenSyncStarts = true,
            RazerStartDelayMs = 0,
        };
        await using var output = new LanLightOutput(device, _client, NullLog.Instance)
        {
            StartReplyTimeoutDuration = TimeSpan.FromMilliseconds(300),
            AlivePollPeriod = TimeSpan.FromMilliseconds(200),
        };
        output.Start();
        output.Submit([new Rgb(100, 200, 50), new Rgb(50, 100, 200)]);

        Assert.True(SpinWait.SpinUntil(() => !_light.RazerFrames.IsEmpty && _light.Commands.Contains("devStatus"), 5000));
        await Task.Delay(250, ct);

        Assert.Equal(1, _light.TurnValues.Count(v => v));
        Assert.Equal(1, _light.BrightnessValues.Count(b => b == 100));
        Assert.Equal(3, _light.RazerEnables);
    }

    [Fact]
    public async Task RazerOutput_SameIpOfflineAtStartRecovery_RePreparesArmsAndRepaints()
    {
        var ct = TestContext.Current.CancellationToken;
        _light.AnswerDevStatus = false;
        _light.AnswerStatus = false;

        var device = new DeviceConfig
        {
            Address = "127.0.0.1",
            SegmentCount = 2,
            LanMode = LanStreamMode.Razer,
            TurnOnWhenSyncStarts = true,
            RazerStartDelayMs = 0,
        };
        await using var output = new LanLightOutput(device, _client, NullLog.Instance)
        {
            StartReplyTimeoutDuration = TimeSpan.FromMilliseconds(150),
            PollReplyTimeoutDuration = TimeSpan.FromMilliseconds(150),
            QuickPollPeriod = TimeSpan.FromMilliseconds(150),
            StatusPollPeriod = TimeSpan.FromMilliseconds(200),
            RazerKeepAliveInterval = TimeSpan.FromSeconds(10),
        };
        output.Start();

        Rgb[] colors = [new(210, 40, 20), new(20, 40, 210)];
        output.Submit(colors);
        Assert.True(SpinWait.SpinUntil(() => output.State == OutputState.Running && _light.Commands.Contains("devStatus"), 5000));
        await Task.Delay(250, ct);

        var turnsBefore = _light.TurnValues.Count(v => v);
        var enablesBefore = _light.RazerEnables;
        var framesBefore = _light.RazerFrames.Count;

        // Light comes back online at the same IP (e.g. power-cycled with same DHCP lease).
        _light.RazerArmed = false;
        _light.DevStatusOn = false;
        _light.DevStatusBrightness = 40;
        _light.AnswerDevStatus = true;
        _light.AnswerStatus = true;

        Assert.True(
            SpinWait.SpinUntil(
                () => _light.TurnValues.Count(v => v) > turnsBefore &&
                      _light.RazerEnables >= enablesBefore + 3 &&
                      _light.RazerFrames.Count > framesBefore &&
                      _light.DevStatusOn &&
                      _light.DevStatusBrightness == 100,
                5000),
            $"Expected same-IP recovery prepare+arm+repaint; turns={_light.TurnValues.Count(v => v)}, enables={_light.RazerEnables}, frames={_light.RazerFrames.Count}, on={_light.DevStatusOn}, b={_light.DevStatusBrightness}");
    }

    [Fact]
    public async Task ColorWcOutput_DevStatusDetectsPoweredOffOrDimmed_AndRespectsNativeKelvinDimming()
    {
        var ct = TestContext.Current.CancellationToken;
        var device = new DeviceConfig
        {
            Address = "127.0.0.1",
            SegmentCount = 1,
            LanMode = LanStreamMode.ColorWc,
            TurnOnWhenSyncStarts = true,
        };
        await using var output = new LanLightOutput(device, _client, NullLog.Instance)
        {
            StartReplyTimeoutDuration = TimeSpan.FromMilliseconds(200),
            AlivePollPeriod = TimeSpan.FromMilliseconds(150),
            PollReplyTimeoutDuration = TimeSpan.FromMilliseconds(150),
            SlowKeepAliveInterval = TimeSpan.FromSeconds(10),
        };
        output.Start();
        output.Submit([new Rgb(180, 90, 40)]);
        Assert.True(SpinWait.SpinUntil(() => !_light.ColorWcFrames.IsEmpty && _light.DevStatusBrightness == 100, 5000));

        // External app dims the light to 35%: devStatus repair must restore brightness 100 and repaint.
        var framesBeforeRepair = _light.ColorWcFrames.Count;
        _light.DevStatusBrightness = 35;
        Assert.True(
            SpinWait.SpinUntil(() => _light.DevStatusBrightness == 100 && _light.ColorWcFrames.Count > framesBeforeRepair, 5000),
            $"Expected devStatus dimmed repair; brightness={_light.DevStatusBrightness}, frames={_light.ColorWcFrames.Count}");

        // Switch to native Kelvin at 45% brightness: devStatus reporting 45% must NOT overwrite hardware brightness to 100%.
        output.Submit([Rgb.Black], kelvin: 4000, brightnessPercent: 45);
        Assert.True(SpinWait.SpinUntil(() => _light.DevStatusBrightness == 45, 5000));
        var brightness100Count = _light.BrightnessValues.Count(b => b == 100);
        await Task.Delay(400, ct);
        Assert.Equal(45, _light.DevStatusBrightness);
        Assert.Equal(brightness100Count, _light.BrightnessValues.Count(b => b == 100));

        // If externally powered off while in Kelvin mode, devStatus still turns it back on and repaints Kelvin.
        _light.DevStatusOn = false;
        Assert.True(
            SpinWait.SpinUntil(() => _light.DevStatusOn, 5000),
            "Expected devStatus power-off repair even in native Kelvin mode.");
    }

    [Fact]
    public async Task PtRealOutput_UsesPerceptualDarkFades_AndPollsFreshFramesDuringDrain()
    {
        var device = new DeviceConfig
        {
            Address = "127.0.0.1",
            SegmentCount = 2,
            LanMode = LanStreamMode.PtRealSegments,
            TurnOnWhenSyncStarts = false,
            MaxFps = 60,
        };
        await using var output = new LanLightOutput(device, _client, NullLog.Instance)
        {
            SlowKeepAliveInterval = TimeSpan.FromSeconds(10),
        };
        output.Start();

        // Initial dark frame (peak 10): 2-step dark fade (10 -> 8) has raw distance 2 (< ChangeThreshold 3)
        // but perceptual distance > 3, so it MUST transmit when UsePerceptualDistance is enabled.
        Rgb[] initial = [new(10, 10, 10), new(10, 10, 10)];
        output.Submit(initial);
        Assert.True(SpinWait.SpinUntil(() => ApplyPtRealFrames(_light.PtRealFrames, 2).SequenceEqual(initial), 5000));

        var countAfterInitial = _light.PtRealFrames.Count;
        Rgb[] darkFade = [new(8, 8, 8), new(8, 8, 8)];
        output.Submit(darkFade);
        Assert.True(
            SpinWait.SpinUntil(() => _light.PtRealFrames.Count > countAfterInitial && ApplyPtRealFrames(_light.PtRealFrames, 2).SequenceEqual(darkFade), 5000),
            "Expected 2-step dark fade below peak 48 to transmit under perceptual PtReal scheduling.");
    }

    private static Rgb[] ApplyPtRealFrames(IEnumerable<byte[]> frames, int segmentCount)
    {
        var shown = new Rgb[segmentCount];
        foreach (var frame in frames)
        {
            var mask = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(12, 4));
            var color = new Rgb(frame[4], frame[5], frame[6]);
            for (var i = 0; i < segmentCount; i++)
            {
                if ((mask & (1u << i)) != 0)
                {
                    shown[i] = color;
                }
            }
        }

        return shown;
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
    public async Task Segments_PlainLight_ReceivesPowerBrightnessAndMaskedColours()
    {
        var link = new FakeBleLink();
        var device = new DeviceConfig { Transport = TransportKind.Ble, Address = "A4:C1:38:11:22:33", SegmentCount = 4, BleMode = BleStreamMode.Segments };
        await using var output = new BleLightOutput(device, link, NullLog.Instance);
        output.Start();
        Rgb[] colors = [new(255, 0, 0), new(255, 0, 0), new(0, 255, 0), new(0, 0, 255)];
        Assert.True(await LanTransportTests.PumpUntil(output, colors, () => link.Frames.Count >= 6));
        var frames = link.Frames.ToArray();
        Assert.Equal(GoveeBle.Power(true), frames[0]);
        Assert.Equal(GoveeBle.Brightness(100), frames[1]);

        // The first colour covers every segment (nothing is known about the light yet), followed once by the
        // post-colour brightness re-send, then the remaining segment updates.
        Assert.Equal(GoveeBle.SegmentColor(new Rgb(255, 0, 0), 0b1111), frames[2]);
        Assert.Equal(GoveeBle.Brightness(100), frames[3]);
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

    [Fact]
    public async Task SingleColourAlt_H6008_AllowsOneStepDarkFades()
    {
        var link = new FakeBleLink();
        var device = new DeviceConfig
        {
            Sku = "H6008",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:11:22:33",
            SegmentCount = 1,
            BleMode = BleStreamMode.SingleColorAlt,
            TurnOnWhenSyncStarts = false,
        };
        await using var output = new BleLightOutput(device, link, NullLog.Instance);
        output.Start();
        var first = new Rgb(10, 10, 10);
        var firstFrame = GoveeBle.ManualColor(first, GoveeBle.ModeManualAlt);
        Assert.True(await LanTransportTests.PumpUntil(output, [first], () => link.Frames.Any(f => f.SequenceEqual(firstFrame))));

        var faded = new Rgb(9, 9, 9);
        var fadedFrame = GoveeBle.ManualColor(faded, GoveeBle.ModeManualAlt);
        Assert.True(await LanTransportTests.PumpUntil(output, [faded], () => link.Frames.Any(f => f.SequenceEqual(fadedFrame))));
    }

    [Fact]
    public async Task DreamViewOverBluetooth_MixesTheWholeLightIntoTheColoursThatFit()
    {
        // A 20-byte write holds 4 colours, so 12 segments are mixed down 3 to a colour, rather than cut to the first 4.
        var link = new FakeBleLink { MaxWriteLength = 20 };
        var device = new DeviceConfig
        {
            Transport = TransportKind.Ble, Address = "A4:C1:38:11:22:33", SegmentCount = 12,
            BleMode = BleStreamMode.RazerExperimental, TurnOnWhenSyncStarts = false,
        };
        await using var output = new BleLightOutput(device, link, NullLog.Instance);
        output.Start();
        Rgb red = new(255, 0, 0), blue = new(0, 0, 255);
        Rgb[] colors = [red, red, red, red, red, red, blue, blue, blue, blue, blue, blue];
        Assert.True(await LanTransportTests.PumpUntil(output, colors, () => link.Frames.Count >= 2));
        var frames = link.Frames.ToArray();
        Assert.Equal(GoveeRazer.Enable.ToArray(), frames[0]);
        Assert.Equal(GoveeRazer.Frame([red, red, blue, blue], gradient: false), frames[1]);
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
        Assert.True(await LanTransportTests.PumpUntil(output, colors, () => link.Frames.Count >= 4, TimeSpan.FromSeconds(10)));
        var frames = link.Frames.ToArray();
        Assert.Equal(GoveeBle.Power(true), frames[0]);
        Assert.Equal(GoveeBle.Brightness(100), frames[1]);
        Assert.Equal(GoveeBle.SegmentColor(new Rgb(1, 2, 3), 0b11), frames[2]);
        Assert.Equal(GoveeBle.Brightness(100), frames[3]);
        Assert.EndsWith("(encrypted)", output.Status);
    }

    [Theory]
    [InlineData("rejected")]
    [InlineData("malformed")]
    [InlineData("undecryptable")]
    public async Task EncryptedLight_FallsBackTo12ByteTag_When16ByteReplyFailsToParse(string failureKind)
    {
        byte[] unsupportedReply = failureKind switch
        {
            "rejected" => [0xE7, 0x11, 0x01],
            "malformed" => [0xE7, 0x11, 0x00, 0x01],
            "undecryptable" => CorruptTag(GoveeBleCrypto.BuildHandshakeResponse(new byte[12], new byte[8], new byte[11], GoveeBleCrypto.DefaultTagLength)),
            _ => throw new ArgumentOutOfRangeException(nameof(failureKind)),
        };

        var link = new FakeBleLink { Encrypted = true, AcceptTagLength = 12, UnsupportedTagReply = unsupportedReply };
        var device = new DeviceConfig { Transport = TransportKind.Ble, Address = "A4:C1:38:11:22:33", SegmentCount = 2, BleMode = BleStreamMode.Segments };
        await using var output = new BleLightOutput(device, link, NullLog.Instance);
        output.Start();
        Rgb[] colors = [new(1, 2, 3), new(1, 2, 3)];
        Assert.True(await LanTransportTests.PumpUntil(output, colors, () => link.Frames.Count >= 4, TimeSpan.FromSeconds(5)));
        Assert.Equal([16, 12], link.HandshakeTagLengths.ToArray());
        var frames = link.Frames.ToArray();
        Assert.Equal(GoveeBle.Power(true), frames[0]);
        Assert.Equal(GoveeBle.Brightness(100), frames[1]);
        Assert.Equal(GoveeBle.SegmentColor(new Rgb(1, 2, 3), 0b11), frames[2]);
        Assert.Equal(GoveeBle.Brightness(100), frames[3]);
        Assert.EndsWith("(encrypted)", output.Status);

        static byte[] CorruptTag(byte[] response)
        {
            response[^1] ^= 0xFF;
            return response;
        }
    }

    [Fact]
    public async Task EncryptedLight_RejectingBothTagLengths_SurfacesRejectionError()
    {
        var link = new FakeBleLink
        {
            Encrypted = true,
            AcceptTagLength = 0,
            UnsupportedTagReply = [0xE7, 0x11, 0x02],
        };
        var device = new DeviceConfig { Transport = TransportKind.Ble, Address = "A4:C1:38:11:22:33", SegmentCount = 2, BleMode = BleStreamMode.Segments };
        await using var output = new BleLightOutput(device, link, NullLog.Instance);
        output.Start();
        Rgb[] colors = [new(1, 2, 3), new(1, 2, 3)];
        Assert.True(await LanTransportTests.PumpUntil(output, colors, () => output.State == OutputState.Retrying, TimeSpan.FromSeconds(5)));
        Assert.Equal([16, 12], link.HandshakeTagLengths.Take(2).ToArray());
        Assert.Contains("The light rejected the handshake (status 0x02).", output.Status);
        Assert.DoesNotContain("did not answer", output.Status);
        Assert.Empty(link.Frames);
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
        config.Color = new ColorSettings { Saturation = 1, Gamma = 1, SmoothingMs = 0, BlackThreshold = 0, ChromaWeight = 0f, SpatialBlend = 0f, EdgeInset = 0f };
        config.Devices.Add(new DeviceConfig
        {
            Name = "Bar",
            Address = "127.0.0.1",
            SegmentCount = 2,
            RazerStartDelayMs = 0,
            Runs = [new SegmentRun { Start = 0, Count = 2, Edge = EdgePreset.FullScreen }],
        });

        var snapshots = 0;
        await using var engine = new SyncEngine(FakeScreenCaptureProvider.Split(initialSequence: 0), new LightOutputFactory(_client, null, NullLog.Instance), NullLog.Instance);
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
    public async Task GroupedSegments_ShowOneColourFromTheirCombinedArea()
    {
        var config = TwoSegmentConfig();
        var device = config.Devices[0];
        device.SegmentCount = 4;
        device.Runs = [new SegmentRun { Start = 0, Count = 4, Edge = EdgePreset.FullScreen }];

        await using var engine = new SyncEngine(FakeScreenCaptureProvider.Split(initialSequence: 0), new LightOutputFactory(_client, null, NullLog.Instance), NullLog.Instance);
        engine.Start(config);
        Rgb red = new(255, 0, 0), blue = new(0, 0, 255);
        Assert.NotNull(await _light.WaitForRazerFrameAsync(f => f.SequenceEqual([red, red, blue, blue]), TimeSpan.FromSeconds(5)));

        // Segments 2 and 3 act as one: half red and half blue light mix to purple, and both show it. Applies live.
        SegmentGroups.Combine(device.Groups, 1, 2);
        engine.UpdateConfig(config);
        Rgb purple = new(188, 0, 188);
        Assert.NotNull(await _light.WaitForRazerFrameAsync(f => f.SequenceEqual([red, purple, purple, blue]), TimeSpan.FromSeconds(5)));
        Assert.Equal(3, _light.RazerEnables);
    }

    [Theory]
    [InlineData(0.25f)]
    [InlineData(0.50f)]
    public async Task GroupedSegments_WithSpatialBlend_ContiguousGroupIsSymmetricAcrossMembers(float spatialBlend)
    {
        var config = TwoSegmentConfig();
        config.Color.SpatialBlend = spatialBlend;
        var device = config.Devices[0];
        device.SegmentCount = 4;
        device.Runs = [new SegmentRun { Start = 0, Count = 4, Edge = EdgePreset.FullScreen }];
        SegmentGroups.Combine(device.Groups, 1, 2);

        await using var engine = new SyncEngine(FakeScreenCaptureProvider.Split(initialSequence: 0), new LightOutputFactory(_client, null, NullLog.Instance), NullLog.Instance);
        engine.Start(config);

        var normal = await _light.WaitForRazerFrameAsync(f => f.Length == 4 && f[0].R > f[0].B && f[3].B > f[3].R, TimeSpan.FromSeconds(5));
        Assert.NotNull(normal);
        Assert.Equal(normal[1], normal[2]);

        // Reversing the symmetric split screen swaps left/right neighbours; the group's colour must remain identical
        // (no one-sided leader contamination from the preceding neighbour).
        device.Runs[0].Reverse = true;
        engine.UpdateConfig(config);

        var reversed = await _light.WaitForRazerFrameAsync(f => f.Length == 4 && f[0].B > f[0].R && f[3].R > f[3].B, TimeSpan.FromSeconds(5));
        Assert.NotNull(reversed);
        Assert.Equal(reversed[1], reversed[2]);
        Assert.Equal(normal[1], reversed[1]);
    }

    [Theory]
    [InlineData(0.25f)]
    [InlineData(0.50f)]
    public async Task GroupedSegments_WithSpatialBlend_NonContiguousGroupIsSymmetricAcrossMembers(float spatialBlend)
    {
        var config = TwoSegmentConfig();
        config.Color.SpatialBlend = spatialBlend;
        var device = config.Devices[0];
        device.SegmentCount = 6;
        device.Runs = [new SegmentRun { Start = 0, Count = 6, Edge = EdgePreset.FullScreen }];
        SegmentGroups.Merge(device.Groups, [1, 4]);

        await using var engine = new SyncEngine(FakeScreenCaptureProvider.Split(initialSequence: 0), new LightOutputFactory(_client, null, NullLog.Instance), NullLog.Instance);
        engine.Start(config);

        var normal = await _light.WaitForRazerFrameAsync(f => f.Length == 6 && f[0].R > f[0].B && f[5].B > f[5].R, TimeSpan.FromSeconds(5));
        Assert.NotNull(normal);
        Assert.Equal(normal[1], normal[4]);

        // Reversing the symmetric split screen swaps the ungrouped neighbours around segments 1 and 4;
        // both members must still match each other and produce the same group colour.
        device.Runs[0].Reverse = true;
        engine.UpdateConfig(config);

        var reversed = await _light.WaitForRazerFrameAsync(f => f.Length == 6 && f[0].B > f[0].R && f[5].R > f[5].B, TimeSpan.FromSeconds(5));
        Assert.NotNull(reversed);
        Assert.Equal(reversed[1], reversed[4]);
        Assert.Equal(normal[1], reversed[1]);
    }

    [Fact]
    public async Task StillScreen_IsNotResentEveryFrame_ButKeptAlive()
    {
        var config = TwoSegmentConfig();
        await using var engine = new SyncEngine(FakeScreenCaptureProvider.Split(initialSequence: 0), new LightOutputFactory(_client, null, NullLog.Instance), NullLog.Instance);
        engine.Start(config);
        await _light.WaitForRazerFrameAsync(f => f.Length == 2, TimeSpan.FromSeconds(5));

        // The engine runs at 30 fps. Unchanged colours go out a couple more times, then only the light's 1 s keep-alive.
        await Task.Delay(500, TestContext.Current.CancellationToken);
        var before = _light.RazerFrames.Count;
        await Task.Delay(1500, TestContext.Current.CancellationToken);
        Assert.InRange(_light.RazerFrames.Count - before, 1, 4);
    }

    [Fact]
    public async Task ChangingScreen_IsSentEveryFrame()
    {
        // Time only moves on once the light has the newest colours or its output holds them back until their slot, so a
        // busy machine can't cost frames.
        var screen = FakeScreenCapture.Split(alternate: true, initialSequence: 0);
        var clock = new SimulatedClock();
        var start = clock.GetTimestamp();
        var firstSecond = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        bool OutputIsDone()
        {
            var left = screen.ShowsAlternate ? new Rgb(0, 0, 255) : new Rgb(255, 0, 0);
            return clock.Armed > 0 || (_light.RazerFrames.LastOrDefault() is { Length: 2 } shown && shown[0] == left);
        }

        void SleepSimulated(TimeSpan delay)
        {
            var end = clock.GetTimestamp() + delay.Ticks;
            while (!firstSecond.Task.IsCompleted && clock.GetTimestamp() < end)
            {
                if (!SpinWait.SpinUntil(OutputIsDone, TimeSpan.FromSeconds(30)))
                {
                    firstSecond.TrySetException(new TimeoutException($"A change never reached the light, after {_light.RazerFrames.Count} frames."));
                    return;
                }

                clock.Move(TimeSpan.FromTicks(Math.Min(TimeSpan.TicksPerMillisecond, end - clock.GetTimestamp())));
                clock.FireDue();
                if (clock.GetElapsedTime(start) >= TimeSpan.FromSeconds(1))
                {
                    firstSecond.TrySetResult(_light.RazerFrames.Count);
                }
            }

            if (firstSecond.Task.IsCompleted)
            {
                Thread.Sleep(delay);
            }
        }

        await using var engine = new SyncEngine(
            new FakeScreenCaptureProvider(_ => screen),
            device => new LanLightOutput(device, _client, NullLog.Instance) { TimeProvider = clock },
            NullLog.Instance)
        {
            TimeProvider = clock,
            Sleep = SleepSimulated,
        };
        engine.Start(TwoSegmentConfig());
        var frames = await firstSecond.Task.WaitAsync(TimeSpan.FromMinutes(3), TestContext.Current.CancellationToken);
        Assert.True(frames >= 15, $"only {frames} frames in a second");
    }

    [Fact]
    public async Task Snapshots_CarryFramesOnlyWhilePreviewsAreWanted()
    {
        var config = TwoSegmentConfig();
        config.Devices.Clear();
        await using var engine = new SyncEngine(FakeScreenCaptureProvider.Split(initialSequence: 0), new LightOutputFactory(_client, null, NullLog.Instance), NullLog.Instance);
        EngineSnapshot? latest = null;
        engine.SnapshotReady += s => Volatile.Write(ref latest, s);
        engine.PreviewFrames = false;
        engine.Start(config);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref latest) is not null, 3000));
        Assert.Null(Volatile.Read(ref latest)!.Frame);

        engine.PreviewFrames = true;
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref latest)?.Frame is not null, 3000));
        Assert.Equal("split", Volatile.Read(ref latest)!.CaptureDescription);
    }

    [Fact]
    public async Task Preview_frames_given_back_are_reused_and_hold_the_new_screen()
    {
        var config = TwoSegmentConfig();
        config.Devices.Clear();
        await using var engine = new SyncEngine(FakeScreenCaptureProvider.Split(alternate: true, initialSequence: 0), new LightOutputFactory(_client, null, NullLog.Instance), NullLog.Instance);
        var given = new HashSet<byte[]>(ReferenceEqualityComparer.Instance);
        int fresh = 0, reused = 0, wrong = 0;
        engine.SnapshotReady += s =>
        {
            if (s.Frame is not { } frame)
            {
                return;
            }

            // Every copy shows a whole split screen (red|blue or blue|red), whichever buffer it landed in.
            var left = ReadPixel(frame, 0, 0);
            var right = ReadPixel(frame, frame.Width - 1, 0);
            if (!((left == new Rgb(255, 0, 0) && right == new Rgb(0, 0, 255)) || (left == new Rgb(0, 0, 255) && right == new Rgb(255, 0, 0))))
            {
                Interlocked.Increment(ref wrong);
            }

            Interlocked.Increment(ref given.Add(frame.Bgra) ? ref fresh : ref reused);
            engine.ReturnPreviewFrame(frame);
            engine.ReturnPreviewFrame(frame);
        };

        engine.Start(config);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref reused) >= 5, 5000), "Returned frames weren't reused.");
        await engine.StopAsync();

        // Given back straight away (twice, which is harmless), one buffer serves every snapshot.
        Assert.Equal(1, Volatile.Read(ref fresh));
        Assert.Equal(0, Volatile.Read(ref wrong));
        engine.ReturnPreviewFrame(null);
    }

    [Fact]
    public async Task BluetoothDeviceWithoutPlatform_IsReportedUnavailable()
    {
        var config = new AppConfig();
        config.Devices.Add(new DeviceConfig { Transport = TransportKind.Ble, Address = "A4:C1:38:00:00:01", Runs = [new SegmentRun()] });
        await using var engine = new SyncEngine(FakeScreenCaptureProvider.Split(initialSequence: 0), new LightOutputFactory(_client, null, NullLog.Instance), NullLog.Instance);
        engine.Start(config);
        var output = Assert.Single(engine.Outputs);
        Assert.Equal(OutputState.Unavailable, output.State);
    }

    public void Dispose()
    {
        _client.Dispose();
        _light.Dispose();
    }

    private static AppConfig TwoSegmentConfig()
    {
        var config = new AppConfig();
        config.Capture.Backend = CaptureBackendKind.TestRainbow;
        config.Capture.TargetFps = 30;
        config.Color = new ColorSettings { Saturation = 1, Gamma = 1, SmoothingMs = 0, BlackThreshold = 0, ChromaWeight = 0f, SpatialBlend = 0f, EdgeInset = 0f };
        config.Devices.Add(new DeviceConfig
        {
            Name = "Bar",
            Address = "127.0.0.1",
            SegmentCount = 2,
            RazerStartDelayMs = 0,
            MaxFps = 60,
            Runs = [new SegmentRun { Start = 0, Count = 2, Edge = EdgePreset.FullScreen }],
        });
        return config;
    }

    private static Rgb ReadPixel(ScreenFrame frame, int x, int y)
    {
        var i = ((y * frame.Width) + x) * 4;
        return new Rgb(frame.Bgra[i + 2], frame.Bgra[i + 1], frame.Bgra[i]);
    }
}

public class LightOutputBaseTests
{
    [Fact]
    public async Task Reconnect_StartsWithTheLastColours_WithoutANewSubmit()
    {
        await using var output = new DroppingOutput(new DeviceConfig { Name = "Flaky" });
        output.Start();
        output.Submit([new Rgb(12, 34, 56)]);

        // The first session takes the colours and drops; the next one must get them again, though nothing new arrived.
        Assert.True(SpinWait.SpinUntil(() => output.Received.Count >= 2, 5000), $"sessions got {output.Received.Count} frame(s)");
        Assert.All(output.Received, f => Assert.Equal(new Rgb(12, 34, 56), Assert.Single(f)));
    }

    [Fact]
    public async Task TryTakeFrame_DrainsStaleSignal_SoNextWaitForFrameBlocksForFullTimeout()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var output = new ProbeOutput(new DeviceConfig { Name = "Probe" });

        // Burst of submits leaves _hasPending == true and _frameSignal.CurrentCount == 1.
        output.Submit([new Rgb(1, 2, 3)]);
        output.Submit([new Rgb(4, 5, 6)]);
        Assert.Equal(1, output.FrameSignalCount);

        // Fast path in WaitForFrameAsync returns immediately without consuming _frameSignal.
        Assert.True(await output.WaitAsync(TimeSpan.FromSeconds(1), ct));

        // TryTakeFrame consumes the frame and drains the stale permit atomically.
        var frame = Array.Empty<Rgb>();
        Assert.True(output.Take(ref frame));
        Assert.Equal(new Rgb(4, 5, 6), Assert.Single(frame));
        Assert.Equal(0, output.FrameSignalCount);

        // Subsequent WaitForFrameAsync with no new Submit must block for the full timeout and return false.
        var timeout = TimeSpan.FromMilliseconds(200);
        var sw = Stopwatch.StartNew();
        var got = await output.WaitAsync(timeout, ct);
        sw.Stop();

        Assert.False(got);
        Assert.True(sw.Elapsed >= TimeSpan.FromMilliseconds(150), $"expected full timeout wait, returned in {sw.Elapsed.TotalMilliseconds:0} ms");
    }

    [Fact]
    public async Task OfferLatestFrame_ReturnsImmediatelyFromWaitForFrame_AndTryTakeFrameDoesNotBlock()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var output = new OfferProbeOutput(new DeviceConfig { Name = "OfferProbe" });

        // Submit and take a frame on session 1 so _frameSignal is drained, then reconnect so OfferLatestFrame
        // sets _hasPending without releasing _frameSignal.
        output.Submit([new Rgb(7, 8, 9)]);
        output.Start();

        var secondWaitResult = await output.SecondSessionIdleWait.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.True(output.SecondSessionGotOfferedFrame);
        Assert.False(secondWaitResult.GotFrame);
        Assert.True(secondWaitResult.Elapsed >= TimeSpan.FromMilliseconds(150), $"expected full timeout wait after OfferLatestFrame, returned in {secondWaitResult.Elapsed.TotalMilliseconds:0} ms");
    }

    private sealed class ProbeOutput(DeviceConfig device) : LightOutputBase(device, NullLog.Instance)
    {
        public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct) => WaitForFrameAsync(timeout, ct);

        public bool Take(ref Rgb[] buffer) => TryTakeFrame(ref buffer);

        protected override Task RunSessionAsync(CancellationToken ct) => Task.Delay(Timeout.Infinite, ct);
    }

    private sealed class OfferProbeOutput(DeviceConfig device) : LightOutputBase(device, NullLog.Instance)
    {
        private int _sessions;

        public bool SecondSessionGotOfferedFrame { get; private set; }

        public TaskCompletionSource<(bool GotFrame, TimeSpan Elapsed)> SecondSessionIdleWait { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task RunSessionAsync(CancellationToken ct)
        {
            var session = Interlocked.Increment(ref _sessions);
            var frame = Array.Empty<Rgb>();
            if (session == 1)
            {
                if (await WaitForFrameAsync(TimeSpan.FromSeconds(3), ct))
                {
                    TryTakeFrame(ref frame);
                }

                throw new IOException("Trigger reconnect");
            }

            // On session 2, OfferLatestFrame set _hasPending without releasing _frameSignal.
            var gotOffered = await WaitForFrameAsync(TimeSpan.FromMilliseconds(50), ct);
            var tookOffered = gotOffered && TryTakeFrame(ref frame);
            SecondSessionGotOfferedFrame = tookOffered && frame.Length == 1 && frame[0] == new Rgb(7, 8, 9);

            var sw = Stopwatch.StartNew();
            var gotSecond = await WaitForFrameAsync(TimeSpan.FromMilliseconds(200), ct);
            sw.Stop();
            SecondSessionIdleWait.TrySetResult((gotSecond, sw.Elapsed));

            await Task.Delay(Timeout.Infinite, ct);
        }
    }

    private sealed class DroppingOutput(DeviceConfig device) : LightOutputBase(device, NullLog.Instance)
    {
        private int _sessions;

        public System.Collections.Concurrent.ConcurrentQueue<Rgb[]> Received { get; } = new();

        protected override async Task RunSessionAsync(CancellationToken ct)
        {
            var session = Interlocked.Increment(ref _sessions);
            var frame = Array.Empty<Rgb>();
            if (await WaitForFrameAsync(TimeSpan.FromSeconds(3), ct) && TryTakeFrame(ref frame))
            {
                Received.Enqueue(frame);
            }

            if (session == 1)
            {
                throw new IOException("Connection dropped");
            }

            await Task.Delay(Timeout.Infinite, ct);
        }
    }
}
