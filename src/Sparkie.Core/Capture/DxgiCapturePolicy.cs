namespace Sparkie.Core.Capture;

/// <summary>
/// Portable policy for DXGI Desktop Duplication error classification, HDR-strict fallback decisions,
/// and capture recovery backoff schedules.
/// </summary>
public static class DxgiCapturePolicy
{
    public const int HResultAccessDenied = unchecked((int)0x80070005);
    public const int HResultDxgiUnsupported = unchecked((int)0x887A0004);
    public const int HResultDxgiDeviceRemoved = unchecked((int)0x887A0005);
    public const int HResultDxgiDeviceReset = unchecked((int)0x887A0007);
    public const int HResultDxgiNotCurrentlyAvailable = unchecked((int)0x887A0022);
    public const int HResultDxgiAccessLost = unchecked((int)0x887A0026);
    public const int HResultDxgiSessionDisconnected = unchecked((int)0x887A0028);

    public static readonly TimeSpan InitialUpgradeDelay = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan MaxUpgradeDelay = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan CaptureInterruptedSettleDelay = TimeSpan.FromMilliseconds(500);
    public static readonly TimeSpan DefaultCaptureRetryDelay = TimeSpan.FromMilliseconds(200);
    public static readonly TimeSpan MaxCaptureRetryDelay = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Whether an HRESULT represents a transient DXGI / desktop-session interruption (e.g. display mode switch,
    /// HDR toggle, UAC prompt, lock screen, fullscreen transition, or GPU reset).
    /// </summary>
    public static bool IsTransientHResult(int hresult) => hresult is
        HResultAccessDenied or
        HResultDxgiUnsupported or
        HResultDxgiDeviceRemoved or
        HResultDxgiDeviceReset or
        HResultDxgiNotCurrentlyAvailable or
        HResultDxgiAccessLost or
        HResultDxgiSessionDisconnected;

    /// <summary>
    /// Whether an exception thrown while creating or duplicating a DXGI output should be treated as transient.
    /// </summary>
    public static bool IsTransientException(Exception ex, Func<Exception, int?>? extractHResult = null)
    {
        ArgumentNullException.ThrowIfNull(ex);

        if (extractHResult?.Invoke(ex) is int code)
        {
            return IsTransientHResult(code);
        }

        // Output temporarily missing during display mode switch / sleep-resume.
        return ex is InvalidOperationException;
    }

    /// <summary>
    /// Whether DXGI duplication may fall back from <c>IDXGIOutput5.DuplicateOutput1</c> to 8-bit
    /// <c>IDXGIOutput1.DuplicateOutput</c>.
    /// Fallback is forbidden on HDR outputs (to prevent clipping highlights above 80 nits) and whenever
    /// <c>DuplicateOutput1</c> failed with a transient HRESULT.
    /// </summary>
    public static bool ShouldFallbackToSdrDuplicateOutput(bool isHdrOutput, int? duplicateOutput1HResult)
    {
        if (isHdrOutput)
        {
            return false;
        }

        if (duplicateOutput1HResult is int code && IsTransientHResult(code))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Capped exponential backoff for <see cref="AutoUpgradeCapture"/> retries (1 s, 2 s, 4 s, 8 s, 16 s, 30 s).
    /// </summary>
    public static TimeSpan GetUpgradeRetryDelay(int failedAttempts)
    {
        var shift = Math.Clamp(failedAttempts, 0, 10);
        var seconds = Math.Min(MaxUpgradeDelay.TotalSeconds, InitialUpgradeDelay.TotalSeconds * (1 << shift));
        return TimeSpan.FromSeconds(seconds);
    }

    /// <summary>
    /// Delay before <c>SyncEngine</c> recreates capture after a capture error.
    /// Capture-interrupted errors (such as <c>DXGI_ERROR_ACCESS_LOST</c>) wait at least 500 ms so display mode
    /// transitions can settle before the first DXGI recreate runs, then escalate with capped exponential backoff up to 30 s.
    /// </summary>
    public static TimeSpan GetCaptureRecreateDelay(int consecutiveFailures, bool isCaptureInterrupted)
    {
        var failures = Math.Max(1, consecutiveFailures);
        var shift = Math.Clamp(failures - 1, 0, 10);
        var baseMs = isCaptureInterrupted
            ? (long)CaptureInterruptedSettleDelay.TotalMilliseconds
            : (long)DefaultCaptureRetryDelay.TotalMilliseconds;
        var maxMs = (long)MaxCaptureRetryDelay.TotalMilliseconds;
        var delayMs = Math.Min(maxMs, baseMs * (1L << shift));
        return TimeSpan.FromMilliseconds(delayMs);
    }

    /// <summary>
    /// Whether DXGI <c>AcquireNextFrame</c> should immediately retry after a cursor-only update
    /// (<c>LastPresentTime == 0</c>) once a desktop frame has already been captured. When a frame is already in
    /// flight on the GPU staging ring or all screen-sync outputs have settled, stop spinning on cursor moves.
    /// </summary>
    public static bool ShouldRetryCursorOnlyFrame(bool hasInFlight, bool settled, double elapsedMs, int budgetMs) =>
        !hasInFlight && !settled && elapsedMs < budgetMs;
}
