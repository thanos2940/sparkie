using System.Diagnostics;

namespace Sparkie.Core.Capture;

/// <summary>
/// Single-flight background refresher that serves the latest cached display-query value immediately without blocking
/// the capture thread, while scheduling periodic queries on the thread pool.
/// </summary>
internal sealed class AsyncDisplayRefresher<T> : IDisposable
{
    private sealed class Box(T value)
    {
        public readonly T Value = value;
    }

    private readonly TimeSpan _interval;
    private readonly Func<T> _query;
    private readonly TimeProvider? _timeProvider;
    private readonly object _publishLock = new();
    private Box _current;
    private long _lastRefreshTimestamp;
    private int _inFlight;
    private int _disposed;

    public AsyncDisplayRefresher(
        T initialValue,
        TimeSpan interval,
        Func<T> query,
        bool triggerInitialRefresh = false,
        TimeProvider? timeProvider = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(interval, TimeSpan.Zero);
        ArgumentNullException.ThrowIfNull(query);

        _interval = interval;
        _query = query;
        _timeProvider = timeProvider;
        _current = new Box(initialValue);
        _lastRefreshTimestamp = GetTimestamp();

        if (triggerInitialRefresh)
        {
            TriggerRefresh();
        }
    }

    /// <summary>Returns the latest cached value without scheduling a refresh.</summary>
    public T Current => Volatile.Read(ref _current).Value;

    /// <summary>Whether a background refresh is currently queued or running.</summary>
    internal bool IsRefreshing => Volatile.Read(ref _inFlight) != 0;

    /// <summary>
    /// Returns the latest cached value immediately without blocking, and schedules a single-flight background refresh
    /// on the thread pool if the refresh interval has elapsed.
    /// </summary>
    public T GetValue()
    {
        if (Volatile.Read(ref _disposed) == 0 &&
            Volatile.Read(ref _inFlight) == 0 &&
            GetElapsedTime(Volatile.Read(ref _lastRefreshTimestamp)) >= _interval)
        {
            TriggerRefresh();
        }

        return Volatile.Read(ref _current).Value;
    }

    /// <summary>Schedules an immediate background refresh if one is not already running and the refresher is not disposed.</summary>
    public void TriggerRefresh()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _inFlight, 1, 0) != 0)
        {
            return;
        }

        if (Volatile.Read(ref _disposed) != 0)
        {
            Volatile.Write(ref _inFlight, 0);
            return;
        }

        ThreadPool.UnsafeQueueUserWorkItem(static state => state.RunRefresh(), this, preferLocal: false);
    }

    public void Dispose()
    {
        lock (_publishLock)
        {
            Volatile.Write(ref _disposed, 1);
        }
    }

    private void RunRefresh()
    {
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            var next = _query();
            if (next is not null)
            {
                lock (_publishLock)
                {
                    if (_disposed == 0)
                    {
                        Volatile.Write(ref _current, new Box(next));
                    }
                }
            }
        }
        catch (Exception)
        {
            // Keep the last valid cached value and retry after the refresh interval.
        }
        finally
        {
            Volatile.Write(ref _lastRefreshTimestamp, GetTimestamp());
            Volatile.Write(ref _inFlight, 0);
        }
    }

    private long GetTimestamp() => _timeProvider?.GetTimestamp() ?? Stopwatch.GetTimestamp();

    private TimeSpan GetElapsedTime(long startingTimestamp) =>
        _timeProvider?.GetElapsedTime(startingTimestamp) ?? Stopwatch.GetElapsedTime(startingTimestamp);
}
