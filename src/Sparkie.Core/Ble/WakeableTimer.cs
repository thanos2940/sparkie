namespace Sparkie.Core.Ble;

/// <summary>
/// The one place a Bluetooth session waits: for its next slot, for a reply or for new colours. It reuses a single
/// timer, and waking the session early just makes that timer due now. So the session always continues on a timer
/// thread, never on the thread that delivers Bluetooth notifications, and tests can run it on a simulated clock.
/// </summary>
internal sealed class WakeableTimer : IDisposable
{
    private readonly Lock _gate = new();
    private readonly ITimer _timer;
    private TaskCompletionSource? _waiter;
    private bool _woken;
    private bool _disposed;

    public WakeableTimer(TimeProvider time) =>
        _timer = time.CreateTimer(static timer => ((WakeableTimer)timer!).OnTimer(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

    /// <summary>
    /// Completes after <paramref name="delay"/> or once <see cref="Wake"/> is called, whichever comes first. It may
    /// also complete early (timers fire on a coarse clock), so callers check what they waited for and wait again.
    /// </summary>
    public Task WaitAsync(TimeSpan delay)
    {
        lock (_gate)
        {
            if (_woken || _disposed || delay <= TimeSpan.Zero)
            {
                _woken = false;
                return Task.CompletedTask;
            }

            var waiter = new TaskCompletionSource();
            _waiter = waiter;

            // Timers count whole milliseconds and would cut the rest off.
            _timer.Change(TimeSpan.FromMilliseconds(Math.Ceiling(delay.TotalMilliseconds)), Timeout.InfiniteTimeSpan);
            return waiter.Task;
        }
    }

    /// <summary>Ends the current wait, or the next one if the session isn't waiting right now.</summary>
    public void Wake()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (_waiter is null)
            {
                _woken = true;
                return;
            }

            _timer.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
        }

        _timer.Dispose();
    }

    private void OnTimer()
    {
        TaskCompletionSource? waiter;
        lock (_gate)
        {
            waiter = _waiter;
            _waiter = null;
        }

        waiter?.TrySetResult();
    }
}
