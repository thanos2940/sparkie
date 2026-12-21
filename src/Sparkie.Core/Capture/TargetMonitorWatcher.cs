namespace Sparkie.Core.Capture;

/// <summary>
/// Periodically re-resolves the configured target display so a capture session bound to a fallback or
/// previous primary display detects when the target display reconnects or the primary display changes.
/// </summary>
public sealed class TargetMonitorWatcher
{
    public static readonly TimeSpan DefaultCheckInterval = TimeSpan.FromSeconds(1);

    private readonly string? _configuredMonitorId;
    private readonly string _activeDeviceName;
    private readonly Func<string?, string> _resolveDeviceName;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _checkInterval;
    private long _lastCheckTimestamp;

    public TargetMonitorWatcher(
        string? configuredMonitorId,
        string activeDeviceName,
        Func<string?, string> resolveDeviceName,
        TimeProvider? timeProvider = null,
        TimeSpan? checkInterval = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(activeDeviceName);
        _configuredMonitorId = configuredMonitorId;
        _activeDeviceName = activeDeviceName;
        _resolveDeviceName = resolveDeviceName ?? throw new ArgumentNullException(nameof(resolveDeviceName));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _checkInterval = checkInterval ?? DefaultCheckInterval;
        ArgumentOutOfRangeException.ThrowIfLessThan(_checkInterval, TimeSpan.Zero);
        _lastCheckTimestamp = _timeProvider.GetTimestamp();
    }

    /// <summary>
    /// Checks at most once per interval whether the configured target display now resolves to a different
    /// device than the active capture, throwing <see cref="IOException"/> to trigger capture recreation.
    /// Transient <see cref="InvalidOperationException"/> misses (no displays briefly enumerated) are ignored.
    /// </summary>
    public void ThrowIfTargetChanged()
    {
        if (_timeProvider.GetElapsedTime(_lastCheckTimestamp) < _checkInterval)
        {
            return;
        }

        _lastCheckTimestamp = _timeProvider.GetTimestamp();

        string resolvedDeviceName;
        try
        {
            resolvedDeviceName = _resolveDeviceName(_configuredMonitorId);
        }
        catch (InvalidOperationException)
        {
            return;
        }

        if (string.IsNullOrEmpty(resolvedDeviceName))
        {
            return;
        }

        if (!string.Equals(resolvedDeviceName, _activeDeviceName, StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException(
                $"Target display changed from {_activeDeviceName} to {resolvedDeviceName}; recreating Desktop Duplication.");
        }
    }
}
