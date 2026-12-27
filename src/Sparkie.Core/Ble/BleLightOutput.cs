using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Sparkie.Core.Color;
using Sparkie.Core.Devices;
using Sparkie.Core.Logging;
using Sparkie.Core.Protocol;

namespace Sparkie.Core.Ble;

/// <summary>
/// Streams colours to a light over Bluetooth LE. Bluetooth carries a few dozen 20-byte writes per second, so
/// writes are spaced evenly at the light's packets-per-second rate and each one is planned against the newest
/// colours by <see cref="SegmentScheduler"/>. Sending in bursts would queue writes up in the Bluetooth stack,
/// where colours go stale and delay everything behind them.
/// </summary>
public sealed class BleLightOutput : LightOutputBase
{
    private static readonly BleFlowTimes DefaultFlowTimes = new();
    private static readonly TimeSpan BackpressureWriteThreshold = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan MinPostWriteGap = TimeSpan.FromMilliseconds(2);
    private static readonly TimeSpan SingleColorRefresh = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RazerRefresh = TimeSpan.FromSeconds(1);

    /// <summary>Longest wait for new colours before checking for refreshes and keep-alives.</summary>
    private static readonly TimeSpan IdleWait = TimeSpan.FromMilliseconds(250);

    /// <summary>Longest time allowed to locate an unpaired light's advertisement before acquiring the connect gate.</summary>
    private static readonly TimeSpan DefaultPrepareTimeout = TimeSpan.FromSeconds(8);

    /// <summary>Low-level GATT connection and characteristic discovery must finish within this so a stuck light releases the connect gate promptly.</summary>
    private static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(9);

    /// <summary>Version lookup and encryption handshake (runs after the connect gate is released).</summary>
    private static readonly TimeSpan DefaultNegotiateTimeout = TimeSpan.FromSeconds(8);

    /// <summary>A write still pending after this long means the link is stuck (homebridge-govee also gives writes 5 s).</summary>
    private static readonly TimeSpan DefaultWriteTimeout = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan PowerOffPrepareTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan PowerOffConnectTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PowerOffNegotiateTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan PowerOffWriteTimeout = TimeSpan.FromSeconds(2);
    private static readonly byte[] KeepAliveFrame = GoveeBle.KeepAlive();
    private static readonly byte[] PowerOffFrame = GoveeBle.Power(false);

    /// <summary>Readback pages asked for at most: 36 slots, past the 32 segments a segment mask can address.</summary>
    private const int MaxReadbackPages = 9;

    /// <summary>Keep-alives sent without a single reply before Sparkie decides the light ignores its commands.</summary>
    private const int SilentKeepAliveLimit = 3;

    /// <summary>Why a light that connects but never replies keeps dropping (it ignores every command, even keep-alives).</summary>
    public const string NoReplyMessage =
        "The light connects but never answers Sparkie, not even its keep-alive, so it drops the link. " +
        "This light doesn't accept Bluetooth control from this PC: if it has Wi-Fi, turn on LAN Control in Govee Home and connect it over Wi-Fi.";

    private readonly IBleLinkFactory _links;
    private readonly SemaphoreSlim? _connectGate;
    private TaskCompletionSource<int?>? _segmentCountRequest;
    private volatile WakeableTimer? _waitingForFrame;

    private readonly BleTopSpeed _topSpeed = new();

    /// <summary>The light answered no AA 01 during its latest connection.</summary>
    private bool _neverAnswers;

    /// <summary>Last proven safe rate and its reported connection interval, preserved across reconnects.</summary>
    private double? _rememberedRate;
    private double? _rememberedIntervalMs;

    /// <summary>True once the latest session passed passive discovery and entered GATT connect (eligible for flapping tracking).</summary>
    private bool _sessionAttemptedConnect;

    /// <param name="connectGate">Shared by every Bluetooth output so lights connect one at a time; null to connect freely.</param>
    public BleLightOutput(DeviceConfig device, IBleLinkFactory links, ILog log, SemaphoreSlim? connectGate = null)
        : base(device, log)
    {
        _links = links;
        _connectGate = connectGate;
    }

    internal TimeSpan PrepareTimeout { get; init; } = DefaultPrepareTimeout;

    internal TimeSpan ConnectTimeout { get; init; } = DefaultConnectTimeout;

    internal TimeSpan NegotiateTimeout { get; init; } = DefaultNegotiateTimeout;

    internal TimeSpan WriteTimeout { get; init; } = DefaultWriteTimeout;

    internal TimeSpan KeepAliveInterval { get; init; } = DefaultFlowTimes.KeepAlive;

    internal TimeSpan EchoDrainThreshold { get; init; } = DefaultFlowTimes.SlowAnswer;

    internal TimeSpan EchoRecoveryThreshold { get; init; } = DefaultFlowTimes.FastAnswer;

    internal TimeSpan EchoFenceDelay { get; init; } = DefaultFlowTimes.Overdue;

    internal TimeSpan EchoFenceMaxWait { get; init; } = DefaultFlowTimes.Lost;

    internal TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Shared by every Bluetooth output, like the connect gate.</summary>
    internal BleConnectHistory ConnectHistory { get; init; } = new();

    /// <summary>Shared per-address memory of proven safe rates across output recreates.</summary>
    internal BleRateMemory? RateMemory { get; init; }

    /// <summary>Shared per-address flapping backoff and quarantine coordinator.</summary>
    internal BleReconnectCoordinator? ReconnectCoordinator { get; init; }

    /// <summary>How long to wait for each readback page before giving up.</summary>
    internal TimeSpan ReadbackReplyTimeout { get; init; } = TimeSpan.FromMilliseconds(800);

    public override void UpdateSettings(DeviceConfig device)
    {
        var previous = Device;
        base.UpdateSettings(device);
        if (device.BlePacketsPerSecond != previous.BlePacketsPerSecond ||
            device.MaxFps != previous.MaxFps ||
            device.BleMode != previous.BleMode)
        {
            ReconnectCoordinator?.Reset(device.Address);
        }

        if (device.BleMode != previous.BleMode)
        {
            RateMemory?.Clear(device.Address);
        }
    }

    protected override void OnStopping() => ReconnectCoordinator?.Reset(Device.Address);

    protected override TimeSpan GetRetryDelay(TimeSpan sessionDuration, TimeSpan defaultDelay, Exception error, out string? customStatus)
    {
        if (ReconnectCoordinator is not { } coordinator ||
            !_sessionAttemptedConnect ||
            string.Equals(error.Message, NoReplyMessage, StringComparison.Ordinal))
        {
            customStatus = null;
            return defaultDelay;
        }

        var now = RetryTimeProvider.GetElapsedTime(0);
        var waitDelay = coordinator.RecordSessionEnded(Device.Address, now, sessionDuration, defaultDelay, out var quarantined);
        customStatus = quarantined
            ? $"Unstable Bluetooth connection — cooling down ({waitDelay.TotalSeconds:0} s)"
            : null;
        return waitDelay;
    }

    /// <summary>
    /// Asks the connected light how many segments it has, from its segment readback (AA A5 pages; see
    /// <see cref="GoveeBle.TryCountSegments"/>). Waits for the connection; null when the light doesn't answer in time.
    /// </summary>
    public async Task<int?> ReadSegmentCountAsync(TimeSpan timeout, CancellationToken ct)
    {
        var request = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Exchange(ref _segmentCountRequest, request)?.TrySetResult(null);
        try
        {
            return await request.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }
        finally
        {
            Interlocked.CompareExchange(ref _segmentCountRequest, null, request);
        }
    }

    protected override void OnFrameSubmitted() => _waitingForFrame?.Wake();

    protected override async Task RunSessionAsync(CancellationToken ct)
    {
        await using var link = _links.Create(Device.Address.Trim(), Device.EffectiveSegmentCount > 1);
        var sessionStart = TimeProvider.GetTimestamp();
        TimeSpan Now() => TimeProvider.GetElapsedTime(sessionStart);

        // Subscribe first, so a drop right after the link reports itself connected isn't missed.
        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnDisconnected()
        {
            lost.TrySetResult();
            try
            {
                sessionCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        // Every wait of the running session goes through this timer; a lost link or a stop wakes it.
        using var timer = new WakeableTimer(TimeProvider);
        using var wakeOnEnd = sessionCts.Token.UnsafeRegister(static t => ((WakeableTimer)t!).Wake(), timer);
        using var markIntentionalOnCancel = ct.UnsafeRegister(static l => ((IBleLink)l!).MarkIntentionalClose(), link);

        void ThrowIfEnded()
        {
            ct.ThrowIfCancellationRequested();
            if (lost.Task.IsCompleted)
            {
                throw new IOException("Bluetooth connection lost");
            }
        }

        async Task DelayUntilAsync(TimeSpan due)
        {
            ThrowIfEnded();
            while (due - Now() is var wait && wait > TimeSpan.Zero)
            {
                await timer.WaitAsync(wait).ConfigureAwait(false);
                ThrowIfEnded();
            }
        }

        link.Disconnected += OnDisconnected;
        try
        {
            _sessionAttemptedConnect = false;

            // 1. Pre-connect discovery (e.g. passive advertisement wait) runs OUTSIDE the connect gate so
            //    offline or phone-held lights never block healthy lights.
            await PrepareLinkAsync(link, ct).ConfigureAwait(false);

            // 2. Low-level GATT connect & characteristic discovery runs INSIDE the connect gate.
            _sessionAttemptedConnect = true;
            await ConnectGattAsync(link, ct).ConfigureAwait(false);

            // 3. Version lookup and encryption handshake run OUTSIDE the connect gate on the established link.
            var (session, encryptionOverhead) = await NegotiateWithTimeoutAsync(link, lost.Task, ct).ConfigureAwait(false);
            using var ownedSession = session;
            var initialPlainCapacity = Math.Max(GoveeBle.FrameLength, link.MaxWriteLength - encryptionOverhead);
            var plainTxBuffer = new byte[initialPlainCapacity];
            var sealedTxBuffer = session is null ? Array.Empty<byte>() : new byte[session.SealedLength(initialPlainCapacity)];
            var timeoutCts = new CancellationTokenSource();
            var mode = Device.BleMode;
            var nextSlot = Now();

            // Decides how fast this light gets messages, from how long it takes to answer AA 01.
            var initialSetting = _topSpeed.At(TimeProvider.GetElapsedTime(0), EffectiveSetting(Device));
            var initialRate = _rememberedRate;
            var initialIntervalMs = _rememberedIntervalMs;
            if (initialRate is null && RateMemory is { } rateMemory && rateMemory.TryGet(Device.Address, out var sharedRate, out var sharedIntervalMs))
            {
                initialRate = sharedRate;
                initialIntervalMs = sharedIntervalMs;
            }

            var flow = new BleFlowController(
                nextSlot,
                initialSetting,
                link.ConnectionIntervalMs,
                new BleFlowTimes
                {
                    KeepAlive = KeepAliveInterval,
                    SlowAnswer = EchoDrainThreshold,
                    FastAnswer = EchoRecoveryThreshold,
                    Overdue = EchoFenceDelay,
                    Lost = EchoFenceMaxWait,
                },
                _neverAnswers,
                message => Log.Debug(Source, message),
                initialRate,
                initialIntervalMs);
            var replies = new ReplyTracker();
            var stats = new BleSessionStats(nextSlot);

            void OnStreamingNotification(byte[] data)
            {
                try
                {
                    replies.Any = true;
                    if (replies.Readback is { } readback && DecodeSegmentReadback(data, session) is { } plain)
                    {
                        readback.TrySetResult(plain);
                        return;
                    }

                    if (ReadKind(data, session) is not { } kind)
                    {
                        return;
                    }

                    if (kind != (GoveeBle.HeadQuery, GoveeBle.CmdKeepAlive))
                    {
                        stats.OtherReply(kind);
                        return;
                    }

                    flow.Answered(Now());
                    timer.Wake();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            async Task Write(ReadOnlyMemory<byte> frame, bool takesSlot = true)
            {
                if (lost.Task.IsCompleted)
                {
                    throw new IOException("Bluetooth connection lost");
                }

                var start = Now();
                timeoutCts.CancelAfter(WriteTimeout);
                try
                {
                    ReadOnlyMemory<byte> wirePacket;
                    if (session is null)
                    {
                        wirePacket = frame;
                    }
                    else
                    {
                        var sealedLength = session.SealedLength(frame.Length);
                        if (sealedTxBuffer.Length < sealedLength)
                        {
                            sealedTxBuffer = new byte[sealedLength];
                        }

                        session.Seal(frame.Span, sealedTxBuffer);
                        wirePacket = sealedTxBuffer.AsMemory(0, sealedLength);
                    }

                    using (sessionCts.Token.UnsafeRegister(static s => ((CancellationTokenSource)s!).Cancel(), timeoutCts))
                    {
                        await link.WriteAsync(wirePacket, timeoutCts.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && lost.Task.IsCompleted)
                {
                    throw new IOException("Bluetooth connection lost");
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new IOException($"A Bluetooth write didn't complete within {WriteTimeout.TotalSeconds:0} s");
                }
                finally
                {
                    if (!timeoutCts.TryReset())
                    {
                        timeoutCts.Dispose();
                        timeoutCts = new CancellationTokenSource();
                    }
                }

                // Book fast writes from slot start to avoid additive write-duration drift; when HCI/WinRT
                // backpressure slows a write past 20 ms, pace from end so slow writes never burst back-to-back.
                var end = Now();
                var writeDuration = end - start;
                flow.MessageSent();
                stats.Sent(writeDuration);
                var effectiveSlot = takesSlot ? TimeSpan.FromSeconds(1.0 / Math.Clamp(flow.Rate, 1.0, 200.0)) : MinPostWriteGap;
                if (writeDuration > BackpressureWriteThreshold)
                {
                    nextSlot = end + TimeSpan.FromTicks(Math.Max(effectiveSlot.Ticks, (long)(writeDuration.Ticks * 1.5)));
                }
                else
                {
                    var byStart = start + effectiveSlot;
                    var byEnd = end + MinPostWriteGap;
                    nextSlot = byStart > byEnd ? byStart : byEnd;
                }

                CountPackets();
            }

            async Task WritePaced(ReadOnlyMemory<byte> frame)
            {
                await DelayUntilAsync(nextSlot).ConfigureAwait(false);
                await Write(frame).ConfigureAwait(false);
            }

            // Reads the segment count page by page, between colour frames.
            async Task<int?> QuerySegmentCountAsync()
            {
                var pages = new List<byte[]>(MaxReadbackPages);
                try
                {
                    for (var page = 1; page <= MaxReadbackPages; page++)
                    {
                        var reply = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
                        replies.Readback = reply;
                        await WritePaced(GoveeBle.SegmentReadbackQuery(page)).ConfigureAwait(false);
                        var answer = await reply.Task.WaitAsync(ReadbackReplyTimeout, sessionCts.Token).ConfigureAwait(false);
                        if (answer[2] != page)
                        {
                            return null;
                        }

                        pages.Add(answer);
                        if (GoveeBle.TryCountSegments(pages, out var count))
                        {
                            Log.Info(Source, $"The light reports {count} segments.");
                            return count;
                        }
                    }

                    return null;
                }
                catch (TimeoutException)
                {
                    Log.Debug(Source, "The light didn't answer the segment readback.");
                    return null;
                }
                finally
                {
                    replies.Readback = null;
                }
            }

            try
            {
                if (Device.TurnOnWhenSyncStarts)
                {
                    await WritePaced(GoveeBle.Power(true)).ConfigureAwait(false);

                    // Raise hardware brightness to 100% (0x64) so lights previously dimmed in the Govee Home app don't
                    // stay dim during screen sync. Verified on real H6008, H6199, and H6054 hardware: 0x64 is true 100%,
                    // whereas 0xFE/0xFF actively dims them.
                    await WritePaced(GoveeBle.Brightness(100)).ConfigureAwait(false);
                }

                if (mode == BleStreamMode.RazerExperimental)
                {
                    await WritePaced(GoveeRazer.Enable.ToArray()).ConfigureAwait(false);
                }

                SetState(OutputState.Running, session is null ? Describe(mode) : Describe(mode) + " (encrypted)");
                Log.Info(Source, $"Connected over Bluetooth ({Describe(mode)}{(session is null ? string.Empty : ", encrypted")})");

                SegmentScheduler? scheduler = null;
                var updates = new SegmentUpdate[1];
                var frame = Array.Empty<Rgb>();
                var single = new Rgb[1];
                var mixed = Array.Empty<Rgb>();
                var lastWrite = Now();
                TimeSpan? lastTake = null;
                var unsent = false;
                var postColorBrightnessPending = Device.TurnOnWhenSyncStarts;

                link.Notification += OnStreamingNotification;
                try
                {
                    while (!ct.IsCancellationRequested)
                    {
                        // Settings are read every round, so rate changes apply without reconnecting.
                        var device = Device;
                        var frameInterval = TimeSpan.FromSeconds(1.0 / Math.Clamp(device.MaxFps, 1, 60));

                        // One write per slot.
                        ThrowIfEnded();
                        while (flow.WakeAt(nextSlot) - Now() is var wait && wait > TimeSpan.Zero)
                        {
                            await timer.WaitAsync(wait).ConfigureAwait(false);
                            ThrowIfEnded();
                            stats.Woke(Now() - nextSlot);
                        }

                        if (Interlocked.Exchange(ref _segmentCountRequest, null) is { } countRequest)
                        {
                            countRequest.TrySetResult(await QuerySegmentCountAsync().ConfigureAwait(false));
                            continue;
                        }

                        var now = Now();
                        if (stats.IsSummaryDue(now))
                        {
                            Log.Debug(Source, stats.Summarize(now, flow.TakeSummary(now), device.BlePacketsPerSecond));
                        }

                        // Govee BLE firmware drops connections after ~10-55 s without periodic AA 01 keep-alives,
                        // even while colour frames are actively streaming. Their answers also tell how fast this light
                        // can take messages, so a busy one gets AA 01 more often.
                        var topSpeed = _topSpeed.At(TimeProvider.GetElapsedTime(0), EffectiveSetting(device));
                        var step = flow.Next(now, topSpeed, link.ConnectionIntervalMs, SiblingState(link));
                        if (step.Action == BleFlowAction.SendCheck)
                        {
                            await Write(KeepAliveFrame, step.TakesSlot).ConfigureAwait(false);
                            if (step.IsKeepAlive && !replies.Any && ++replies.SilentKeepAlives == SilentKeepAliveLimit)
                            {
                                Log.Warn(Source, "The light hasn't answered any command yet (not even keep-alives); it may not accept Bluetooth control from this PC.");
                            }

                            lastWrite = Now();
                            continue;
                        }

                        if (step.Action == BleFlowAction.Wait)
                        {
                            // Any answer ends the wait. Then the newest colours go out at once.
                            await timer.WaitAsync(step.Until - now).ConfigureAwait(false);
                            ThrowIfEnded();
                            nextSlot = Now();
                            lastTake = null;
                            continue;
                        }

                        // Segments mode sends 1 colour+mask per slot, so always pick up the freshest pending frame;
                        // full-frame modes remain governed by MaxFps.
                        var canTake = mode == BleStreamMode.Segments || lastTake is not { } taken || now - taken >= frameInterval;
                        if (canTake && TryTakeFrame(ref frame))
                        {
                            lastTake = now;
                            unsent = true;
                        }

                        var packetLength = 0;
                        if (frame.Length > 0)
                        {
                            switch (mode)
                            {
                                case BleStreamMode.Segments:
                                    var segments = device.EffectiveSegmentCount;
                                    if (scheduler is null || scheduler.SegmentCount != segments)
                                    {
                                        scheduler = new SegmentScheduler(segments)
                                        {
                                            UsePerceptualDistance = true,
                                            UseLinearMean = true,
                                        };
                                    }

                                    ApplyCongestionTolerance(scheduler, flow.FullRate / device.BlePacketsPerSecond);
                                    if (frame.Length >= segments && scheduler.Plan(frame.AsSpan(0, segments), 1, now.TotalSeconds, updates) == 1)
                                    {
                                        GoveeBle.WriteSegmentColor(plainTxBuffer, updates[0].Color, updates[0].Mask);
                                        packetLength = GoveeBle.FrameLength;
                                    }

                                    break;

                                case BleStreamMode.SingleColor:
                                case BleStreamMode.SingleColorAlt:
                                    scheduler ??= new SegmentScheduler(1)
                                    {
                                        ChangeThreshold = 2,
                                        RefreshSeconds = SingleColorRefresh.TotalSeconds,
                                        UsePerceptualDistance = true,
                                        UseLinearMean = true,
                                    };
                                    ApplySingleColorCongestion(scheduler, flow.FullRate);
                                    single[0] = Average(frame);
                                    if (scheduler.Plan(single, 1, now.TotalSeconds, updates) == 1)
                                    {
                                        var sub = mode == BleStreamMode.SingleColor ? GoveeBle.ModeManual : GoveeBle.ModeManualAlt;
                                        var color = updates[0].Color;
                                        if (mode == BleStreamMode.SingleColorAlt)
                                        {
                                            // Verified on real Govee H6008 (0x0D RGBWW bulb): RGB bytes at 0xFF (255) trigger a
                                            // firmware dimming quirk where #FFFFFF (33 05 0D FF FF FF) is noticeably dimmer than
                                            // #FEFEFE / #FCFCFC. Cap each channel at 254 (0xFE) in SingleColorAlt while keeping
                                            // GoveeBle.ManualColor itself untouched for exact raw protocol vectors.
                                            color = new Rgb(
                                                Math.Min(color.R, (byte)254),
                                                Math.Min(color.G, (byte)254),
                                                Math.Min(color.B, (byte)254));
                                        }

                                        GoveeBle.WriteManualColor(plainTxBuffer, color, sub);
                                        packetLength = GoveeBle.FrameLength;
                                    }

                                    break;

                                case BleStreamMode.RazerExperimental:
                                    if (unsent || now - lastWrite > RazerRefresh)
                                    {
                                        // One Bluetooth message has room for only a few colours (4 in a 20-byte write, more if
                                        // Windows and the light agree on bigger messages), so neighbouring segments are mixed
                                        // down to fit and the whole light is still covered. Subtract AES-GCM framing overhead when encrypted.
                                        var maxPlainLength = link.MaxWriteLength - encryptionOverhead;
                                        var room = Math.Max(1, (maxPlainLength - 7) / 3);
                                        ReadOnlySpan<Rgb> razerColors;
                                        if (frame.Length <= room)
                                        {
                                            razerColors = frame;
                                        }
                                        else
                                        {
                                            if (mixed.Length != room)
                                            {
                                                mixed = new Rgb[room];
                                            }

                                            Downsample(frame, mixed);
                                            razerColors = mixed;
                                        }

                                        var requiredPlainLength = GoveeRazer.FrameSize(razerColors.Length);
                                        if (plainTxBuffer.Length < requiredPlainLength)
                                        {
                                            plainTxBuffer = new byte[requiredPlainLength];
                                        }

                                        packetLength = GoveeRazer.WriteFrame(plainTxBuffer, razerColors, device.RazerGradient);
                                    }

                                    break;
                            }
                        }

                        if (packetLength > 0)
                        {
                            await Write(plainTxBuffer.AsMemory(0, packetLength)).ConfigureAwait(false);
                            lastWrite = now;
                            if (unsent)
                            {
                                CountFrame();
                                unsent = false;
                            }

                            if (postColorBrightnessPending)
                            {
                                postColorBrightnessPending = false;

                                // Some Govee bulbs (e.g. H6008) ignore brightness commands sent before entering
                                // colour mode or while still waking from Power(true); re-send once after the first colour.
                                await WritePaced(GoveeBle.Brightness(100)).ConfigureAwait(false);
                                lastWrite = Now();
                            }

                            continue;
                        }

                        // Nothing to send yet.
                        var until = flow.KeepAliveDue;
                        if (mode != BleStreamMode.Segments && HasPendingFrame && lastTake is { } last)
                        {
                            // New colours are waiting for the frame-rate cap.
                            await DelayUntilAsync(last + frameInterval < until ? last + frameInterval : until).ConfigureAwait(false);
                            continue;
                        }

                        until = until - now < IdleWait ? until : now + IdleWait;
                        _waitingForFrame = timer;
                        while (!HasPendingFrame && until - Now() is var idle && idle > TimeSpan.Zero)
                        {
                            await timer.WaitAsync(idle).ConfigureAwait(false);
                            ThrowIfEnded();
                        }

                        _waitingForFrame = null;
                        ThrowIfEnded();
                    }
                }
                finally
                {
                    _waitingForFrame = null;
                    link.Notification -= OnStreamingNotification;
                    _neverAnswers = flow.NeverAnswers;
                    if (!flow.HasPendingRememberedRate)
                    {
                        _rememberedRate = flow.FullRate;
                        _rememberedIntervalMs = link.ConnectionIntervalMs;
                        RateMemory?.Remember(Device.Address, flow.FullRate, link.ConnectionIntervalMs);
                    }
                    if (mode == BleStreamMode.RazerExperimental && !lost.Task.IsCompleted)
                    {
                        try
                        {
                            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                            var disable = GoveeRazer.Disable;
                            if (session is null)
                            {
                                disable.CopyTo(plainTxBuffer);
                                await link.WriteAsync(plainTxBuffer.AsMemory(0, disable.Length), cts.Token).ConfigureAwait(false);
                            }
                            else
                            {
                                var sealedLength = session.SealedLength(disable.Length);
                                if (sealedTxBuffer.Length < sealedLength)
                                {
                                    sealedTxBuffer = new byte[sealedLength];
                                }

                                session.Seal(disable, sealedTxBuffer);
                                await link.WriteAsync(sealedTxBuffer.AsMemory(0, sealedLength), cts.Token).ConfigureAwait(false);
                            }
                        }
                        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException)
                        {
                        }
                    }

                    if (PowerOffOnStop && !lost.Task.IsCompleted)
                    {
                        try
                        {
                            using var cts = new CancellationTokenSource(PowerOffWriteTimeout);
                            if (session is null)
                            {
                                await link.WriteAsync(PowerOffFrame, cts.Token).ConfigureAwait(false);
                            }
                            else
                            {
                                var sealedLength = session.SealedLength(PowerOffFrame.Length);
                                if (sealedTxBuffer.Length < sealedLength)
                                {
                                    sealedTxBuffer = new byte[sealedLength];
                                }

                                session.Seal(PowerOffFrame, sealedTxBuffer);
                                await link.WriteAsync(sealedTxBuffer.AsMemory(0, sealedLength), cts.Token).ConfigureAwait(false);
                            }

                            MarkSessionPoweredOff();
                        }
                        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException)
                        {
                        }
                    }
                }
            }
            catch (IOException) when (!ct.IsCancellationRequested && !replies.Any && replies.SilentKeepAlives >= SilentKeepAliveLimit)
            {
                link.InvalidateCachedServices();
                throw new IOException(NoReplyMessage);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                Log.Info(Source, stats.DescribeLoss(Now(), flow, link, SiblingState(link) != BleSibling.None));
                var dropped = TimeProvider.GetElapsedTime(0);
                var effectiveSetting = EffectiveSetting(Device);
                if (_topSpeed.Dropped(dropped, effectiveSetting))
                {
                    Log.Info(Source, $"The light keeps dropping its connection, so it gets at most {_topSpeed.At(dropped, effectiveSetting):0} messages/s for now.");
                }

                throw;
            }
            finally
            {
                timeoutCts.Dispose();
            }
        }
        finally
        {
            link.Disconnected -= OnDisconnected;
            if (ct.IsCancellationRequested)
            {
                link.MarkIntentionalClose();
            }
        }
    }

    /// <summary>
    /// Highest message rate this light can actually use: full-frame modes are already capped by <see cref="DeviceConfig.MaxFps"/>
    /// (+1/s for keep-alives), so drop-based slowdowns start from that ceiling instead of an unreachable packet setting.
    /// </summary>
    private static double EffectiveSetting(DeviceConfig device) =>
        device.BleMode == BleStreamMode.Segments
            ? device.BlePacketsPerSecond
            : Math.Min(device.BlePacketsPerSecond, Math.Clamp(device.MaxFps, 1, 60) + 1);

    /// <param name="rateShare">Share of the light's messages-per-second setting that it gets right now.</param>
    private static void ApplyCongestionTolerance(SegmentScheduler scheduler, double rateShare)
    {
        if (rateShare >= 0.85)
        {
            scheduler.ChangeThreshold = 3;
            scheduler.GroupTolerance = 6;
            return;
        }

        var t = Math.Clamp((0.85 - rateShare) / 0.5, 0.0, 1.0);
        scheduler.ChangeThreshold = 3 + (int)Math.Round(t * 2.0);
        scheduler.GroupTolerance = 6 + (int)Math.Round(t * 6.0);
    }

    private static void ApplySingleColorCongestion(SegmentScheduler scheduler, double fullRate)
    {
        // Keep ChangeThreshold at 2 so perceptual dark fades (e.g. 10 -> 9, distance 3) stay crisp even
        // at 3-4 msg/s while skipping 1-2 LSB midtone/bright jitter; halve static refreshes on rate-limited bulbs.
        scheduler.ChangeThreshold = 2;
        scheduler.RefreshSeconds = fullRate <= 6.0 ? 4.0 : SingleColorRefresh.TotalSeconds;
    }

    /// <summary>
    /// Whether another light is connecting on the shared adapter. Streaming at full rate meanwhile starves that light and
    /// piles stale WriteWithoutResponse frames into Windows' buffer.
    /// </summary>
    private BleSibling SiblingState(IBleLink link) =>
        !link.IsRadioConnecting && _connectGate is not { CurrentCount: 0 } ? BleSibling.None
        : ConnectHistory.LastFailed ? BleSibling.ConnectingAfterFailure
        : BleSibling.Connecting;

    /// <summary>Decodes a segment readback notification (decrypting on an encrypted session); null when it is not a valid readback.</summary>
    private static byte[]? DecodeSegmentReadback(byte[] data, GoveeBleSession? session)
    {
        if (data is null || data.Length < 2)
        {
            return null;
        }

        if (session is null)
        {
            return GoveeBle.IsSegmentReadback(data) ? data : null;
        }

        Span<byte> plain = data.Length <= 256 ? stackalloc byte[256] : new byte[data.Length];
        if (!session.TryOpen(data, plain, out var written))
        {
            return null;
        }

        var frame = plain[..written];
        return GoveeBle.IsSegmentReadback(frame) ? frame.ToArray() : null;
    }

    /// <summary>What the light has answered during one session (written by the notification thread).</summary>
    private sealed class ReplyTracker
    {
        private volatile bool _any;
        private volatile TaskCompletionSource<byte[]>? _readback;

        /// <summary>The light has sent at least one notification.</summary>
        public bool Any
        {
            get => _any;
            set => _any = value;
        }

        /// <summary>Keep-alives sent before the first reply.</summary>
        public int SilentKeepAlives { get; set; }

        /// <summary>Completed with the next segment readback page while one is awaited.</summary>
        public TaskCompletionSource<byte[]>? Readback
        {
            get => _readback;
            set => _readback = value;
        }
    }

    /// <summary>The first two bytes of a notification, which tell what it answers; null when it can't be read.</summary>
    private static (byte Head, byte Command)? ReadKind(byte[] data, GoveeBleSession? session)
    {
        if (data is null || data.Length < 2)
        {
            return null;
        }

        if (session is null || (data[0] == GoveeBle.HeadQuery && data[1] == GoveeBle.CmdKeepAlive))
        {
            return (data[0], data[1]);
        }

        Span<byte> plain = data.Length <= 256 ? stackalloc byte[256] : new byte[data.Length];
        return session.TryOpen(data, plain, out var written) && written >= 2 ? (plain[0], plain[1]) : null;
    }

    private static string Describe(BleStreamMode mode) => mode switch
    {
        BleStreamMode.Segments => "Bluetooth segments",
        BleStreamMode.SingleColor => "Bluetooth single colour",
        BleStreamMode.SingleColorAlt => "Bluetooth single colour (alt)",
        _ => "Bluetooth razer (experimental)",
    };

    /// <summary>Runs pre-connection discovery outside the connect gate so offline lights don't block other lights.</summary>
    private async Task PrepareLinkAsync(IBleLink link, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(PrepareTimeout);
        try
        {
            var prepare = link.PrepareAsync(timeout.Token);
            if (!prepare.IsCompleted)
            {
                SetState(OutputState.Connecting, "Looking for Bluetooth light...");
            }

            await prepare.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Looking for the light took longer than {PrepareTimeout.TotalSeconds:0} s. The light may be off, out of range, or connected to a phone.");
        }
    }

    /// <summary>Establishes the low-level GATT connection (one light at a time when a gate is shared).</summary>
    private async Task ConnectGattAsync(IBleLink link, CancellationToken ct)
    {
        var gate = _connectGate;
        var holding = false;
        if (gate is not null)
        {
            holding = await gate.WaitAsync(0, ct).ConfigureAwait(false);
            if (!holding)
            {
                SetState(OutputState.Connecting, "Waiting for another Bluetooth light to finish connecting...");
                await gate.WaitAsync(ct).ConfigureAwait(false);
                holding = true;
            }
        }

        try
        {
            SetState(OutputState.Connecting, "Connecting over Bluetooth...");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ConnectTimeout);
            try
            {
                await link.ConnectAsync(timeout.Token).ConfigureAwait(false);
                ConnectHistory.LastFailed = false;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                link.InvalidateCachedServices();
                throw new TimeoutException(
                    $"Connecting took longer than {ConnectTimeout.TotalSeconds:0} s. The light may be out of range or connected to a phone.");
            }
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            ConnectHistory.LastFailed = true;
            throw;
        }
        finally
        {
            if (holding)
            {
                gate!.Release();
            }
        }
    }

    private async Task<(GoveeBleSession? Session, int EncryptionOverhead)> NegotiateWithTimeoutAsync(IBleLink link, Task lost, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(NegotiateTimeout);
        try
        {
            return await NegotiateAsync(link, lost, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            link.InvalidateCachedServices();
            throw new TimeoutException(
                $"Bluetooth handshake took longer than {NegotiateTimeout.TotalSeconds:0} s. The light may be out of range or busy.");
        }
    }

    protected override Task PowerOffIdleAsync(CancellationToken ct) =>
        PowerOffDeviceAsync(Device, _links, Log, _connectGate, ct, TimeProvider);

    /// <summary>
    /// Opens a short-lived BLE link (acquiring <paramref name="connectGate"/> for GATT connect), negotiates
    /// encryption if required, writes <see cref="GoveeBle.Power(bool)"/>(<c>false</c>), and disposes the link.
    /// </summary>
    internal static async Task PowerOffDeviceAsync(
        DeviceConfig device,
        IBleLinkFactory links,
        ILog log,
        SemaphoreSlim? connectGate,
        CancellationToken ct,
        TimeProvider? timeProvider = null)
    {
        var address = device.Address.Trim();
        if (address.Length == 0)
        {
            return;
        }

        var clock = timeProvider ?? TimeProvider.System;
        var needsNotifications = device.BleEncryption != BleEncryptionMode.Off;
        await using var link = links.CreateOneShot(address, needsNotifications);
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnDisconnected() => lost.TrySetResult();
        link.Disconnected += OnDisconnected;
        try
        {
            using (var prepareTimeout = new PhaseTimeout(PowerOffPrepareTimeout, clock, ct))
            {
                try
                {
                    await link.PrepareAsync(prepareTimeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException($"Looking for {device.Name} timed out while powering off.");
                }
            }

            var holding = false;
            if (connectGate is not null)
            {
                await connectGate.WaitAsync(ct).ConfigureAwait(false);
                holding = true;
            }

            try
            {
                using var connectTimeout = new PhaseTimeout(PowerOffConnectTimeout, clock, ct);
                await link.ConnectAsync(connectTimeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                link.InvalidateCachedServices();
                throw new TimeoutException($"Connecting to {device.Name} timed out while powering off.");
            }
            finally
            {
                if (holding)
                {
                    connectGate!.Release();
                }
            }

            GoveeBleSession? session;
            using (var negotiateTimeout = new PhaseTimeout(PowerOffNegotiateTimeout, clock, ct))
            {
                try
                {
                    (session, _) = await NegotiateSessionAsync(device, link, lost.Task, log, device.Name, null, negotiateTimeout.Token, clock).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    link.InvalidateCachedServices();
                    throw new TimeoutException($"Bluetooth handshake for {device.Name} timed out while powering off.");
                }
            }

            using var ownedSession = session;
            using var writeTimeout = new PhaseTimeout(PowerOffWriteTimeout, clock, ct);
            try
            {
                if (session is null)
                {
                    await link.WriteAsync(PowerOffFrame, writeTimeout.Token).ConfigureAwait(false);
                }
                else
                {
                    var sealedBuffer = new byte[session.SealedLength(PowerOffFrame.Length)];
                    session.Seal(PowerOffFrame, sealedBuffer);
                    await link.WriteAsync(sealedBuffer, writeTimeout.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"Writing power-off command to {device.Name} timed out.");
            }
        }
        finally
        {
            link.Disconnected -= OnDisconnected;
            link.MarkIntentionalClose();
        }
    }

    private sealed class PhaseTimeout : IDisposable
    {
        private readonly CancellationTokenSource _cts;
        private readonly CancellationTokenRegistration _registration;

        public PhaseTimeout(TimeSpan timeout, TimeProvider timeProvider, CancellationToken ct)
        {
            _cts = new CancellationTokenSource(timeout, timeProvider);
            _registration = ct.UnsafeRegister(static s => ((CancellationTokenSource)s!).Cancel(), _cts);
        }

        public CancellationToken Token => _cts.Token;

        public void Dispose()
        {
            _registration.Dispose();
            _cts.Dispose();
        }
    }

    private Task<(GoveeBleSession? Session, int EncryptionOverhead)> NegotiateAsync(IBleLink link, Task lost, CancellationToken ct) =>
        NegotiateSessionAsync(Device, link, lost, Log, Source, status => SetState(OutputState.Connecting, status), ct, TimeProvider);

    private static async Task<(GoveeBleSession? Session, int EncryptionOverhead)> NegotiateSessionAsync(
        DeviceConfig device,
        IBleLink link,
        Task lost,
        ILog log,
        string source,
        Action<string>? setConnectingStatus,
        CancellationToken ct,
        TimeProvider? timeProvider = null)
    {
        var clock = timeProvider ?? TimeProvider.System;
        bool encrypt;
        switch (device.BleEncryption)
        {
            case BleEncryptionMode.On:
                encrypt = true;
                break;
            case BleEncryptionMode.Off:
                encrypt = false;
                break;
            default:
                if (lost.IsCompleted)
                {
                    throw new IOException("Bluetooth connection lost while reading protocol version");
                }

                using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    var versionRead = link.ReadVersionAsync(readCts.Token);
                    if (await Task.WhenAny(versionRead, lost).ConfigureAwait(false) == lost)
                    {
                        readCts.Cancel();
                        _ = versionRead.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                        throw new IOException("Bluetooth connection lost while reading protocol version");
                    }

                    var version = await versionRead.ConfigureAwait(false);
                    encrypt = GoveeBleCrypto.RequiresEncryption(version ?? []);
                }

                break;
        }

        if (!encrypt)
        {
            return (null, 0);
        }

        setConnectingStatus?.Invoke("Negotiating encryption...");
        Exception? lastParseError = null;
        foreach (var tagLength in new[] { GoveeBleCrypto.DefaultTagLength, 12 })
        {
            if (lost.IsCompleted)
            {
                throw new IOException("Bluetooth connection lost during encryption handshake");
            }

            var reply = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnNotification(byte[] data)
            {
                if (GoveeBleCrypto.IsHandshakeFrame(data))
                {
                    reply.TrySetResult(data);
                }
            }

            link.Notification += OnNotification;
            try
            {
                var iv = RandomNumberGenerator.GetBytes(GoveeBleCrypto.IvLength);
                var txIvKey = RandomNumberGenerator.GetBytes(GoveeBleCrypto.IvKeyLength);
                await link.WriteAsync(GoveeBleCrypto.BuildHandshakeRequest(iv, txIvKey, tagLength), ct).ConfigureAwait(false);
                var replyWait = reply.Task.WaitAsync(HandshakeTimeout, clock, ct);
                if (await Task.WhenAny(replyWait, lost).ConfigureAwait(false) == lost)
                {
                    throw new IOException("Bluetooth connection lost during encryption handshake");
                }

                var response = await replyWait.ConfigureAwait(false);
                HandshakeReply parsed;
                try
                {
                    parsed = GoveeBleCrypto.ParseHandshakeResponse(response);
                }
                catch (Exception ex) when (ex is InvalidOperationException or FormatException or CryptographicException)
                {
                    lastParseError = ex;
                    log.Debug(source, $"Handshake reply with a {tagLength}-byte tag failed: {ex.Message}");
                    continue;
                }

                log.Info(source, $"Encrypted session established with {parsed.Sku} ({parsed.Mac}).");
                return (GoveeBleSession.FromHandshake(txIvKey, parsed), GoveeBleCrypto.CounterLength + parsed.TagLength);
            }
            catch (TimeoutException)
            {
                log.Debug(source, $"No handshake reply with a {tagLength}-byte tag.");
            }
            finally
            {
                link.Notification -= OnNotification;
            }
        }

        if (lastParseError is not null)
        {
            ExceptionDispatchInfo.Throw(lastParseError);
        }

        link.InvalidateCachedServices();
        throw new InvalidOperationException("The light did not answer the encryption handshake");
    }
}
