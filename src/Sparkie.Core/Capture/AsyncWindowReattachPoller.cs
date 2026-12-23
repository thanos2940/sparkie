using System.Diagnostics;

namespace Sparkie.Core.Capture;

/// <summary>
/// Single-flight background window reattach poller that checks for a published <see cref="WindowDescriptor"/>
/// immediately without blocking the capture thread, while scheduling periodic window-enumeration queries on
/// the thread pool at most once per interval.
/// </summary>
internal sealed class AsyncWindowReattachPoller : IDisposable
{
    private readonly TimeSpan _interval;
    private readonly Func<WindowDescriptor?> _query;
    private readonly TimeProvider? _timeProvider;
    private readonly object _publishLock = new();
    private WindowDescriptor? _pendingMatch;
    private long _lastPollTimestamp;
    private int _inFlight;
    private int _disposed;

    public AsyncWindowReattachPoller(
        TimeSpan interval,
        Func<WindowDescriptor?> query,
        TimeProvider? timeProvider = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(interval, TimeSpan.Zero);
        ArgumentNullException.ThrowIfNull(query);

        _interval = interval;
        _query = query;
        _timeProvider = timeProvider;
        _lastPollTimestamp = GetTimestamp();
    }

    /// <summary>Whether a background poll is currently queued or running.</summary>
    internal bool IsPolling => Volatile.Read(ref _inFlight) != 0;

    /// <summary>Whether a matched window is currently queued for the capture thread to claim.</summary>
    internal bool HasPendingMatch => Volatile.Read(ref _pendingMatch) is not null;

    /// <summary>
    /// Returns and clears a previously discovered <see cref="WindowDescriptor"/> without blocking. When no match is
    /// pending, schedules a single-flight background poll on the thread pool if the poll interval has elapsed.
    /// </summary>
    public WindowDescriptor? Poll()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return null;
        }

        var match = Interlocked.Exchange(ref _pendingMatch, null);
        if (match is not null)
        {
            return match;
        }

        if (Volatile.Read(ref _inFlight) == 0 &&
            GetElapsedTime(Volatile.Read(ref _lastPollTimestamp)) >= _interval)
        {
            TriggerPoll();
        }

        return null;
    }

    /// <summary>Clears any pending match and restarts the poll interval countdown.</summary>
    public void Reset()
    {
        lock (_publishLock)
        {
            Volatile.Write(ref _pendingMatch, null);
            Volatile.Write(ref _lastPollTimestamp, GetTimestamp());
        }
    }

    public void Dispose()
    {
        lock (_publishLock)
        {
            Volatile.Write(ref _disposed, 1);
            Volatile.Write(ref _pendingMatch, null);
        }
    }

    private void TriggerPoll()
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

        ThreadPool.UnsafeQueueUserWorkItem(static state => state.RunPoll(), this, preferLocal: false);
    }

    private void RunPoll()
    {
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            var match = _query();
            if (match is not null)
            {
                lock (_publishLock)
                {
                    if (_disposed == 0)
                    {
                        Volatile.Write(ref _pendingMatch, match);
                    }
                }
            }
        }
        catch (Exception)
        {
            // Keep polling after the interval if window enumeration transiently fails.
        }
        finally
        {
            Volatile.Write(ref _lastPollTimestamp, GetTimestamp());
            Volatile.Write(ref _inFlight, 0);
        }
    }

    private long GetTimestamp() => _timeProvider?.GetTimestamp() ?? Stopwatch.GetTimestamp();

    private TimeSpan GetElapsedTime(long startingTimestamp) =>
        _timeProvider?.GetElapsedTime(startingTimestamp) ?? Stopwatch.GetElapsedTime(startingTimestamp);
}
