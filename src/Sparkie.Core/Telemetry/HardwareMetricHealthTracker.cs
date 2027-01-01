using Sparkie.Core.Lighting;

namespace Sparkie.Core.Telemetry;

/// <summary>Remembers when each sensor last gave a value, to tell one that is starting up from one that has stopped.</summary>
internal sealed class HardwareMetricHealthTracker(TimeProvider timeProvider)
{
    private static readonly HardwareMetricKind[] Metrics = Enum.GetValues<HardwareMetricKind>();

    private readonly Lock _gate = new();
    private readonly long[] _lastValid = new long[Metrics.Length];
    private long _lastObserved;

    /// <summary>Starts every sensor's grace period again, e.g. after the sensors were reopened.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            ResetLocked(timeProvider.GetTimestamp());
        }
    }

    public void Observe(HardwareTelemetrySnapshot snapshot)
    {
        lock (_gate)
        {
            var now = timeProvider.GetTimestamp();

            // Nobody needed the sensors for a while, so nothing was read: that isn't the sensors' fault.
            if (timeProvider.GetElapsedTime(_lastObserved, now) > HardwareTelemetrySnapshot.StallThreshold)
            {
                ResetLocked(now);
            }

            _lastObserved = now;
            for (var i = 0; i < Metrics.Length; i++)
            {
                if (snapshot.HasValidValue(Metrics[i]))
                {
                    _lastValid[i] = now;
                }
            }
        }
    }

    /// <summary>Health of a supported sensor whose latest reading is in <paramref name="current"/>.</summary>
    public HardwareMetricHealth GetHealth(HardwareMetricKind metric, HardwareTelemetrySnapshot current)
    {
        if (current.HasValidValue(metric))
        {
            return HardwareMetricHealth.Live;
        }

        var index = Array.IndexOf(Metrics, metric);
        if (index < 0)
        {
            return HardwareMetricHealth.Unavailable;
        }

        lock (_gate)
        {
            // Measured up to the last poll: while polling is paused a sensor can't be late.
            return timeProvider.GetElapsedTime(_lastValid[index], _lastObserved) > HardwareTelemetrySnapshot.StallThreshold
                ? HardwareMetricHealth.Stalled
                : HardwareMetricHealth.WarmingUp;
        }
    }

    private void ResetLocked(long now)
    {
        _lastObserved = now;
        Array.Fill(_lastValid, now);
    }
}
