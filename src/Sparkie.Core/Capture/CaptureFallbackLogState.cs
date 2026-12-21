namespace Sparkie.Core.Capture;

/// <summary>
/// Tracks the last logged DXGI-unavailable fallback state so repeated capture creation retries
/// (such as during an extended lock screen or UAC prompt) emit an <c>Info</c> log only on state transitions.
/// </summary>
public sealed class CaptureFallbackLogState
{
    private readonly object _gate = new();
    private string? _lastMonitorId;
    private string? _lastMessage;
    private bool _inFallback;

    /// <summary>
    /// Records an entry into fallback mode and returns <see langword="true"/> only when transitioning into
    /// fallback or when the target monitor or reason message changed since the last logged fallback entry.
    /// </summary>
    public bool ShouldLog(string? monitorId, string message)
    {
        ArgumentNullException.ThrowIfNull(message);

        lock (_gate)
        {
            if (_inFallback
                && string.Equals(_lastMonitorId, monitorId, StringComparison.Ordinal)
                && string.Equals(_lastMessage, message, StringComparison.Ordinal))
            {
                return false;
            }

            _inFallback = true;
            _lastMonitorId = monitorId;
            _lastMessage = message;
            return true;
        }
    }

    /// <summary>
    /// Clears the fallback state after preferred capture succeeds or a non-fallback backend is selected.
    /// </summary>
    public void Reset()
    {
        lock (_gate)
        {
            _inFallback = false;
            _lastMonitorId = null;
            _lastMessage = null;
        }
    }
}
