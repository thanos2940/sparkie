using Sparkie.Core.Capture;
using Sparkie.Core.Logging;

namespace Sparkie.Core.Engine;

/// <summary>Moments when the computer comes back or its displays change. Events can arrive on any thread, often several at once.</summary>
public interface ISystemLifecycleEvents : IDisposable
{
    /// <summary>The PC woke up or was unlocked: whatever failed meanwhile is worth trying again now.</summary>
    event Action? RecoverySuggested;

    /// <summary>A display was connected, removed or changed its mode.</summary>
    event Action? DisplaysChanged;
}

/// <summary>
/// Turns bursts of system events into one capture recovery once things have settled: waking a PC with several displays
/// raises many events within a moment, and capturing too early just fails again.
/// </summary>
public sealed class CaptureRecoveryCoordinator : IDisposable
{
    internal static readonly TimeSpan SettleDelay = DxgiCapturePolicy.CaptureInterruptedSettleDelay;

    private readonly ISystemLifecycleEvents _events;
    private readonly Action<bool> _recover;
    private readonly ILog _log;
    private readonly Lock _gate = new();
    private readonly ITimer _timer;
    private bool _displaysChanged;
    private bool _disposed;

    /// <param name="recover">Called off the UI thread; the argument tells whether displays changed.</param>
    public CaptureRecoveryCoordinator(ISystemLifecycleEvents events, Action<bool> recover, ILog log, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(recover);
        ArgumentNullException.ThrowIfNull(log);
        _events = events;
        _recover = recover;
        _log = log;
        _timer = (timeProvider ?? TimeProvider.System).CreateTimer(_ => OnSettled(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _events.RecoverySuggested += OnRecoverySuggested;
        _events.DisplaysChanged += OnDisplaysChanged;
    }

    private void OnRecoverySuggested() => Schedule(displaysChanged: false);

    private void OnDisplaysChanged() => Schedule(displaysChanged: true);

    private void Schedule(bool displaysChanged)
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                _displaysChanged |= displaysChanged;
                _timer.Change(SettleDelay, Timeout.InfiniteTimeSpan);
            }
        }
    }

    private void OnSettled()
    {
        bool displaysChanged;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            displaysChanged = _displaysChanged;
            _displaysChanged = false;
        }

        try
        {
            _recover(displaysChanged);
        }
        catch (Exception ex)
        {
            _log.Warn("Capture", "Couldn't recover screen capture after a system change.", ex);
        }
    }

    public void Dispose()
    {
        _events.RecoverySuggested -= OnRecoverySuggested;
        _events.DisplaysChanged -= OnDisplaysChanged;
        lock (_gate)
        {
            _disposed = true;
        }

        _timer.Dispose();
    }
}
