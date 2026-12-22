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
            timeProvider: timeProvider ?? TimeProvider.System);
    }

    internal bool IsRefreshing => _refresher.IsRefreshing;

    /// <summary>
    /// Reads the latest asynchronously resolved target display without blocking and schedules a background
    /// re-resolution at most once per interval, throwing <see cref="IOException"/> when the target display
    /// resolves to a different device than the active capture. Transient resolution failures and empty results
    /// are ignored so the last valid device name is retained.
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
