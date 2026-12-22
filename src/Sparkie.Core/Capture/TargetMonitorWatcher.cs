namespace Sparkie.Core.Capture;

/// <summary>
/// Periodically re-resolves the configured target display so a capture session bound to a fallback or
/// previous primary display detects when the target display reconnects or the primary display changes.
/// </summary>
public sealed class TargetMonitorWatcher : IDisposable
{
    public static readonly TimeSpan DefaultCheckInterval = TimeSpan.FromSeconds(1);

    private readonly string _activeDeviceName;
    private readonly AsyncDisplayRefresher<string?> _refresher;

    public TargetMonitorWatcher(
        string? configuredMonitorId,
        string activeDeviceName,
        Func<string?, string> resolveDeviceName,
        TimeProvider? timeProvider = null,
        TimeSpan? checkInterval = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(activeDeviceName);
        ArgumentNullException.ThrowIfNull(resolveDeviceName);
        var interval = checkInterval ?? DefaultCheckInterval;
        ArgumentOutOfRangeException.ThrowIfLessThan(interval, TimeSpan.Zero);

        _activeDeviceName = activeDeviceName;
        _refresher = new AsyncDisplayRefresher<string?>(
            initialValue: activeDeviceName,
            interval: interval,
            query: () =>
            {
                var resolved = resolveDeviceName(configuredMonitorId);
                return string.IsNullOrEmpty(resolved) ? null : resolved;
            },
            triggerInitialRefresh: false,
            timeProvider: timeProvider);
    }

    internal bool IsRefreshing => _refresher.IsRefreshing;

    /// <summary>
    /// Checks the latest cached target display device name without blocking, scheduling a background
    /// re-resolution at most once per interval, and throws <see cref="IOException"/> to trigger capture
    /// recreation when the target display resolves to a different device than the active capture.
    /// Transient <see cref="InvalidOperationException"/> misses (no displays briefly enumerated) are ignored.
    /// </summary>
    public void ThrowIfTargetChanged()
    {
        var resolvedDeviceName = _refresher.GetValue();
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

    public void Dispose() => _refresher.Dispose();
}
