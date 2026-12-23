using Sparkie.Core.Logging;

namespace Sparkie.Core.Capture;

/// <summary>
/// Coordinates non-blocking frame acquisition, immediate capture-frame disposal, and 2-slot staging-ring readback
/// for Windows Graphics Capture. Keeps the frame lifecycle portable and unit-testable without live WinRT/D3D11 APIs.
/// </summary>
internal sealed class WgcFrameCoordinator<TFrame> where TFrame : class, IDisposable
{
    private readonly Func<bool> _hasFreeSlot;
    private readonly Func<int, int> _getAcquireTimeoutMs;
    private readonly Func<int, TFrame?> _tryAcquireFrame;
    private readonly Func<TFrame, bool> _tryQueueFrame;
    private readonly Func<bool, (ScreenFrame? Frame, long QueuedAt)> _tryReadback;
    private readonly Action _resetPending;
    private readonly ILog _log;
    private readonly DxgiReadback _readback;
    private readonly Func<bool, ScreenFrame?> _readbackTryRead;

    public WgcFrameCoordinator(
        Func<bool> hasFreeSlot,
        Func<int, int> getAcquireTimeoutMs,
        Func<int, TFrame?> tryAcquireFrame,
        Func<TFrame, bool> tryQueueFrame,
        Func<bool, (ScreenFrame? Frame, long QueuedAt)> tryReadback,
        Action resetPending,
        ILog log,
        TimeProvider? time = null,
        Action? sleep = null)
    {
        ArgumentNullException.ThrowIfNull(hasFreeSlot);
        ArgumentNullException.ThrowIfNull(getAcquireTimeoutMs);
        ArgumentNullException.ThrowIfNull(tryAcquireFrame);
        ArgumentNullException.ThrowIfNull(tryQueueFrame);
        ArgumentNullException.ThrowIfNull(tryReadback);
        ArgumentNullException.ThrowIfNull(resetPending);
        ArgumentNullException.ThrowIfNull(log);

        _hasFreeSlot = hasFreeSlot;
        _getAcquireTimeoutMs = getAcquireTimeoutMs;
        _tryAcquireFrame = tryAcquireFrame;
        _tryQueueFrame = tryQueueFrame;
        _tryReadback = tryReadback;
        _resetPending = resetPending;
        _log = log;
        _readback = new DxgiReadback(time, sleep);
        _readbackTryRead = TryReadback;
    }

    public ScreenFrame? CaptureFrame(int timeoutMs)
    {
        if (_readback.TakeSummary() is { } summary)
        {
            _log.Debug("Capture", summary);
        }

        var queued = _hasFreeSlot() && TryAcquireAndQueueFrame(timeoutMs);
        return _readback.Read(queued, timeoutMs, _readbackTryRead);
    }

    public void ResetPending() => _resetPending();

    private bool TryAcquireAndQueueFrame(int timeoutMs)
    {
        var acquireTimeoutMs = _getAcquireTimeoutMs(timeoutMs);
        using var frame = _tryAcquireFrame(acquireTimeoutMs);
        return frame is not null && _tryQueueFrame(frame);
    }

    private ScreenFrame? TryReadback(bool newest)
    {
        var (frame, queuedAt) = _tryReadback(newest);
        if (frame is null)
        {
            return null;
        }

        _readback.Delivered(queuedAt);
        return frame;
    }
}
