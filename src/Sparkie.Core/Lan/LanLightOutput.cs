using System.Net;
using Sparkie.Core.Color;
using Sparkie.Core.Devices;
using Sparkie.Core.Logging;
using Sparkie.Core.Protocol;

namespace Sparkie.Core.Lan;

/// <summary>Streams colours to a Wi-Fi light over Govee's LAN API.</summary>
public sealed class LanLightOutput : LightOutputBase
{
    private static readonly TimeSpan RazerKeepAlive = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan SlowKeepAlive = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StatusPollInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan BlindRearmInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan GapRearm = TimeSpan.FromSeconds(5);

    private readonly GoveeLanClient _lan;

    public LanLightOutput(DeviceConfig device, GoveeLanClient lan, ILog log)
        : base(device, log)
    {
        _lan = lan;
    }

    protected override async Task RunSessionAsync(CancellationToken ct)
    {
        if (!IPAddress.TryParse(Device.Address.Trim(), out var ip))
        {
            throw new InvalidOperationException($"'{Device.Address}' is not an IP address");
        }

        var mode = Device.LanMode;
        if (Device.TurnOnWhenSyncStarts)
        {
            _lan.Send(ip, GoveeLan.Turn(true));
        }

        var status = await _lan.QueryStatusAsync(ip, TimeSpan.FromSeconds(1.5), ct).ConfigureAwait(false);
        if (status is null)
        {
            WarnThrottled("nostatus", $"No reply from {ip}. Check the IP, that LAN Control is on in the Govee Home app, " +
                "and that the Windows firewall allows Sparkie. Sending anyway.");
        }

        bool? statusSupported = null;
        if (mode == LanStreamMode.Razer)
        {
            _lan.Send(ip, GoveeLan.Razer(GoveeRazer.Enable));
            await Task.Delay(Math.Clamp(Device.RazerStartDelayMs, 0, 5000), ct).ConfigureAwait(false);
        }

        SetState(OutputState.Running, status is null ? "Sending (light hasn't replied)" : DescribeMode(mode));
        Log.Info(Source, $"Streaming to {ip} using {DescribeMode(mode)}");

        var frame = Array.Empty<Rgb>();
        var lastSent = Array.Empty<Rgb>();
        var minInterval = TimeSpan.FromSeconds(1.0 / Math.Clamp(mode == LanStreamMode.ColorWc ? Math.Min(Device.MaxFps, 15) : Device.MaxFps, 1, 120));
        var lastSendTime = TimeSpan.Zero;
        var lastArm = Clock.Elapsed;
        var lastStatusPoll = Clock.Elapsed;
        var scheduler = mode == LanStreamMode.PtRealSegments ? new SegmentScheduler(Math.Clamp(Device.SegmentCount, 1, GoveeBle.MaxMaskSegments)) : null;
        var updates = new SegmentUpdate[GoveeBle.MaxMaskSegments];
        var keepAlive = mode == LanStreamMode.Razer ? RazerKeepAlive : SlowKeepAlive;
        Task<bool?>? pendingPoll = null;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var got = await WaitForFrameAsync(keepAlive, ct).ConfigureAwait(false);

                // Respect the frame-rate cap.
                var sinceLast = Clock.Elapsed - lastSendTime;
                if (sinceLast < minInterval)
                {
                    await Task.Delay(minInterval - sinceLast, ct).ConfigureAwait(false);
                }

                var fresh = got && TryTakeFrame(ref frame);
                var now = Clock.Elapsed;
                if (!fresh && now - lastSendTime < keepAlive)
                {
                    continue;
                }

                if (frame.Length == 0)
                {
                    continue;
                }

                if (mode == LanStreamMode.Razer)
                {
                    // Re-arm after a long gap (PC sleep) or when the light reports it dropped out of razer mode.
                    var rearm = now - lastSendTime > GapRearm && lastSendTime != TimeSpan.Zero;
                    if (pendingPoll is { IsCompleted: true })
                    {
                        var armed = pendingPoll.Result;
                        statusSupported ??= armed.HasValue;
                        if (armed == false)
                        {
                            Log.Info(Source, "Light left streaming mode; re-enabling.");
                            rearm = true;
                        }

                        pendingPoll = null;
                    }

                    if (statusSupported == false && now - lastArm > BlindRearmInterval)
                    {
                        rearm = true;
                    }

                    if (rearm)
                    {
                        _lan.Send(ip, GoveeLan.Razer(GoveeRazer.Enable));
                        lastArm = now;
                    }

                    if (pendingPoll is null && statusSupported != false && now - lastStatusPoll > StatusPollInterval)
                    {
                        lastStatusPoll = now;
                        pendingPoll = _lan.QueryRazerArmedAsync(ip, TimeSpan.FromSeconds(1), ct);
                    }

                    _lan.Send(ip, GoveeLan.Razer(GoveeRazer.Frame(frame, Device.RazerGradient)));
                    CountPackets();
                }
                else if (mode == LanStreamMode.ColorWc)
                {
                    var color = Average(frame);
                    if (fresh && lastSent.Length == 1 && lastSent[0].DistanceTo(color) <= 2 && now - lastSendTime < keepAlive)
                    {
                        continue;
                    }

                    _lan.Send(ip, GoveeLan.ColorWc(color));
                    lastSent = [color];
                    CountPackets();
                }
                else
                {
                    var targets = frame.AsSpan(0, Math.Min(frame.Length, scheduler!.SegmentCount));
                    if (targets.Length != scheduler.SegmentCount)
                    {
                        continue;
                    }

                    var budget = Math.Max(1, Device.BlePacketsPerSecond / Math.Max(1, Device.MaxFps));
                    var count = scheduler.Plan(targets, budget, now.TotalSeconds, updates);
                    if (count == 0)
                    {
                        lastSendTime = now;
                        continue;
                    }

                    var frames = new byte[count][];
                    for (var i = 0; i < count; i++)
                    {
                        frames[i] = GoveeBle.SegmentColor(updates[i].Color, updates[i].Mask);
                    }

                    _lan.Send(ip, GoveeLan.PtReal(frames));
                    CountPackets(count);
                }

                lastSendTime = now;
                CountFrame();
            }
        }
        finally
        {
            if (mode == LanStreamMode.Razer)
            {
                // Hands the light back to whatever mode it was in before.
                _lan.Send(ip, GoveeLan.Razer(GoveeRazer.Disable));
            }
        }
    }

    private static string DescribeMode(LanStreamMode mode) => mode switch
    {
        LanStreamMode.Razer => "Wi-Fi segment streaming",
        LanStreamMode.ColorWc => "Wi-Fi single colour",
        _ => "Wi-Fi segment commands",
    };
}
