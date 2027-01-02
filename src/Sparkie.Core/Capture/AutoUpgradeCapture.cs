using Sparkie.Core.Logging;

namespace Sparkie.Core.Capture;

/// <summary>
/// Temporarily uses a fallback capture (such as Windows Graphics Capture or GDI) when the preferred capture (DXGI Desktop Duplication) is
/// unavailable, and periodically retries upgrading back to the preferred capture with capped exponential backoff.
/// Never permanently locks out retries so display transitions and transient driver states always recover.
/// </summary>
public sealed class AutoUpgradeCapture : IScreenCapture
{
    private readonly Func<IScreenCapture> _tryCreatePreferred;
    private readonly Func<IScreenCapture>? _createFallback;
    private readonly Func<Exception, bool> _isTransientError;
    private readonly ILog _log;
    private readonly TimeProvider _timeProvider;
    private IScreenCapture _active;
    private IScreenCapture? _standbyFallback;
    private bool _usingFallback;
    private bool _pendingUpgrade;
    private bool _loggedNonTransientFailure;
    private int _failedAttempts;
    private long _lastAttempt;
    private bool _retryNow;
    private bool _disposed;

    public AutoUpgradeCapture(
        Func<IScreenCapture> tryCreatePreferred,
        Func<Exception, bool> isTransientError,
        IScreenCapture fallback,
        ILog log,
        TimeProvider? timeProvider = null,
        bool initialNonTransientFailure = false,
        Func<IScreenCapture>? createFallback = null,
        bool initialUsingFallback = true)
    {
        _tryCreatePreferred = tryCreatePreferred ?? throw new ArgumentNullException(nameof(tryCreatePreferred));
        _isTransientError = isTransientError ?? throw new ArgumentNullException(nameof(isTransientError));
        _active = fallback ?? throw new ArgumentNullException(nameof(fallback));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _createFallback = createFallback;
        _usingFallback = initialUsingFallback;
        _loggedNonTransientFailure = initialNonTransientFailure;
        _lastAttempt = _timeProvider.GetTimestamp();
    }

    public string Description => _active.Description;

    public string? Notice => _active.Notice;

    internal bool IsUsingFallback => _usingFallback;

    internal int FailedUpgradeAttempts => _failedAttempts;

    public ScreenFrame? CaptureFrame(int timeoutMs) => CaptureFrame(timeoutMs, settled: false);

    public ScreenFrame? CaptureFrame(int timeoutMs, bool settled)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_usingFallback)
        {
            var retryDelay = DxgiCapturePolicy.GetUpgradeRetryDelay(_failedAttempts);
            if (_retryNow || _timeProvider.GetElapsedTime(_lastAttempt) >= retryDelay)
            {
                _retryNow = false;
                TryUpgrade();
            }
        }

        try
        {
            var frame = _active.CaptureFrame(timeoutMs, settled);
            if (_pendingUpgrade && frame is not null)
            {
                ConfirmUpgrade();
            }

            return frame;
        }
        catch (NotSupportedException ex) when (!_usingFallback && (_standbyFallback is not null || _createFallback is not null))
        {
            var failing = _active;
            var fallback = _standbyFallback ?? _createFallback!();
            _standbyFallback = null;
            _active = fallback;
            _usingFallback = true;
            _pendingUpgrade = false;
            _failedAttempts++;
            _lastAttempt = _timeProvider.GetTimestamp();
            if (!_loggedNonTransientFailure)
            {
                _loggedNonTransientFailure = true;
                _log.Info("Capture", $"Desktop Duplication unavailable ({ex.Message}); falling back to {GetFallbackBackendName(_active)} and retrying with backoff.");
            }

            failing.Dispose();
            return _active.CaptureFrame(timeoutMs, settled);
        }
    }

    /// <summary>
    /// Forgets earlier failures, so the next <see cref="CaptureFrame(int)"/> tries the preferred capture again at once.
    /// Call it from the capturing thread when something changed that may have made it work, such as unlocking the PC.
    /// </summary>
    public void ResetUpgradeBackoff()
    {
        _failedAttempts = 0;
        _retryNow = _usingFallback;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        var standby = _standbyFallback;
        _standbyFallback = null;
        try
        {
            _active.Dispose();
        }
        finally
        {
            standby?.Dispose();
        }
    }

    private void ConfirmUpgrade()
    {
        var standby = _standbyFallback;
        _standbyFallback = null;
        _pendingUpgrade = false;
        _failedAttempts = 0;
        _loggedNonTransientFailure = false;
        standby?.Dispose();
        _log.Info("Capture", $"Desktop Duplication recovered: {_active.Description}");
    }

    private void TryUpgrade()
    {
        try
        {
            var preferred = _tryCreatePreferred();
            _standbyFallback = _active;
            _active = preferred;
            _usingFallback = false;
            _pendingUpgrade = true;
        }
        catch (Exception ex) when (_isTransientError(ex))
        {
            _failedAttempts++;
            _lastAttempt = _timeProvider.GetTimestamp();
            // Still interrupted (e.g. UAC / lock screen / HDR toggle / fullscreen transition); keep fallback and retry with backoff.
        }
        catch (Exception ex)
        {
            _failedAttempts++;
            _lastAttempt = _timeProvider.GetTimestamp();
            if (!_loggedNonTransientFailure)
            {
                _loggedNonTransientFailure = true;
                _log.Info("Capture", $"Desktop Duplication unavailable ({ex.Message}); keeping {GetFallbackBackendName(_active)} and retrying with backoff.");
            }
        }
    }

    private static string GetFallbackBackendName(IScreenCapture capture)
    {
        var description = capture.Description;
        if (string.IsNullOrWhiteSpace(description))
        {
            return "fallback";
        }

        var separatorIndex = description.IndexOf('·');
        var prefix = (separatorIndex >= 0 ? description[..separatorIndex] : description).Trim();

        if (prefix.StartsWith("Windows Graphics Capture", StringComparison.OrdinalIgnoreCase)
            || prefix.Equals("WGC", StringComparison.OrdinalIgnoreCase)
            || prefix.StartsWith("WGC ", StringComparison.OrdinalIgnoreCase))
        {
            return "Windows Graphics Capture";
        }

        if (prefix.Equals("GDI", StringComparison.OrdinalIgnoreCase)
            || prefix.StartsWith("GDI ", StringComparison.OrdinalIgnoreCase))
        {
            return "GDI";
        }

        return string.IsNullOrEmpty(prefix) ? "fallback" : prefix;
    }
}
