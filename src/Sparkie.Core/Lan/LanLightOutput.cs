using System.Net;
using Sparkie.Core.Color;
using Sparkie.Core.Devices;
using Sparkie.Core.Lighting;
using Sparkie.Core.Logging;
using Sparkie.Core.Protocol;

namespace Sparkie.Core.Lan;

/// <summary>
/// Streams colours to a Wi-Fi light over Govee's LAN API. Datagrams to the light are spaced out by the
/// client (firmware drops one that arrives right behind another). Razer mode is switched with repeated
/// commands because UDP gives no acknowledgement, and kept on while streaming. A light that goes quiet is
/// looked up by its device id, so a new IP address from the router doesn't end the sync.
/// </summary>
public sealed class LanLightOutput : LightOutputBase
{
    /// <summary>Re-send the last frame this often when the picture is still, so razer mode doesn't time out.</summary>
    private static readonly TimeSpan RazerKeepAlive = TimeSpan.FromSeconds(1);

    /// <summary>Re-send the colour this often in the other modes, in case a datagram was lost.</summary>
    private static readonly TimeSpan SlowKeepAlive = TimeSpan.FromSeconds(10);

    /// <summary>Lights that answer the razer status query are asked this often whether streaming is still on.</summary>
    private static readonly TimeSpan StatusPollInterval = TimeSpan.FromSeconds(5);

    /// <summary>Lights that don't answer it get razer mode switched on again this often (LumiSync re-asserts every 10 s).</summary>
    private static readonly TimeSpan BlindRearmInterval = TimeSpan.FromSeconds(10);

    /// <summary>How often a light is asked for its state when nothing else shows it is still there.</summary>
    private static readonly TimeSpan AlivePollInterval = TimeSpan.FromSeconds(15);

    /// <summary>After a pause this long (PC sleep, stalled app) razer mode is switched on again before the next frame.</summary>
    private static readonly TimeSpan GapRearm = TimeSpan.FromSeconds(5);

    /// <summary>No reply for this long: the light may have a new IP address, so look for it by device id.</summary>
    private static readonly TimeSpan SilenceBeforeRelocate = TimeSpan.FromSeconds(20);

    /// <summary>Minimum time between searches for a light that has gone quiet.</summary>
    private static readonly TimeSpan RelocateInterval = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan StartReplyTimeout = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan PollReplyTimeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan RelocateTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan StartupPollWakeInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>Razer on/off is a single unacknowledged datagram, so it is sent this many times, this far apart.</summary>
    private const int RazerSwitchRepeats = 3;
    private static readonly TimeSpan RazerSwitchGap = TimeSpan.FromMilliseconds(50);

    /// <summary>A light that isn't answering is asked this often instead, so its status clears soon after it does.</summary>
    private static readonly TimeSpan QuickPollInterval = TimeSpan.FromSeconds(2);

    /// <summary>Send latency above this means <see cref="DatagramPacer"/> delayed the datagram behind another command.</summary>
    private static readonly TimeSpan PacerDelayThreshold = TimeSpan.FromMilliseconds(2);

    /// <summary>Consecutive failed UDP sends before triggering immediate recovery probing.</summary>
    private const int ConsecutiveSendFailuresBeforeProbe = 3;

    /// <summary>Unanswered status polls, from a light that never answered one, before deciding it doesn't support the query.</summary>
    private const int UnansweredPollsBeforeGivingUp = 2;

    private const string NotRepliedYet = "Sending (light hasn't replied)";
    private const string StoppedReplying = "Sending (light stopped replying)";

    private readonly GoveeLanClient _lan;
    private readonly long _created;
    private volatile IPAddress? _address;
    private volatile string? _learnedDeviceId;

    public LanLightOutput(DeviceConfig device, GoveeLanClient lan, ILog log)
        : base(device, log)
    {
        _lan = lan;
        _created = TimeProvider.GetTimestamp();
    }

    /// <summary>What frames are spaced and keep-alives are timed with. Waiting for new colours or replies uses the system's clock.</summary>
    internal TimeProvider TimeProvider
    {
        get;
        init
        {
            field = value;
            _created = value.GetTimestamp();
        }
    } = TimeProvider.System;

    private TimeSpan Elapsed => TimeProvider.GetElapsedTime(_created);

    /// <summary>Where colours are being sent; differs from the configured address once the light was found elsewhere.</summary>
    internal IPAddress? CurrentAddress => _address;

    /// <summary>The device id learned by probing the configured IP when no id was configured.</summary>
    internal string? LearnedDeviceId => _learnedDeviceId;

    internal TimeSpan RazerKeepAliveInterval { get; init; } = RazerKeepAlive;

    internal TimeSpan SlowKeepAliveInterval { get; init; } = SlowKeepAlive;

    internal TimeSpan StatusPollPeriod { get; init; } = StatusPollInterval;

    internal TimeSpan AlivePollPeriod { get; init; } = AlivePollInterval;

    internal TimeSpan QuickPollPeriod { get; init; } = QuickPollInterval;

    internal TimeSpan StartReplyTimeoutDuration { get; init; } = StartReplyTimeout;

    internal TimeSpan BlindRearmPeriod { get; init; } = BlindRearmInterval;

    internal TimeSpan PollReplyTimeoutDuration { get; init; } = PollReplyTimeout;

    internal TimeSpan GapRearmPeriod { get; init; } = GapRearm;

    internal TimeSpan SilenceBeforeRelocatePeriod { get; init; } = SilenceBeforeRelocate;

    internal TimeSpan RelocatePeriod { get; init; } = RelocateInterval;

    /// <summary>The light's Govee device id: from the settings, or learned from the light when it was added by IP.</summary>
    private string DeviceId => string.IsNullOrWhiteSpace(Device.LanDeviceId) ? _learnedDeviceId ?? string.Empty : Device.LanDeviceId.Trim();

    protected override async Task RunSessionAsync(CancellationToken ct)
    {
        var ip = _address ??= ParseAddress(Device.Address);
        var mode = Device.LanMode;

        await PrepareLightAsync(ip, ct).ConfigureAwait(false);

        var frame = Array.Empty<Rgb>();
        var frameKelvin = 0;
        var frameBrightness = 0;
        var lastSent = Array.Empty<Rgb>();
        var lastSentKelvin = 0;
        var lastSentBrightness = 0;
        var lastSendTime = TimeSpan.Zero;
        var nextFrameSlot = TimeSpan.Zero;
        var lastArm = Elapsed;
        var lastReply = Elapsed;
        var lastStatusPoll = Elapsed;
        var lastAlivePoll = Elapsed;
        var lastRelocate = TimeSpan.Zero;
        SegmentScheduler? scheduler = null;
        var updates = new SegmentUpdate[GoveeBle.MaxMaskSegments];
        var packedPtRealBuffer = new byte[16 * GoveeBle.FrameLength];
        var txBuffer = new byte[2048];
        var keepAlive = mode == LanStreamMode.Razer ? RazerKeepAliveInterval : SlowKeepAliveInterval;
        bool? statusSupported = null;
        var unansweredPolls = 0;
        var pendingStatusSupportCheck = false;
        var pendingRearm = false;
        var pendingRepaint = false;
        var pendingPtRealDrain = false;
        var needsRecovery = false;
        var consecutiveSendFailures = 0;
        var answering = false;
        var initialProbePending = true;
        var lastNetworkGeneration = _lan.NetworkChangeGeneration;
        var networkChangeProbePending = false;
        var networkWakeGate = new Lock();
        CancellationTokenSource? networkWakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task<bool?>? statusPoll = null;
        Task<LanDeviceStatus?>? alivePoll = _lan.QueryStatusAsync(ip, StartReplyTimeoutDuration, ct);
        Task<IPAddress?>? relocation = null;
        Task? learning = null;

        bool NeedsPowerOrBrightnessRepair(LanDeviceStatus status)
        {
            if (!Device.TurnOnWhenSyncStarts)
            {
                return false;
            }

            if (!status.On)
            {
                return true;
            }

            if (mode == LanStreamMode.ColorWc && (frameKelvin > 0 || lastSentKelvin > 0))
            {
                // Native Kelvin mode intentionally dims hardware brightness; don't overwrite it with 100%.
                return false;
            }

            return status.Brightness > 0 && status.Brightness < 100;
        }

        async Task RecoverLightAsync(bool ipChanged)
        {
            needsRecovery = false;
            if (ipChanged)
            {
                statusPoll = null;
                alivePoll = null;
                initialProbePending = false;
                pendingStatusSupportCheck = false;
                statusSupported = null;
                unansweredPolls = 0;
            }

            lastSent = Array.Empty<Rgb>();
            lastSentKelvin = 0;
            lastSentBrightness = 0;
            lastSendTime = TimeSpan.Zero;
            pendingPtRealDrain = false;
            pendingRepaint = true;
            scheduler?.Reset();

            await PrepareLightAsync(ip, ct).ConfigureAwait(false);
            if (mode == LanStreamMode.Razer)
            {
                await ArmRazerAsync(ip, ct).ConfigureAwait(false);
                lastArm = Elapsed;
                pendingRearm = false;
            }

            lastReply = Elapsed;
        }

        void OnNetworkChanged()
        {
            lock (networkWakeGate)
            {
                try
                {
                    networkWakeCts?.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        CancellationToken GetWaitToken()
        {
            lock (networkWakeGate)
            {
                if (_lan.NetworkChangeGeneration != lastNetworkGeneration)
                {
                    return new CancellationToken(canceled: true);
                }

                if (networkWakeCts is null || networkWakeCts.IsCancellationRequested)
                {
                    networkWakeCts?.Dispose();
                    networkWakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                }

                if (_lan.NetworkChangeGeneration != lastNetworkGeneration)
                {
                    return new CancellationToken(canceled: true);
                }

                return networkWakeCts.Token;
            }
        }

        // Replies keep the status honest: it says when the light isn't answering, and stops saying so once it does.
        void Heard(TimeSpan at)
        {
            lastReply = at;
            initialProbePending = false;
            networkChangeProbePending = false;
            if (!answering)
            {
                answering = true;
                SetState(OutputState.Running, DescribeMode(mode));
                learning ??= DeviceId.Length == 0 ? LearnDeviceIdAsync(ip, ct) : null;
            }
        }

        void Silent()
        {
            needsRecovery = true;
            if (answering)
            {
                answering = false;
                SetState(OutputState.Running, StoppedReplying);
                WarnThrottled("silent", $"No reply from {ip} for {SilenceBeforeRelocate.TotalSeconds:0} s. Still sending.");
            }
        }

        _lan.NetworkChanged += OnNetworkChanged;
        try
        {
            if (mode == LanStreamMode.Razer)
            {
                await ArmRazerAsync(ip, ct).ConfigureAwait(false);
                lastArm = Elapsed;
            }

            if (alivePoll is { IsCompleted: true })
            {
                if (alivePoll.IsCompletedSuccessfully && alivePoll.Result is { } startupStatus)
                {
                    answering = true;
                    lastReply = Elapsed;
                    learning ??= DeviceId.Length == 0 ? LearnDeviceIdAsync(ip, ct) : null;
                    if (NeedsPowerOrBrightnessRepair(startupStatus))
                    {
                        await RecoverLightAsync(ipChanged: false).ConfigureAwait(false);
                    }
                }
                else
                {
                    needsRecovery = true;
                    WarnThrottled("nostatus", $"No reply from {ip}. Check the IP, that LAN Control is on in the Govee Home app, " +
                        "and that Windows Firewall allows Sparkie on this network. Sending anyway.");
                    if (DeviceId is { Length: > 0 } knownId && relocation is null)
                    {
                        lastRelocate = Elapsed;
                        relocation = RelocateAsync(ip, knownId, ct);
                    }
                }

                initialProbePending = false;
                alivePoll = null;
            }

            SetState(OutputState.Running, answering ? DescribeMode(mode) : NotRepliedYet);
            Log.Info(Source, $"Streaming to {ip} using {DescribeMode(mode)}");

            while (!ct.IsCancellationRequested)
            {
                TimeSpan waitTimeout;
                if (pendingPtRealDrain && frame.Length > 0)
                {
                    waitTimeout = TimeSpan.Zero;
                }
                else if (frame.Length == 0 || lastSendTime == TimeSpan.Zero)
                {
                    waitTimeout = keepAlive;
                }
                else
                {
                    var remainingKeepAlive = keepAlive - (Elapsed - lastSendTime);
                    waitTimeout = remainingKeepAlive <= TimeSpan.Zero
                        ? TimeSpan.Zero
                        : TimeSpan.FromMilliseconds(Math.Ceiling(remainingKeepAlive.TotalMilliseconds));
                }

                if (_lan.NetworkChangeGeneration != lastNetworkGeneration)
                {
                    waitTimeout = TimeSpan.Zero;
                }
                else
                {
                    var waitNow = Elapsed;
                    if (initialProbePending || networkChangeProbePending || relocation is not null || alivePoll is not null || statusPoll is not null)
                    {
                        if (waitTimeout > StartupPollWakeInterval)
                        {
                            waitTimeout = StartupPollWakeInterval;
                        }
                    }

                    if (mode == LanStreamMode.Razer && statusPoll is null && !pendingStatusSupportCheck && statusSupported != false)
                    {
                        var nextStatusDue = lastStatusPoll + (answering ? StatusPollPeriod : QuickPollPeriod) - waitNow;
                        if (nextStatusDue < waitTimeout)
                        {
                            waitTimeout = nextStatusDue <= TimeSpan.Zero ? TimeSpan.Zero : nextStatusDue;
                        }
                    }

                    if (alivePoll is null && (mode != LanStreamMode.Razer || statusSupported != true))
                    {
                        var nextAliveDue = lastAlivePoll + (answering ? AlivePollPeriod : QuickPollPeriod) - waitNow;
                        if (nextAliveDue < waitTimeout)
                        {
                            waitTimeout = nextAliveDue <= TimeSpan.Zero ? TimeSpan.Zero : nextAliveDue;
                        }
                    }
                }

                try
                {
                    await WaitForFrameAsync(waitTimeout, GetWaitToken()).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // Woken early by a network address change so we probe/relocate promptly.
                }

                // Respect the frame-rate cap (read live, so changing it needs no reconnect).
                var device = Device;
                var maxFps = mode == LanStreamMode.ColorWc ? Math.Min(device.MaxFps, 15) : device.MaxFps;
                var minInterval = TimeSpan.FromSeconds(1.0 / Math.Clamp(maxFps, 1, 120));
                var now = Elapsed;
                if (nextFrameSlot > now + minInterval)
                {
                    nextFrameSlot = now + minInterval;
                }

                if (nextFrameSlot > now)
                {
                    await Task.Delay(nextFrameSlot - now, TimeProvider, ct).ConfigureAwait(false);
                }

                // Poll unconditionally using temp locals so frames arriving during pacing delays or non-frame
                // wakeups are consumed immediately without clobbering retained ColorWc Kelvin/brightness metadata.
                var fresh = TryTakeFrame(ref frame, out var nextKelvin, out var nextBrightness);
                if (fresh)
                {
                    frameKelvin = nextKelvin;
                    frameBrightness = nextBrightness;
                }

                now = Elapsed;

                // Results of the background checks started below. Check alivePoll before statusPoll so a
                // pre-existing completed devStatus reply is never mistaken for fresh proof after a status timeout.
                if (alivePoll is { IsCompleted: true })
                {
                    var wasPendingStatusSupportCheck = pendingStatusSupportCheck;
                    pendingStatusSupportCheck = false;
                    if (alivePoll.IsCompletedSuccessfully && alivePoll.Result is { } status)
                    {
                        Heard(now);
                        if (wasPendingStatusSupportCheck && statusSupported is null && ++unansweredPolls >= UnansweredPollsBeforeGivingUp)
                        {
                            // Only decided after a fresh devStatus reply, so an unreachable light isn't misjudged.
                            statusSupported = false;
                            Log.Debug(Source, $"No answer to the streaming status query; re-enabling streaming every {BlindRearmPeriod.TotalSeconds:0} s instead.");
                        }

                        if (needsRecovery || NeedsPowerOrBrightnessRepair(status))
                        {
                            await RecoverLightAsync(ipChanged: false).ConfigureAwait(false);
                            now = Elapsed;
                        }
                    }
                    else
                    {
                        if (wasPendingStatusSupportCheck)
                        {
                            unansweredPolls = 0;
                        }

                        if (initialProbePending)
                        {
                            initialProbePending = false;
                            if (!answering)
                            {
                                needsRecovery = true;
                                WarnThrottled("nostatus", $"No reply from {ip}. Check the IP, that LAN Control is on in the Govee Home app, " +
                                    "and that Windows Firewall allows Sparkie on this network. Sending anyway.");
                                if (DeviceId is { Length: > 0 } knownId && relocation is null)
                                {
                                    lastRelocate = now;
                                    relocation = RelocateAsync(ip, knownId, ct);
                                }
                            }
                        }

                        if (networkChangeProbePending)
                        {
                            networkChangeProbePending = false;
                            needsRecovery = true;
                            if (DeviceId is { Length: > 0 } knownId && relocation is null)
                            {
                                lastRelocate = now;
                                relocation = RelocateAsync(ip, knownId, ct);
                            }
                            else if (DeviceId.Length == 0)
                            {
                                Silent();
                            }
                        }
                    }

                    alivePoll = null;
                }

                if (statusPoll is { IsCompleted: true })
                {
                    var armed = statusPoll.IsCompletedSuccessfully ? statusPoll.Result : null;
                    statusPoll = null;
                    if (armed is bool on)
                    {
                        statusSupported = true;
                        unansweredPolls = 0;
                        pendingStatusSupportCheck = false;
                        Heard(now);
                        if (needsRecovery)
                        {
                            await RecoverLightAsync(ipChanged: false).ConfigureAwait(false);
                            now = Elapsed;
                        }
                        else if (!on)
                        {
                            Log.Info(Source, "Light left streaming mode; switching it back on.");
                            pendingRearm = true;
                        }
                    }
                    else if (statusSupported is null)
                    {
                        // Verify the light is actually reachable before counting this timeout against status support.
                        pendingStatusSupportCheck = true;
                        if (alivePoll is null)
                        {
                            lastAlivePoll = now;
                            alivePoll = _lan.QueryStatusAsync(ip, PollReplyTimeoutDuration, ct);
                        }
                    }
                }

                if (relocation is { IsCompleted: true })
                {
                    var found = relocation.IsCompletedSuccessfully ? relocation.Result : null;
                    relocation = null;
                    if (found is null)
                    {
                        Silent();
                    }
                    else
                    {
                        Heard(now);
                        var ipChanged = !found.Equals(ip);
                        if (ipChanged)
                        {
                            // RelocateAsync has already told the engine; send there from now on.
                            ip = found;
                        }

                        if (ipChanged || needsRecovery)
                        {
                            await RecoverLightAsync(ipChanged).ConfigureAwait(false);
                            now = Elapsed;
                        }
                    }
                }

                // A network change (sleep/resume or Wi-Fi roam) may have re-assigned the light's IP or
                // dropped Razer mode: probe right away instead of waiting the full 20 s SilenceBeforeRelocate.
                var currentNetworkGeneration = _lan.NetworkChangeGeneration;
                if (currentNetworkGeneration != lastNetworkGeneration)
                {
                    lastNetworkGeneration = currentNetworkGeneration;
                    networkChangeProbePending = true;
                    if (alivePoll is null)
                    {
                        lastAlivePoll = now;
                        alivePoll = _lan.QueryStatusAsync(ip, PollReplyTimeoutDuration, ct);
                    }

                    if (mode == LanStreamMode.Razer)
                    {
                        if (statusSupported == false)
                        {
                            pendingRearm = true;
                        }
                        else if (statusPoll is null && !pendingStatusSupportCheck)
                        {
                            lastStatusPoll = now;
                            statusPoll = _lan.QueryRazerArmedAsync(ip, PollReplyTimeoutDuration, ct);
                        }
                    }
                }

                // Start the next background checks; frames keep flowing while they wait for replies. A light that
                // isn't answering is asked more often, so its status clears soon after it answers again.
                if (mode == LanStreamMode.Razer && statusPoll is null && !pendingStatusSupportCheck && statusSupported != false &&
                    now - lastStatusPoll >= (answering ? StatusPollPeriod : QuickPollPeriod))
                {
                    lastStatusPoll = now;
                    statusPoll = _lan.QueryRazerArmedAsync(ip, PollReplyTimeoutDuration, ct);
                }

                if (alivePoll is null && (mode != LanStreamMode.Razer || statusSupported != true) &&
                    now - lastAlivePoll >= (answering ? AlivePollPeriod : QuickPollPeriod))
                {
                    lastAlivePoll = now;
                    alivePoll = _lan.QueryStatusAsync(ip, PollReplyTimeoutDuration, ct);
                }

                if (now - lastReply > SilenceBeforeRelocatePeriod)
                {
                    if (DeviceId is not { Length: > 0 } id)
                    {
                        Silent();
                    }
                    else if (relocation is null && now - lastRelocate > RelocatePeriod)
                    {
                        // It may have been given a new IP address or rebooted on the same IP: look for it by device id.
                        needsRecovery = true;
                        lastRelocate = now;
                        relocation = RelocateAsync(ip, id, ct);
                    }
                }

                if (!fresh && !pendingRearm && !pendingRepaint && !pendingPtRealDrain && now - lastSendTime < keepAlive)
                {
                    continue;
                }

                if (frame.Length == 0)
                {
                    continue;
                }

                var sendStart = Elapsed;
                var sent = false;
                if (mode == LanStreamMode.Razer)
                {
                    if (lastSendTime != TimeSpan.Zero && now - lastSendTime > GapRearmPeriod)
                    {
                        // Back from a pause (PC sleep): the light has likely dropped out of streaming mode.
                        await ArmRazerAsync(ip, ct).ConfigureAwait(false);
                        lastArm = Elapsed;
                        pendingRearm = false;
                    }
                    else if (pendingRearm)
                    {
                        // Light confirmed it left streaming mode; re-arm reliably with full repeats and start delay.
                        await ArmRazerAsync(ip, ct).ConfigureAwait(false);
                        lastArm = Elapsed;
                        pendingRearm = false;
                    }
                    else if ((statusSupported != true || !answering) && now - lastArm > BlindRearmPeriod)
                    {
                        // Re-enabled blindly when the light can't say whether streaming is still on.
                        await _lan.SendAsync(ip, GoveeLan.RazerEnablePayload, ct).ConfigureAwait(false);
                        lastArm = now;
                    }

                    var needed = GoveeLan.MaxRazerJsonLength(frame.Length);
                    if (txBuffer.Length < needed)
                    {
                        txBuffer = new byte[needed];
                    }

                    var written = GoveeLan.WriteRazer(txBuffer, frame, device.RazerGradient);
                    sent = await _lan.SendAsync(ip, txBuffer.AsMemory(0, written), ct).ConfigureAwait(false);
                    if (sent)
                    {
                        CountPackets();
                    }
                }
                else if (mode == LanStreamMode.ColorWc)
                {
                    if (frameKelvin > 0)
                    {
                        var kelvin = Math.Clamp(frameKelvin, LightingSettings.MinKelvin, LightingSettings.MaxKelvin);
                        var targetBrightness = frameBrightness > 0 ? Math.Clamp(frameBrightness, 1, 100) : 100;
                        if (fresh && lastSentKelvin == kelvin && lastSentBrightness == targetBrightness &&
                            now - lastSendTime < keepAlive)
                        {
                            continue;
                        }

                        if (lastSentBrightness != targetBrightness || !fresh)
                        {
                            var bWritten = GoveeLan.WriteBrightness(txBuffer, targetBrightness);
                            if (await _lan.SendAsync(ip, txBuffer.AsMemory(0, bWritten), ct).ConfigureAwait(false))
                            {
                                CountPackets();
                            }
                        }

                        var cWritten = GoveeLan.WriteColorWc(txBuffer, Rgb.Black, kelvin);
                        sent = await _lan.SendAsync(ip, txBuffer.AsMemory(0, cWritten), ct).ConfigureAwait(false);
                        if (sent)
                        {
                            lastSent = [];
                            lastSentKelvin = kelvin;
                            lastSentBrightness = targetBrightness;
                            CountPackets();
                        }
                    }
                    else
                    {
                        var color = Average(frame);
                        if (fresh && lastSentKelvin == 0 && lastSent.Length == 1 &&
                            (color == lastSent[0] || (color.Max > 30 && lastSent[0].DistanceTo(color) <= 1)) &&
                            now - lastSendTime < keepAlive)
                        {
                            continue;
                        }

                        var restoreBrightness = lastSentKelvin > 0 && lastSentBrightness != 100;
                        var cWritten = GoveeLan.WriteColorWc(txBuffer, color);
                        sent = await _lan.SendAsync(ip, txBuffer.AsMemory(0, cWritten), ct).ConfigureAwait(false);
                        if (sent)
                        {
                            CountPackets();
                            if (restoreBrightness)
                            {
                                var bWritten = GoveeLan.WriteBrightness(txBuffer, 100);
                                if (await _lan.SendAsync(ip, txBuffer.AsMemory(0, bWritten), ct).ConfigureAwait(false))
                                {
                                    CountPackets();
                                }
                            }

                            lastSent = [color];
                            lastSentKelvin = 0;
                            lastSentBrightness = 0;
                        }
                    }
                }
                else
                {
                    var segments = device.EffectiveSegmentCount;
                    if (scheduler is null || scheduler.SegmentCount != segments)
                    {
                        scheduler = new SegmentScheduler(segments)
                        {
                            UsePerceptualDistance = true,
                            UseLinearMean = true,
                        };
                    }

                    if (frame.Length < segments)
                    {
                        pendingPtRealDrain = false;
                        continue;
                    }

                    var budget = Math.Clamp(segments, 1, 16);
                    var count = scheduler.Plan(frame.AsSpan(0, segments), budget, now.TotalSeconds, updates);
                    if (count == 0)
                    {
                        pendingPtRealDrain = false;
                        pendingRepaint = false;
                        lastSendTime = now;
                        continue;
                    }

                    var packed = packedPtRealBuffer.AsSpan(0, count * GoveeBle.FrameLength);
                    for (var i = 0; i < count; i++)
                    {
                        GoveeBle.WriteSegmentColor(
                            packed.Slice(i * GoveeBle.FrameLength, GoveeBle.FrameLength),
                            updates[i].Color,
                            updates[i].Mask);
                    }

                    var needed = GoveeLan.MaxPtRealPackedJsonLength(count);
                    if (txBuffer.Length < needed)
                    {
                        txBuffer = new byte[needed];
                    }

                    var written = GoveeLan.WritePtRealPacked(txBuffer, packed);
                    sent = await _lan.SendAsync(ip, txBuffer.AsMemory(0, written), ct).ConfigureAwait(false);
                    if (sent)
                    {
                        CountPackets(count);
                        pendingPtRealDrain = count == budget && scheduler.HasDirtySegments(frame.AsSpan(0, segments));
                    }
                    else
                    {
                        scheduler.Reset();
                        pendingPtRealDrain = false;
                    }
                }

                var sentAt = Elapsed;
                if (sent)
                {
                    consecutiveSendFailures = 0;
                    pendingRepaint = false;
                    lastSendTime = sentAt;
                    CountFrame();
                }
                else
                {
                    if (++consecutiveSendFailures >= ConsecutiveSendFailuresBeforeProbe)
                    {
                        needsRecovery = true;
                        WarnThrottled("sendfail", $"UDP sends to {ip} are failing; probing network reachability.");
                        if (alivePoll is null)
                        {
                            lastAlivePoll = sentAt;
                            alivePoll = _lan.QueryStatusAsync(ip, PollReplyTimeoutDuration, ct);
                        }
                    }
                }

                // When DatagramPacer delayed this send behind a background poll, anchor the next slot from
                // completion time so the following frame doesn't immediately collide with the pacer again.
                var pacerDelayed = sentAt - sendStart > PacerDelayThreshold;
                nextFrameSlot = pacerDelayed
                    ? sentAt + minInterval
                    : nextFrameSlot == TimeSpan.Zero || sendStart - nextFrameSlot >= minInterval
                        ? sendStart + minInterval
                        : nextFrameSlot + minInterval;
            }
        }
        finally
        {
            _lan.NetworkChanged -= OnNetworkChanged;
            lock (networkWakeGate)
            {
                networkWakeCts?.Dispose();
                networkWakeCts = null;
            }

            if (mode == LanStreamMode.Razer)
            {
                // Hands the light back to whatever it was showing before.
                await SwitchRazerAsync(ip, on: false, CancellationToken.None).ConfigureAwait(false);
            }

            if (PowerOffOnStop)
            {
                await _lan.SendAsync(ip, GoveeLan.TurnOffPayload, CancellationToken.None).ConfigureAwait(false);
                MarkSessionPoweredOff();
            }
        }
    }

    protected override Task PowerOffIdleAsync(CancellationToken ct) =>
        PowerOffDeviceAsync(Device, _lan, ct, _address);

    internal static async Task PowerOffDeviceAsync(DeviceConfig device, GoveeLanClient lan, CancellationToken ct, IPAddress? knownAddress = null)
    {
        var ip = knownAddress ?? ParseAddress(device.Address);
        await lan.SendAsync(ip, GoveeLan.TurnOffPayload, ct).ConfigureAwait(false);
    }

    private static IPAddress ParseAddress(string address) =>
        IPAddress.TryParse(address.Trim(), out var ip)
            ? ip
            : throw new InvalidOperationException($"'{address}' is not an IP address");

    private static string DescribeMode(LanStreamMode mode) => mode switch
    {
        LanStreamMode.Razer => "Wi-Fi segment streaming",
        LanStreamMode.ColorWc => "Wi-Fi single colour",
        _ => "Wi-Fi segment commands",
    };

    /// <summary>Optionally turns the light on at full hardware brightness before streaming starts.</summary>
    private async Task PrepareLightAsync(IPAddress ip, CancellationToken ct)
    {
        if (Device.TurnOnWhenSyncStarts)
        {
            await _lan.SendAsync(ip, GoveeLan.TurnOnPayload, ct).ConfigureAwait(false);

            // Raise hardware brightness to 100% so lights previously dimmed in the Govee Home app don't
            // stay dim during screen sync. Sent before arming Razer mode so it never kicks the light out of streaming.
            await _lan.SendAsync(ip, GoveeLan.Brightness(100), ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Searches the network for the light by device id; null if it doesn't answer. A light that answers at a new
    /// address is followed straight away, and the move reported before the app saves the new address, so the
    /// engine keeps this connection instead of starting another.
    /// </summary>
    private async Task<IPAddress?> RelocateAsync(IPAddress from, string deviceId, CancellationToken ct)
    {
        var found = await _lan.LocateAsync(deviceId, RelocateTimeout, ct).ConfigureAwait(false);
        if (found is not null && !found.Address.Equals(from))
        {
            Log.Info(Source, $"Light moved from {from} to {found.Address}; following it.");
            _address = found.Address;
            ReportAddress(found.Address.ToString());
        }

        return found?.Address;
    }

    /// <summary>
    /// Asks a light added by IP address for its device id, so it can be found again if the address changes. The
    /// reply also reaches the app as a discovered light, which saves the id with the light's settings.
    /// </summary>
    private async Task LearnDeviceIdAsync(IPAddress ip, CancellationToken ct)
    {
        try
        {
            var info = await _lan.ProbeAsync(ip, TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            if (info is null || string.IsNullOrWhiteSpace(info.DeviceId))
            {
                return;
            }

            var expectedSku = string.IsNullOrWhiteSpace(Device.Sku) ? string.Empty : Device.Sku.Trim();
            var probedSku = string.IsNullOrWhiteSpace(info.Sku) ? string.Empty : info.Sku.Trim();
            if (expectedSku.Length > 0 && probedSku.Length > 0 &&
                !string.Equals(expectedSku, probedSku, StringComparison.OrdinalIgnoreCase))
            {
                Log.Warn(Source, $"Ignoring device id from {ip}: expected SKU {expectedSku} but light reported {probedSku}.");
                return;
            }

            _learnedDeviceId = info.DeviceId.Trim();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Debug(Source, $"Couldn't read the device id from {ip}: {ex.Message}");
        }
    }

    private async Task ArmRazerAsync(IPAddress ip, CancellationToken ct)
    {
        await SwitchRazerAsync(ip, on: true, ct).ConfigureAwait(false);
        var delay = Math.Clamp(Device.RazerStartDelayMs, 0, 5000);
        if (delay > 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(delay), TimeProvider, ct).ConfigureAwait(false);
        }
    }

    private async Task SwitchRazerAsync(IPAddress ip, bool on, CancellationToken ct)
    {
        var packet = on ? GoveeLan.RazerEnablePayload : GoveeLan.RazerDisablePayload;
        for (var i = 0; i < RazerSwitchRepeats; i++)
        {
            if (i > 0)
            {
                await Task.Delay(RazerSwitchGap, TimeProvider, ct).ConfigureAwait(false);
            }

            await _lan.SendAsync(ip, packet, ct).ConfigureAwait(false);
        }
    }
}
