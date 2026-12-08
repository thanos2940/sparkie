using System.Security.Cryptography;
using Sparkie.Core.Color;
using Sparkie.Core.Devices;
using Sparkie.Core.Logging;
using Sparkie.Core.Protocol;

namespace Sparkie.Core.Ble;

/// <summary>
/// Streams colours to a light over Bluetooth LE. Bluetooth carries a few dozen 20-byte writes per second,
/// so segment updates go through <see cref="SegmentScheduler"/> under a packets-per-second budget.
/// </summary>
public sealed class BleLightOutput : LightOutputBase
{
    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan SingleColorRefresh = TimeSpan.FromSeconds(2);

    private readonly IBleLinkFactory _links;

    public BleLightOutput(DeviceConfig device, IBleLinkFactory links, ILog log)
        : base(device, log)
    {
        _links = links;
    }

    protected override async Task RunSessionAsync(CancellationToken ct)
    {
        await using var link = _links.Create(Device.Address.Trim());
        SetState(OutputState.Connecting, "Connecting over Bluetooth...");
        await link.ConnectAsync(ct).ConfigureAwait(false);

        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        link.Disconnected += () => lost.TrySetResult();

        using var session = await NegotiateAsync(link, ct).ConfigureAwait(false);
        async Task Write(byte[] frame)
        {
            if (lost.Task.IsCompleted)
            {
                throw new IOException("Bluetooth connection lost");
            }

            await link.WriteAsync(session is null ? frame : session.Seal(frame), ct).ConfigureAwait(false);
            CountPackets();
        }

        var mode = Device.BleMode;
        if (Device.TurnOnWhenSyncStarts)
        {
            await Write(GoveeBle.Power(true)).ConfigureAwait(false);
        }

        if (mode == BleStreamMode.RazerExperimental)
        {
            await Write(GoveeRazer.Enable.ToArray()).ConfigureAwait(false);
        }

        SetState(OutputState.Running, session is null ? Describe(mode) : Describe(mode) + " (encrypted)");
        Log.Info(Source, $"Connected over Bluetooth ({Describe(mode)}{(session is null ? string.Empty : ", encrypted")})");

        var segments = Math.Clamp(Device.SegmentCount, 1, GoveeBle.MaxMaskSegments);
        var scheduler = new SegmentScheduler(mode == BleStreamMode.Segments ? segments : 1);
        var updates = new SegmentUpdate[GoveeBle.MaxMaskSegments];
        var frame = Array.Empty<Rgb>();
        var single = new Rgb[1];
        var packetsPerSecond = Math.Clamp(Device.BlePacketsPerSecond, 1, 200);
        var maxFps = Math.Clamp(Device.MaxFps, 1, 60);
        var minInterval = TimeSpan.FromSeconds(1.0 / maxFps);
        var tokens = 2.0;
        var lastRefill = Clock.Elapsed;
        var lastWrite = Clock.Elapsed;
        var lastTick = TimeSpan.Zero;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var waitFrame = WaitForFrameAsync(TimeSpan.FromMilliseconds(250), ct);
                var finished = await Task.WhenAny(waitFrame, lost.Task).ConfigureAwait(false);
                if (finished == lost.Task)
                {
                    throw new IOException("Bluetooth connection lost");
                }

                await waitFrame.ConfigureAwait(false);
                var sinceTick = Clock.Elapsed - lastTick;
                if (sinceTick < minInterval)
                {
                    await Task.Delay(minInterval - sinceTick, ct).ConfigureAwait(false);
                }

                var now = Clock.Elapsed;
                lastTick = now;
                tokens = Math.Min(tokens + ((now - lastRefill).TotalSeconds * packetsPerSecond), Math.Max(2, packetsPerSecond / 5.0));
                lastRefill = now;

                var fresh = TryTakeFrame(ref frame);
                var wrote = 0;
                if (frame.Length > 0 && tokens >= 1)
                {
                    switch (mode)
                    {
                        case BleStreamMode.Segments:
                            if (frame.Length >= segments)
                            {
                                var count = scheduler.Plan(frame.AsSpan(0, segments), (int)tokens, now.TotalSeconds, updates);
                                for (var i = 0; i < count; i++)
                                {
                                    await Write(GoveeBle.SegmentColor(updates[i].Color, updates[i].Mask)).ConfigureAwait(false);
                                }

                                wrote = count;
                            }

                            break;

                        case BleStreamMode.SingleColor:
                        case BleStreamMode.SingleColorAlt:
                            single[0] = Average(frame);
                            scheduler.RefreshSeconds = SingleColorRefresh.TotalSeconds;
                            if (scheduler.Plan(single, 1, now.TotalSeconds, updates) == 1)
                            {
                                var sub = mode == BleStreamMode.SingleColor ? GoveeBle.ModeManual : GoveeBle.ModeManualAlt;
                                await Write(GoveeBle.ManualColor(updates[0].Color, sub)).ConfigureAwait(false);
                                wrote = 1;
                            }

                            break;

                        case BleStreamMode.RazerExperimental:
                            if (fresh || now - lastWrite > TimeSpan.FromSeconds(1))
                            {
                                var packet = GoveeRazer.Frame(frame.AsSpan(0, Math.Min(frame.Length, Math.Max(1, (link.MaxWriteLength - 7) / 3))), Device.RazerGradient);
                                await Write(packet).ConfigureAwait(false);
                                wrote = 1;
                            }

                            break;
                    }
                }

                if (wrote > 0)
                {
                    tokens -= wrote;
                    lastWrite = now;
                    if (fresh)
                    {
                        CountFrame();
                    }
                }
                else if (now - lastWrite > KeepAliveInterval)
                {
                    await Write(GoveeBle.KeepAlive()).ConfigureAwait(false);
                    lastWrite = now;
                }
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

    private async Task<GoveeBleSession?> NegotiateAsync(IBleLink link, CancellationToken ct)
    {
        var encrypt = Device.BleEncryption switch
        {
            BleEncryptionMode.On => true,
            BleEncryptionMode.Off => false,
            _ => GoveeBleCrypto.RequiresEncryption(await link.ReadVersionAsync(ct).ConfigureAwait(false) ?? []),
        };

        if (!encrypt)
        {
            return null;
        }

        SetState(OutputState.Connecting, "Negotiating encryption...");
        foreach (var tagLength in new[] { GoveeBleCrypto.DefaultTagLength, 12 })
        {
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
                var response = await reply.Task.WaitAsync(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
                var parsed = GoveeBleCrypto.ParseHandshakeResponse(response);
                Log.Info(Source, $"Encrypted session established with {parsed.Sku} ({parsed.Mac}).");
                return GoveeBleSession.FromHandshake(txIvKey, parsed);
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

    private static string Describe(BleStreamMode mode) => mode switch
    {
        BleStreamMode.Segments => "Bluetooth segments",
        BleStreamMode.SingleColor => "Bluetooth single colour",
        BleStreamMode.SingleColorAlt => "Bluetooth single colour (alt)",
        _ => "Bluetooth razer (experimental)",
    };
}
