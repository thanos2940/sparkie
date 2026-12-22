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
    private static readonly TimeSpan DefaultKeepAliveInterval = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan DefaultEchoDrainThreshold = TimeSpan.FromMilliseconds(120);
    private static readonly TimeSpan DefaultEchoRecoveryThreshold = TimeSpan.FromMilliseconds(70);
    private static readonly TimeSpan DefaultEchoFenceDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan DefaultEchoFenceMaxWait = TimeSpan.FromMilliseconds(1200);
    private static readonly TimeSpan BackpressureWriteThreshold = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan MinPostWriteGap = TimeSpan.FromMilliseconds(2);
    private static readonly TimeSpan SingleColorRefresh = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RazerRefresh = TimeSpan.FromSeconds(1);
    private const double MaxEchoDrainMs = 1200.0;
    private const double MinAdaptivePpsFactor = 0.35;
    private const double AdaptivePpsBackoffMultiplier = 0.85;
    private const double SiblingConnectingMaxPps = 4.0;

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
    private static readonly byte[] KeepAliveFrame = GoveeBle.KeepAlive();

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

    internal TimeSpan KeepAliveInterval { get; init; } = DefaultKeepAliveInterval;

    internal TimeSpan EchoDrainThreshold { get; init; } = DefaultEchoDrainThreshold;

    internal TimeSpan EchoRecoveryThreshold { get; init; } = DefaultEchoRecoveryThreshold;

    internal TimeSpan EchoFenceDelay { get; init; } = DefaultEchoFenceDelay;

    internal TimeSpan EchoFenceMaxWait { get; init; } = DefaultEchoFenceMaxWait;

    internal TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>How long to wait for each readback page before giving up.</summary>
    internal TimeSpan ReadbackReplyTimeout { get; init; } = TimeSpan.FromMilliseconds(800);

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

        link.Disconnected += OnDisconnected;
        try
        {
            // 1. Pre-connect discovery (e.g. passive advertisement wait) runs OUTSIDE the connect gate so
            //    offline or phone-held lights never block healthy lights.
            await PrepareLinkAsync(link, ct).ConfigureAwait(false);

            // 2. Low-level GATT connect & characteristic discovery runs INSIDE the connect gate.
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

            var echoGate = new Lock();
            var pendingKeepAlives = new Queue<TimeSpan>(4);
            var hasKeepAliveEcho = false;
            var awaitingKeepAliveEcho = false;
            var keepAliveSentAt = TimeSpan.Zero;
            var drainUntil = TimeSpan.Zero;
            var drainTriggered = false;
            var adaptivePpsFactor = 1.0;
            var echoSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var replies = new ReplyTracker();

            double ReadAdaptivePpsFactor()
            {
                lock (echoGate)
                {
                    return adaptivePpsFactor;
                }
            }

            void OnStreamingNotification(byte[] data)
            {
                replies.Any = true;
                if (replies.Readback is { } readback && DecodeSegmentReadback(data, session) is { } plain)
                {
                    readback.TrySetResult(plain);
                    return;
                }

                if (!IsKeepAliveEcho(data, session))
                {
                    return;
                }

                var arrivedAt = Now();
                TaskCompletionSource? signalToWake = null;
                TimeSpan? drainLoggedRtt = null;
                var drainDuration = TimeSpan.Zero;

                lock (echoGate)
                {
                    hasKeepAliveEcho = true;
                    while (pendingKeepAlives.Count > 0 && arrivedAt - pendingKeepAlives.Peek() > TimeSpan.FromSeconds(4))
                    {
                        pendingKeepAlives.Dequeue();
                    }

                    if (!pendingKeepAlives.TryDequeue(out var sentAt))
                    {
                        awaitingKeepAliveEcho = false;
                        return;
                    }

                    signalToWake = echoSignal;
                    if (pendingKeepAlives.TryPeek(out var nextOldest))
                    {
                        keepAliveSentAt = nextOldest;
                        awaitingKeepAliveEcho = true;
                    }
                    else
                    {
                        awaitingKeepAliveEcho = false;
                    }

                    var rtt = arrivedAt - sentAt;
                    if (rtt > EchoDrainThreshold)
                    {
                        drainDuration = TimeSpan.FromMilliseconds(Math.Min(rtt.TotalMilliseconds * 0.85, MaxEchoDrainMs));
                        var candidate = arrivedAt + drainDuration;
                        if (candidate > drainUntil)
                        {
                            drainUntil = candidate;
                        }

                        adaptivePpsFactor = Math.Max(MinAdaptivePpsFactor, adaptivePpsFactor * AdaptivePpsBackoffMultiplier);
                        drainTriggered = true;
                        drainLoggedRtt = rtt;
                    }
                    else if (rtt < EchoRecoveryThreshold)
                    {
                        adaptivePpsFactor = Math.Min(1.0, adaptivePpsFactor + 0.05);
                    }
                }

                signalToWake?.TrySetResult();
                if (drainLoggedRtt is { } highRtt)
                {
                    Log.Debug(
                        Source,
                        $"Bluetooth queue buildup detected (keep-alive RTT {highRtt.TotalMilliseconds:0} ms); pausing {drainDuration.TotalMilliseconds:0} ms to drain stale packets.");
                }
            }

            async Task Write(ReadOnlyMemory<byte> frame)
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
                var effectiveSlot = EffectiveSlot(Device, link, ReadAdaptivePpsFactor());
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
                await DelayUntilAsync(nextSlot, sessionStart, lost.Task, sessionCts.Token, ct).ConfigureAwait(false);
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
                var lastKeepAlive = lastWrite;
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
                        await DelayUntilAsync(nextSlot, sessionStart, lost.Task, sessionCts.Token, ct).ConfigureAwait(false);
                        if (Interlocked.Exchange(ref _segmentCountRequest, null) is { } countRequest)
                        {
                            countRequest.TrySetResult(await QuerySegmentCountAsync().ConfigureAwait(false));
                            continue;
                        }

                        var now = Now();

                        // Govee BLE firmware drops connections after ~10-55 s without periodic AA 01 keep-alives,
                        // even while colour frames are actively streaming. Also serves as an end-to-end RTT / queue-depth probe.
                        if (now - lastKeepAlive >= KeepAliveInterval)
                        {
                            var probeSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                            lock (echoGate)
                            {
                                var probeSentAt = Now();
                                while (pendingKeepAlives.Count > 0 && (pendingKeepAlives.Count >= 3 || probeSentAt - pendingKeepAlives.Peek() > TimeSpan.FromSeconds(4)))
                                {
                                    pendingKeepAlives.Dequeue();
                                }

                                pendingKeepAlives.Enqueue(probeSentAt);
                                keepAliveSentAt = pendingKeepAlives.Peek();
                                awaitingKeepAliveEcho = true;
                                echoSignal = probeSignal;
                            }

                            await Write(KeepAliveFrame).ConfigureAwait(false);
                            if (!replies.Any && ++replies.SilentKeepAlives == SilentKeepAliveLimit)
                            {
                                Log.Warn(Source, "The light hasn't answered any command yet (not even keep-alives); it may not accept Bluetooth control from this PC.");
                            }
                            var sentAt = Now();
                            lastKeepAlive = sentAt;
                            lastWrite = sentAt;
                            continue;
                        }

                        // Check queue-drain deadline (from high echo RTT) and hard echo fence (caps buffered lag to < ~250 ms).
                        TimeSpan activeDrainUntil;
                        var resetTakeAfterDrain = false;
                        Task? fenceSignalTask = null;
                        var fenceUntil = TimeSpan.Zero;
                        TimeSpan? fenceTimedOutAfter = null;
                        double? fenceTimedOutFactor = null;
                        lock (echoGate)
                        {
                            activeDrainUntil = drainUntil;
                            if (drainTriggered && now >= activeDrainUntil)
                            {
                                drainTriggered = false;
                                resetTakeAfterDrain = true;
                            }

                            if (hasKeepAliveEcho && awaitingKeepAliveEcho)
                            {
                                var awaitingFor = now - keepAliveSentAt;
                                if (awaitingFor >= EchoFenceMaxWait)
                                {
                                    awaitingKeepAliveEcho = false;
                                    pendingKeepAlives.Clear();
                                    adaptivePpsFactor = Math.Max(MinAdaptivePpsFactor, adaptivePpsFactor * AdaptivePpsBackoffMultiplier);
                                    fenceTimedOutAfter = awaitingFor;
                                    fenceTimedOutFactor = adaptivePpsFactor;
                                }
                                else if (awaitingFor >= EchoFenceDelay)
                                {
                                    fenceSignalTask = echoSignal.Task;
                                    fenceUntil = keepAliveSentAt + EchoFenceMaxWait;
                                }
                            }
                        }

                        if (fenceTimedOutAfter is { } timedOutAfter && fenceTimedOutFactor is { } updatedFactor)
                        {
                            Log.Debug(
                                Source,
                                $"Keep-alive echo fence timed out after {timedOutAfter.TotalMilliseconds:0} ms; backing off adaptive PPS factor to {updatedFactor:0.00}.");
                        }

                        if (resetTakeAfterDrain)
                        {
                            lastTake = null;
                        }

                        if (now < activeDrainUntil)
                        {
                            var nextKeepAlive = lastKeepAlive + KeepAliveInterval;
                            var wakeAt = activeDrainUntil < nextKeepAlive ? activeDrainUntil : nextKeepAlive;
                            await DelayUntilAsync(wakeAt, sessionStart, lost.Task, sessionCts.Token, ct).ConfigureAwait(false);
                            continue;
                        }

                        if (fenceSignalTask is not null)
                        {
                            var nextKeepAlive = lastKeepAlive + KeepAliveInterval;
                            var wakeAt = fenceUntil < nextKeepAlive ? fenceUntil : nextKeepAlive;
                            await DelayUntilOrSignalAsync(wakeAt, sessionStart, fenceSignalTask, lost.Task, sessionCts.Token, ct).ConfigureAwait(false);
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

                                    ApplyCongestionTolerance(scheduler, ReadAdaptivePpsFactor());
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
                                        ChangeThreshold = 1,
                                        RefreshSeconds = SingleColorRefresh.TotalSeconds,
                                        UsePerceptualDistance = true,
                                        UseLinearMean = true,
                                    };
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
                        var until = lastKeepAlive + KeepAliveInterval;
                        if (mode != BleStreamMode.Segments && HasPendingFrame && lastTake is { } last)
                        {
                            // New colours are waiting for the frame-rate cap.
                            await DelayUntilAsync(last + frameInterval < until ? last + frameInterval : until, sessionStart, lost.Task, sessionCts.Token, ct).ConfigureAwait(false);
                            continue;
                        }

                        try
                        {
                            await WaitForFrameAsync(until - now < IdleWait ? until - now : IdleWait, sessionCts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested && lost.Task.IsCompleted)
                        {
                            throw new IOException("Bluetooth connection lost");
                        }

                        if (lost.Task.IsCompleted)
                        {
                            throw new IOException("Bluetooth connection lost");
                        }
                    }
                }
                finally
                {
                    link.Notification -= OnStreamingNotification;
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
                }
            }
            catch (IOException) when (!ct.IsCancellationRequested && !replies.Any && replies.SilentKeepAlives >= SilentKeepAliveLimit)
            {
                throw new IOException(NoReplyMessage);
            }
            finally
            {
                timeoutCts.Dispose();
            }
        }
        finally
        {
            link.Disconnected -= OnDisconnected;
        }
    }

    private static void ApplyCongestionTolerance(SegmentScheduler scheduler, double adaptivePpsFactor)
    {
        if (adaptivePpsFactor >= 0.85)
        {
            scheduler.ChangeThreshold = 3;
            scheduler.GroupTolerance = 6;
            return;
        }

        var t = Math.Clamp((0.85 - adaptivePpsFactor) / (0.85 - MinAdaptivePpsFactor), 0.0, 1.0);
        scheduler.ChangeThreshold = 3 + (int)Math.Round(t * 2.0);
        scheduler.GroupTolerance = 6 + (int)Math.Round(t * 6.0);
    }

    private TimeSpan EffectiveSlot(DeviceConfig device, IBleLink link, double adaptivePpsFactor)
    {
        var pps = Math.Clamp(device.BlePacketsPerSecond, 1, 200) * adaptivePpsFactor;

        if (link.ConnectionIntervalMs is { } intervalMs and > 0)
        {
            var maxByInterval = Math.Max(5.0, 1000.0 / Math.Max(intervalMs * 0.75, 10.0));
            pps = Math.Min(pps, maxByInterval);
        }

        // While another BLE light is actively establishing a GATT connection on the shared adapter,
        // throttle streaming lights so they don't pile stale WriteWithoutResponse frames into Windows' buffer.
        if (link.IsRadioConnecting || _connectGate is { CurrentCount: 0 })
        {
            pps = Math.Min(pps, SiblingConnectingMaxPps);
        }

        return TimeSpan.FromSeconds(1.0 / Math.Clamp(pps, 1.0, 200.0));
    }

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

    private static bool IsKeepAliveEcho(byte[] data, GoveeBleSession? session)
    {
        if (data is null || data.Length < 2)
        {
            return false;
        }

        if (data[0] == GoveeBle.HeadQuery && data[1] == GoveeBle.CmdKeepAlive)
        {
            return true;
        }

        if (session is not null)
        {
            Span<byte> plain = data.Length <= 256 ? stackalloc byte[256] : new byte[data.Length];
            if (session.TryOpen(data, plain, out var written))
            {
                return written >= 2 && plain[0] == GoveeBle.HeadQuery && plain[1] == GoveeBle.CmdKeepAlive;
            }
        }

        return false;
    }

    /// <summary>Waits until <see cref="TimeProvider"/> reaches <paramref name="due"/>; throws if the link drops first.</summary>
    private async Task DelayUntilAsync(TimeSpan due, long sessionStart, Task lost, CancellationToken sessionToken, CancellationToken ct)
    {
        TimeSpan wait;
        while ((wait = due - TimeProvider.GetElapsedTime(sessionStart)) > TimeSpan.Zero)
        {
            // Rounded up and re-checked: timers fire on a coarse clock, a little early or a tick late.
            var delay = TimeSpan.FromMilliseconds(Math.Ceiling(wait.TotalMilliseconds));
            try
            {
                await Task.Delay(delay, TimeProvider, sessionToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && lost.IsCompleted)
            {
                throw new IOException("Bluetooth connection lost");
            }
        }

        if (lost.IsCompleted)
        {
            throw new IOException("Bluetooth connection lost");
        }
    }

    private async Task DelayUntilOrSignalAsync(TimeSpan due, long sessionStart, Task signal, Task lost, CancellationToken sessionToken, CancellationToken ct)
    {
        TimeSpan wait;
        while (!signal.IsCompleted && (wait = due - TimeProvider.GetElapsedTime(sessionStart)) > TimeSpan.Zero)
        {
            var delay = TimeSpan.FromMilliseconds(Math.Ceiling(wait.TotalMilliseconds));
            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
            var timer = Task.Delay(delay, TimeProvider, delayCts.Token);
            var completed = await Task.WhenAny(timer, signal).ConfigureAwait(false);
            if (completed == signal)
            {
                await delayCts.CancelAsync().ConfigureAwait(false);
                break;
            }

            try
            {
                await timer.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && lost.IsCompleted)
            {
                throw new IOException("Bluetooth connection lost");
            }
        }

        if (lost.IsCompleted)
        {
            throw new IOException("Bluetooth connection lost");
        }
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
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                link.InvalidateCachedServices();
                throw new TimeoutException(
                    $"Connecting took longer than {ConnectTimeout.TotalSeconds:0} s. The light may be out of range or connected to a phone.");
            }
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
            throw new TimeoutException(
                $"Bluetooth handshake took longer than {NegotiateTimeout.TotalSeconds:0} s. The light may be out of range or busy.");
        }
    }

    private async Task<(GoveeBleSession? Session, int EncryptionOverhead)> NegotiateAsync(IBleLink link, Task lost, CancellationToken ct)
    {
        bool encrypt;
        switch (Device.BleEncryption)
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

        SetState(OutputState.Connecting, "Negotiating encryption...");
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
                var replyWait = reply.Task.WaitAsync(HandshakeTimeout, ct);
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
                    Log.Debug(Source, $"Handshake reply with a {tagLength}-byte tag failed: {ex.Message}");
                    continue;
                }

                Log.Info(Source, $"Encrypted session established with {parsed.Sku} ({parsed.Mac}).");
                return (GoveeBleSession.FromHandshake(txIvKey, parsed), GoveeBleCrypto.CounterLength + parsed.TagLength);
            }
            catch (TimeoutException)
            {
                Log.Debug(Source, $"No handshake reply with a {tagLength}-byte tag.");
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

        throw new InvalidOperationException("The light did not answer the encryption handshake");
    }
}
