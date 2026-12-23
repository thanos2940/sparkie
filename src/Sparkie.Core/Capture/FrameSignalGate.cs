namespace Sparkie.Core.Capture;

/// <summary>
/// Wraps a <see cref="ManualResetEventSlim"/> with disposal synchronization so asynchronous callbacks
/// (such as free-threaded WinRT capture events) can signal safely while another thread disposes the gate
/// without throwing <see cref="ObjectDisposedException"/>.
/// </summary>
public sealed class FrameSignalGate : IDisposable
{
    private readonly ManualResetEventSlim _signal = new(initialState: false);
    private readonly object _gate = new();
    private volatile bool _disposed;

    /// <summary>
    /// Signals waiting callers if the gate is still active. Safe to call concurrently with
    /// <see cref="Dispose"/> and after disposal (becomes a no-op once disposed).
    /// </summary>
    public void Signal()
    {
        if (_disposed)
        {
            return;
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _signal.Set();
        }
    }

    /// <summary>
    /// Waits up to <paramref name="timeoutMs"/> milliseconds for a signal without holding the disposal lock,
    /// then resets the gate if it is still active.
    /// </summary>
    /// <returns><see langword="true"/> if the gate was signaled before the timeout elapsed and was not disposed; otherwise <see langword="false"/>.</returns>
    public bool WaitAndReset(int timeoutMs)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(timeoutMs, Timeout.Infinite);

        if (_disposed)
        {
            return false;
        }

        bool signaled;
        try
        {
            signaled = _signal.Wait(timeoutMs);
        }
        catch (ObjectDisposedException) when (_disposed)
        {
            return false;
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            _signal.Reset();
        }

        return signaled;
    }

    /// <summary>
    /// Marks the gate disposed and disposes the underlying event idempotently.
    /// </summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _signal.Set();
            _signal.Dispose();
        }
    }
}
