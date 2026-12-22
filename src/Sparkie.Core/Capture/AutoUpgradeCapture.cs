using Sparkie.Core.Logging;

namespace Sparkie.Core.Capture;

/// <summary>
/// Temporarily uses a fallback capture (such as GDI) when the preferred capture (DXGI Desktop Duplication) is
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
    private bool _usingFallback;
    private bool _loggedNonTransientFailure;
    private int _failedAttempts;
    private long _lastAttempt;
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

    public ScreenFrame? CaptureFrame(int timeoutMs)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_usingFallback)
        {
            var retryDelay = DxgiCapturePolicy.GetUpgradeRetryDelay(_failedAttempts);
            if (_timeProvider.GetElapsedTime(_lastAttempt) >= retryDelay)
            {
                TryUpgrade();
            }
        }

        try
        {
            return _active.CaptureFrame(timeoutMs);
        }
        catch (NotSupportedException ex) when (!_usingFallback && _createFallback is not null)
        {
            _log.Info("Capture", $"Desktop Duplication unavailable ({ex.Message}); falling back to GDI and retrying with backoff.");
            var failing = _active;
            var fallback = _createFallback();
            _active = fallback;
            _usingFallback = true;
            _failedAttempts = 1;
            _lastAttempt = _timeProvider.GetTimestamp();
            _loggedNonTransientFailure = true;
            failing.Dispose();
            return _active.CaptureFrame(timeoutMs);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _active.Dispose();
    }

    private void TryUpgrade()
    {
        try
        {
            var preferred = _tryCreatePreferred();
            var previous = _active;
            _active = preferred;
            _usingFallback = false;
            _failedAttempts = 0;
            _loggedNonTransientFailure = false;
            previous.Dispose();
            _log.Info("Capture", $"Desktop Duplication recovered: {preferred.Description}");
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
                _log.Info("Capture", $"Desktop Duplication unavailable ({ex.Message}); keeping GDI and retrying with backoff.");
            }
        }
    }
}
