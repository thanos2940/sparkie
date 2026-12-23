namespace Sparkie.Core.Capture;

/// <summary>
/// Coordinates race-free frame waiting for Windows Graphics Capture (WGC).
/// Resets the arrival signal before draining on every attempt so stale signals never cause 0 ms bailouts
/// and concurrent frame arrivals or item-close events cannot be lost between drain and wait.
/// </summary>
internal sealed class WgcFrameWaiter(TimeProvider? timeProvider = null) : IDisposable
{
    public const int MaxWaitMs = 250;

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly ManualResetEventSlim _signal = new(initialState: false);
    private volatile bool _disposed;

    /// <summary>Signals that a new frame arrived or the capture item closed.</summary>
    public void Signal()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            _signal.Set();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>Clears any pending arrival signal (for example, when stopping a capture session).</summary>
    public void Reset()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            _signal.Reset();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>
    /// Waits for and drains the newest available frame within <paramref name="timeoutMs"/>.
    /// Resets the signal before every drain attempt, bounds the loop to the remaining timeout,
    /// consults <paramref name="getWaitTimeoutMs"/> so in-flight GPU staging slots use a 0 ms wait,
    /// and exits immediately when <paramref name="isClosed"/> becomes true.
    /// </summary>
    public TFrame? WaitForLatestFrame<TFrame>(
        int timeoutMs,
        Func<int, int> getWaitTimeoutMs,
        Func<TFrame?> drainToLatest,
        Func<bool> isClosed)
        where TFrame : class
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(getWaitTimeoutMs);
        ArgumentNullException.ThrowIfNull(drainToLatest);
        ArgumentNullException.ThrowIfNull(isClosed);

        var budgetMs = Math.Clamp(timeoutMs, 0, MaxWaitMs);
        var startTimestamp = _time.GetTimestamp();

        while (true)
        {
            _signal.Reset();

            if (drainToLatest() is { } frame)
            {
                return frame;
            }

            if (isClosed())
            {
                return null;
            }

            var elapsedMs = Math.Max(0, (int)_time.GetElapsedTime(startTimestamp).TotalMilliseconds);
            var remainingMs = Math.Max(0, budgetMs - elapsedMs);
            var waitMs = Math.Min(remainingMs, Math.Max(0, getWaitTimeoutMs(remainingMs)));
            if (waitMs <= 0)
            {
                return null;
            }

            if (!_signal.Wait(waitMs))
            {
                return null;
            }
        }
    }

    /// <summary>Waits briefly while paused (e.g. minimized or waiting to reattach a closed window).</summary>
    public void WaitBriefly(int timeoutMs)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var delay = Math.Clamp(timeoutMs, 1, 50);
        _signal.Reset();
        _signal.Wait(delay);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _signal.Dispose();
    }
}
