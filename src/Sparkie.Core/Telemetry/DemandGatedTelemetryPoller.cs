using Sparkie.Core.Logging;

namespace Sparkie.Core.Telemetry;

/// <summary>
/// Result of a single native telemetry poll executed under the native lock.
/// </summary>
/// <param name="Snapshot">Collected telemetry snapshot.</param>
/// <param name="NeedsPrimingFollowUp">
/// True when rate counters returned null on the initial priming tick and a single short follow-up tick should be scheduled.
/// </param>
internal readonly record struct TelemetryPollResult(
    HardwareTelemetrySnapshot Snapshot,
    bool NeedsPrimingFollowUp);

/// <summary>
/// Demand-gated background polling coordinator for hardware telemetry providers.
/// Keeps <see cref="_leaseGate"/> and <see cref="_nativeGate"/> strictly separated so lease acquisition/release
/// never blocks on slow native sensor initialization or polling, and never raises <see cref="Updated"/> while
/// holding either lock.
/// </summary>
internal sealed class DemandGatedTelemetryPoller : IDisposable
{
    private const string Source = "Telemetry";

    private readonly ILog _log;
    private readonly Action _initializeLocked;
    private readonly Func<bool, TelemetryPollResult> _pollLocked;
    private readonly Action _cleanupLocked;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _primingFollowUpDelay;

    private readonly Lock _leaseGate = new();
    private readonly Lock _nativeGate = new();
    private readonly ITimer _timer;

    private HardwareTelemetrySnapshot _current = HardwareTelemetrySnapshot.Unavailable;
    private int _activeLeases;
    private int _polling;
    private volatile bool _initialized;
    private volatile bool _disposed;

    public DemandGatedTelemetryPoller(
        ILog log,
        Action initializeLocked,
        Func<bool, TelemetryPollResult> pollLocked,
        Action cleanupLocked,
        TimeSpan pollInterval,
        TimeSpan primingFollowUpDelay,
        TimeProvider? timeProvider = null)
    {
        _log = log;
        _initializeLocked = initializeLocked;
        _pollLocked = pollLocked;
        _cleanupLocked = cleanupLocked;
        _pollInterval = pollInterval;
        _primingFollowUpDelay = primingFollowUpDelay;

        // One-shot, set again after each poll: a slow poll then delays the next one instead of overlapping it.
        _timer = (timeProvider ?? TimeProvider.System).CreateTimer(OnTimerTick, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public HardwareTelemetrySnapshot Current => Volatile.Read(ref _current);

    public bool IsInitialized => _initialized;

    public int ActiveLeaseCount => Volatile.Read(ref _activeLeases);

    public event Action<HardwareTelemetrySnapshot>? Updated;

    public IDisposable AcquireLease()
    {
        lock (_leaseGate)
        {
            if (_disposed)
            {
                return NoOpTelemetryLease.Instance;
            }

            _activeLeases++;
            if (_activeLeases == 1)
            {
                _timer.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan);
            }
        }

        return new Lease(this);
    }

    private void ReleaseLease()
    {
        lock (_leaseGate)
        {
            if (_disposed)
            {
                return;
            }

            if (_activeLeases > 0)
            {
                _activeLeases--;
                if (_activeLeases == 0)
                {
                    _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                }
            }
        }
    }

    private void OnTimerTick(object? state)
    {
        if (_disposed || Volatile.Read(ref _activeLeases) <= 0 || Interlocked.Exchange(ref _polling, 1) != 0)
        {
            return;
        }

        var nextPoll = _pollInterval;
        try
        {
            nextPoll = Poll(reprobe: false);
        }
        catch (Exception ex)
        {
            _log.Warn(Source, $"Hardware telemetry poll failed: {ex.Message}");
        }
        finally
        {
            Volatile.Write(ref _polling, 0);
            ScheduleNext(nextPoll);
        }
    }

    /// <summary>
    /// Closes and reopens the sensors and publishes a fresh snapshot, whether or not a lease is held. Blocks on the
    /// native work, but leases can still be taken and released meanwhile.
    /// </summary>
    public void Reprobe()
    {
        try
        {
            ScheduleNext(Poll(reprobe: true));
        }
        catch (Exception ex)
        {
            _log.Warn(Source, $"Couldn't reopen hardware sensors: {ex.Message}");
        }
    }

    /// <returns>How long to wait before the next poll.</returns>
    private TimeSpan Poll(bool reprobe)
    {
        TelemetryPollResult result;
        lock (_nativeGate)
        {
            if (_disposed)
            {
                return _pollInterval;
            }

            if (reprobe && _initialized)
            {
                _initialized = false;
                _cleanupLocked();
            }

            var justInitialized = !_initialized;
            if (justInitialized)
            {
                _initializeLocked();
                _initialized = true;
            }

            result = _pollLocked(justInitialized);

            // Written under the gate so a poll that was already running can't replace a newer snapshot.
            Volatile.Write(ref _current, result.Snapshot);
        }

        if (!_disposed)
        {
            Updated?.Invoke(result.Snapshot);
        }

        return result.NeedsPrimingFollowUp ? _primingFollowUpDelay : _pollInterval;
    }

    private void ScheduleNext(TimeSpan delay)
    {
        lock (_leaseGate)
        {
            if (!_disposed && _activeLeases > 0)
            {
                _timer.Change(delay, Timeout.InfiniteTimeSpan);
            }
        }
    }

    public void Dispose()
    {
        lock (_leaseGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _activeLeases = 0;
            _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _timer.Dispose();
        }

        lock (_nativeGate)
        {
            _cleanupLocked();
        }
    }

    private sealed class Lease(DemandGatedTelemetryPoller owner) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner.ReleaseLease();
            }
        }
    }
}
