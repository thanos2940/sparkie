using System.Collections.Concurrent;

namespace Sparkie.Core.Ble;

/// <summary>
/// Tracks short-lived Bluetooth sessions per device address and escalates reconnect backoff / quarantine for
/// persistently flapping peripherals so they stop repeatedly acquiring the shared connect gate and throttling
/// healthy sibling lights down to 4 messages/s.
/// </summary>
internal sealed class BleReconnectCoordinator
{
    /// <summary>Sessions ending sooner than this count toward flapping detection.</summary>
    public static readonly TimeSpan ShortSessionThreshold = TimeSpan.FromSeconds(45);

    /// <summary>Staying connected at least this long clears prior flapping history.</summary>
    public static readonly TimeSpan StableSessionThreshold = TimeSpan.FromSeconds(90);

    /// <summary>Sliding window in which short drops accumulate toward quarantine.</summary>
    public static readonly TimeSpan FlapWindow = TimeSpan.FromMinutes(3);

    /// <summary>Short drops within <see cref="FlapWindow"/> that trigger quarantine.</summary>
    public const int QuarantineDropCount = 4;

    private static readonly TimeSpan[] ShortDropDelays =
    [
        TimeSpan.FromMilliseconds(500),
        TimeSpan.FromSeconds(3),
        TimeSpan.FromSeconds(8),
    ];

    private static readonly TimeSpan[] QuarantineDelays =
    [
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(60),
        TimeSpan.FromSeconds(120),
    ];

    private readonly ConcurrentDictionary<string, DeviceHistory> _states = new(StringComparer.OrdinalIgnoreCase);
    private int _quarantineActivations;

    /// <summary>Total number of times quarantine backoff has been applied across all addresses.</summary>
    public int QuarantineActivations => Volatile.Read(ref _quarantineActivations);

    /// <summary>
    /// Records an ended session for <paramref name="address"/> and returns the reconnect delay to wait outside the
    /// shared connect gate. Sets <paramref name="quarantined"/> to true when flapping quarantine is active.
    /// </summary>
    public TimeSpan RecordSessionEnded(
        string address,
        TimeSpan now,
        TimeSpan sessionDuration,
        TimeSpan defaultDelay,
        out bool quarantined)
    {
        quarantined = false;
        var key = BleAddress.Normalize(address);
        if (key.Length == 0)
        {
            return defaultDelay;
        }

        if (sessionDuration >= StableSessionThreshold)
        {
            _states.TryRemove(key, out _);
            return defaultDelay;
        }

        var history = _states.GetOrAdd(key, static _ => new DeviceHistory());
        lock (history.Gate)
        {
            // Prune drops outside the sliding flap window.
            while (history.ShortDrops.Count > 0 && now - history.ShortDrops.Peek() > FlapWindow)
            {
                history.ShortDrops.Dequeue();
            }

            if (sessionDuration >= ShortSessionThreshold)
            {
                // Medium session (45..89 s): not a new short drop, so return defaultDelay without escalating,
                // while keeping active quarantine/escalation history intact until StableSessionThreshold (90 s) or Reset().
                return defaultDelay;
            }

            history.ShortDrops.Enqueue(now);

            if (history.Quarantined || history.ShortDrops.Count >= QuarantineDropCount)
            {
                history.Quarantined = true;
                var idx = Math.Min(history.QuarantineStep, QuarantineDelays.Length - 1);
                history.QuarantineStep++;
                Interlocked.Increment(ref _quarantineActivations);
                quarantined = true;
                var qDelay = QuarantineDelays[idx];
                return qDelay > defaultDelay ? qDelay : defaultDelay;
            }

            history.Quarantined = false;
            var stepIdx = Math.Clamp(history.ShortDrops.Count - 1, 0, ShortDropDelays.Length - 1);
            var escalated = ShortDropDelays[stepIdx];
            return escalated > defaultDelay ? escalated : defaultDelay;
        }
    }

    /// <summary>Clears flapping history and quarantine for <paramref name="address"/> (e.g. on intentional stop or settings edit).</summary>
    public void Reset(string address)
    {
        var key = BleAddress.Normalize(address);
        if (key.Length > 0)
        {
            _states.TryRemove(key, out _);
        }
    }

    /// <summary>True when <paramref name="address"/> is currently in flapping quarantine.</summary>
    public bool IsQuarantined(string address)
    {
        var key = BleAddress.Normalize(address);
        if (key.Length == 0 || !_states.TryGetValue(key, out var history))
        {
            return false;
        }

        lock (history.Gate)
        {
            return history.Quarantined;
        }
    }

    private sealed class DeviceHistory
    {
        public Lock Gate { get; } = new();

        public Queue<TimeSpan> ShortDrops { get; } = new(QuarantineDropCount + 1);

        public int QuarantineStep { get; set; }

        public bool Quarantined { get; set; }
    }
}
