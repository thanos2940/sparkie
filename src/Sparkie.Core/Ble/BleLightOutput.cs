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
    private static readonly TimeSpan DefaultKeepAliveInterval = TimeSpan.FromSeconds(2);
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

    private readonly IBleLinkFactory _links;
    private readonly SemaphoreSlim? _connectGate;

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

    protected override async Task RunSessionAsync(CancellationToken ct)
    {
        await using var link = _links.Create(Device.Address.Trim(), Device.EffectiveSegmentCount > 1);

        // Subscribe first, so a drop right after the link reports itself connected isn't missed.
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        link.Disconnected += () => lost.TrySetResult();

        // 1. Pre-connect discovery (e.g. passive advertisement wait) runs OUTSIDE the connect gate so
        //    offline or phone-held lights never block healthy lights.
        await PrepareLinkAsync(link, ct).ConfigureAwait(false);

        // 2. Low-level GATT connect & characteristic discovery runs INSIDE the connect gate.
        await ConnectGattAsync(link, ct).ConfigureAwait(false);

        // 3. Version lookup and encryption handshake run OUTSIDE the connect gate on the established link.
        var (session, encryptionOverhead) = await NegotiateWithTimeoutAsync(link, lost.Task, ct).ConfigureAwait(false);
        using var ownedSession = session;
        var mode = Device.BleMode;
        var nextSlot = Clock.Elapsed;

        async Task Write(byte[] frame)
        {
            if (lost.Task.IsCompleted)
            {
                throw new IOException("Bluetooth connection lost");
            }

            // Book the next slot from when this write starts, so slow writes don't lower the rate further.
            var start = Clock.Elapsed;
            nextSlot = (nextSlot > start ? nextSlot : start) + Slot(Device);
            using var writeTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            writeTimeout.CancelAfter(WriteTimeout);
            try
            {
                await link.WriteAsync(session is null ? frame : session.Seal(frame), writeTimeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new IOException($"A Bluetooth write didn't complete within {WriteTimeout.TotalSeconds:0} s");
            }

            CountPackets();
        }

        async Task WritePaced(byte[] frame)
        {
            await DelayUntilAsync(nextSlot, lost.Task, ct).ConfigureAwait(false);
            await Write(frame).ConfigureAwait(false);
        }

        if (Device.TurnOnWhenSyncStarts)
        {
            await WritePaced(GoveeBle.Power(true)).ConfigureAwait(false);

            // Raise hardware brightness to 100% so lights previously dimmed in the Govee Home app don't
            // stay dim during screen sync. Govee BLE firmware uses either 0..100 (0x64) or 0..255 (0xFF);
            // sending 0x64 then 0xFF reaches 100% on both (0..100 models clamp or ignore values > 0x64).
            await WritePaced(GoveeBle.Brightness(100)).ConfigureAwait(false);
            await WritePaced(GoveeBle.Brightness(byte.MaxValue)).ConfigureAwait(false);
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
        var lastWrite = Clock.Elapsed;
        var lastKeepAlive = lastWrite;
        TimeSpan? lastTake = null;
        var unsent = false;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                // Settings are read every round, so rate changes apply without reconnecting.
                var device = Device;
                var frameInterval = TimeSpan.FromSeconds(1.0 / Math.Clamp(device.MaxFps, 1, 60));

                // One write per slot.
                await DelayUntilAsync(nextSlot, lost.Task, ct).ConfigureAwait(false);
                var now = Clock.Elapsed;

                // Govee BLE firmware drops connections after ~10-55 s without periodic AA 01 keep-alives,
                // even while colour frames are actively streaming.
                if (now - lastKeepAlive >= KeepAliveInterval)
                {
                    await Write(GoveeBle.KeepAlive()).ConfigureAwait(false);
                    lastKeepAlive = now;
                    lastWrite = now;
                    continue;
                }

                // Plan against the newest colours (taken at most MaxFps times a second).
                if ((lastTake is not { } taken || now - taken >= frameInterval) && TryTakeFrame(ref frame))
                {
                    lastTake = now;
                    unsent = true;
                }

                byte[]? packet = null;
                if (frame.Length > 0)
                {
                    switch (mode)
                    {
                        case BleStreamMode.Segments:
                            var segments = device.EffectiveSegmentCount;
                            if (scheduler is null || scheduler.SegmentCount != segments)
                            {
                                scheduler = new SegmentScheduler(segments);
                            }

                            if (frame.Length >= segments && scheduler.Plan(frame.AsSpan(0, segments), 1, now.TotalSeconds, updates) == 1)
                            {
                                packet = GoveeBle.SegmentColor(updates[0].Color, updates[0].Mask);
                            }

                            break;

                        case BleStreamMode.SingleColor:
                        case BleStreamMode.SingleColorAlt:
                            scheduler ??= new SegmentScheduler(1) { RefreshSeconds = SingleColorRefresh.TotalSeconds };
                            single[0] = Average(frame);
                            if (scheduler.Plan(single, 1, now.TotalSeconds, updates) == 1)
                            {
                                var sub = mode == BleStreamMode.SingleColor ? GoveeBle.ModeManual : GoveeBle.ModeManualAlt;
                                packet = GoveeBle.ManualColor(updates[0].Color, sub);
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
                                if (frame.Length <= room)
                                {
                                    packet = GoveeRazer.Frame(frame, device.RazerGradient);
                                }
                                else
                                {
                                    if (mixed.Length != room)
                                    {
                                        mixed = new Rgb[room];
                                    }

                                    Downsample(frame, mixed);
                                    packet = GoveeRazer.Frame(mixed, device.RazerGradient);
                                }
                            }

                            break;
                    }
                }

                if (packet is not null)
                {
                    await Write(packet).ConfigureAwait(false);
                    lastWrite = now;
                    if (unsent)
                    {
                        CountFrame();
                        unsent = false;
                    }

                    continue;
                }

                // Nothing to send yet.
                var until = lastKeepAlive + KeepAliveInterval;
                if (HasPendingFrame && lastTake is { } last)
                {
                    // New colours are waiting for the frame-rate cap.
                    await DelayUntilAsync(last + frameInterval < until ? last + frameInterval : until, lost.Task, ct).ConfigureAwait(false);
                    continue;
                }

                var waitFrame = WaitForFrameAsync(until - now < IdleWait ? until - now : IdleWait, ct);
                if (await Task.WhenAny(waitFrame, lost.Task).ConfigureAwait(false) == lost.Task)
                {
                    throw new IOException("Bluetooth connection lost");
                }

                await waitFrame.ConfigureAwait(false);
            }
        }
        finally
        {
            if (mode == BleStreamMode.RazerExperimental && !lost.Task.IsCompleted)
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    var disable = GoveeRazer.Disable.ToArray();
                    await link.WriteAsync(session is null ? disable : session.Seal(disable), cts.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException)
                {
                }
            }
        }
    }

    private static TimeSpan Slot(DeviceConfig device) => TimeSpan.FromSeconds(1.0 / Math.Clamp(device.BlePacketsPerSecond, 1, 200));

    /// <summary>Waits until <see cref="LightOutputBase.Clock"/> reaches <paramref name="due"/>; throws if the link drops first.</summary>
    private async Task DelayUntilAsync(TimeSpan due, Task lost, CancellationToken ct)
    {
        TimeSpan wait;
        while ((wait = due - Clock.Elapsed) > TimeSpan.Zero)
        {
            // Rounded up and re-checked: timers fire on a coarse clock, a little early or a tick late.
            var timer = Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(wait.TotalMilliseconds)), ct);
            if (await Task.WhenAny(timer, lost).ConfigureAwait(false) == lost)
            {
                throw new IOException("Bluetooth connection lost");
            }

            await timer.ConfigureAwait(false);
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
        var encrypt = Device.BleEncryption switch
        {
            BleEncryptionMode.On => true,
            BleEncryptionMode.Off => false,
            _ => GoveeBleCrypto.RequiresEncryption(await link.ReadVersionAsync(ct).ConfigureAwait(false) ?? []),
        };

        if (!encrypt)
        {
            return (null, 0);
        }

        SetState(OutputState.Connecting, "Negotiating encryption...");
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
                var parsed = GoveeBleCrypto.ParseHandshakeResponse(response);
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

        throw new InvalidOperationException("The light did not answer the encryption handshake");
    }
}
