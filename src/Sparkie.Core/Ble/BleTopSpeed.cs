namespace Sparkie.Core.Ble;

/// <summary>
/// Slows down a light that keeps dropping its connection, because fewer messages leave a weak link more room. The longer
/// the light stays connected, the faster it may go again.
/// </summary>
internal sealed class BleTopSpeed
{
    /// <summary>A drop this soon after the previous one slows the light down.</summary>
    private static readonly TimeSpan RepeatedDrop = TimeSpan.FromMinutes(5);

    private const double SlowDown = 0.7;
    private const double SpeedUpPerMinute = 1.1;

    /// <summary>Messages per second that drops never take away (verified on H6008 FW 1.00.59: stable at ~3.5/s, drops above ~5/s).</summary>
    private const double Lowest = 3;

    private TimeSpan? _lastDrop;
    private double _limit = double.PositiveInfinity;

    /// <summary>Messages per second the light may get now: its setting, or less after repeated drops.</summary>
    public double At(TimeSpan now, double setting) => _lastDrop is { } drop
        ? Math.Min(setting, _limit * Math.Pow(SpeedUpPerMinute, Math.Floor((now - drop).TotalMinutes)))
        : setting;

    /// <summary>The light dropped its connection. Returns true if it is slowed down for that.</summary>
    public bool Dropped(TimeSpan now, double setting)
    {
        var limit = At(now, setting);
        var repeated = _lastDrop is { } last && now - last <= RepeatedDrop;
        if (repeated)
        {
            limit = Math.Max(Math.Min(Lowest, setting), SlowDown * limit);
        }

        _limit = limit < setting ? limit : double.PositiveInfinity;
        _lastDrop = now;
        return repeated && limit < setting;
    }
}
