namespace Sparkie.Core.Capture;

/// <summary>
/// Portable pixel format choice for Windows Graphics Capture frame pools.
/// </summary>
public enum WgcCapturePixelFormat
{
    Bgra8,
    Rgba16Float,
}

/// <summary>
/// Result of applying an observed display HDR state to <see cref="WgcHdrFormatPolicy"/>.
/// </summary>
public readonly record struct WgcHdrTransition(
    bool HdrStateChanged,
    bool PixelFormatChanged,
    bool ShouldResetSdrWhite,
    bool ShouldRefreshSdrWhite,
    WgcCapturePixelFormat PixelFormat);

/// <summary>
/// Portable state policy for tracking WGC display HDR mode, monitor transitions, and frame-pool pixel format
/// selection without blocking the capture thread or triggering recreation loops on FP16-unsupported GPUs.
/// </summary>
public sealed class WgcHdrFormatPolicy
{
    private readonly bool _supportsFp16MipAutogen;

    public WgcHdrFormatPolicy(
        bool initialHdrOutput,
        bool supportsFp16MipAutogen,
        string? initialMonitorDeviceName = null)
    {
        _supportsFp16MipAutogen = supportsFp16MipAutogen;
        IsHdrOutput = initialHdrOutput;
        MonitorDeviceName = NormalizeDeviceName(initialMonitorDeviceName);
        PixelFormat = SelectPixelFormat(initialHdrOutput, supportsFp16MipAutogen);
    }

    public bool SupportsFp16MipAutogen => _supportsFp16MipAutogen;

    public bool IsHdrOutput { get; private set; }

    public string? MonitorDeviceName { get; private set; }

    public WgcCapturePixelFormat PixelFormat { get; private set; }

    public static WgcCapturePixelFormat SelectPixelFormat(bool isHdrOutput, bool supportsFp16MipAutogen) =>
        isHdrOutput && supportsFp16MipAutogen
            ? WgcCapturePixelFormat.Rgba16Float
            : WgcCapturePixelFormat.Bgra8;

    /// <summary>
    /// Records the latest monitor device name for a window target. Returns <see langword="true"/> when the monitor
    /// changed so the caller can immediately refresh HDR state and reset SDR white-level tracking.
    /// Null or whitespace values are ignored as transient lookup failures.
    /// </summary>
    public bool TryUpdateMonitor(string? monitorDeviceName)
    {
        var normalized = NormalizeDeviceName(monitorDeviceName);
        if (normalized is null ||
            string.Equals(MonitorDeviceName, normalized, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        MonitorDeviceName = normalized;
        return true;
    }

    /// <summary>
    /// Applies an asynchronously observed HDR state. Null values represent unconfirmed or in-flight queries and
    /// produce no transition.
    /// </summary>
    public WgcHdrTransition ApplyObservedHdr(bool? observedHdr)
    {
        if (observedHdr is not bool nextHdr || nextHdr == IsHdrOutput)
        {
            return new WgcHdrTransition(
                HdrStateChanged: false,
                PixelFormatChanged: false,
                ShouldResetSdrWhite: false,
                ShouldRefreshSdrWhite: false,
                PixelFormat: PixelFormat);
        }

        IsHdrOutput = nextHdr;
        var nextFormat = SelectPixelFormat(nextHdr, _supportsFp16MipAutogen);
        var pixelFormatChanged = nextFormat != PixelFormat;
        PixelFormat = nextFormat;

        return new WgcHdrTransition(
            HdrStateChanged: true,
            PixelFormatChanged: pixelFormatChanged,
            ShouldResetSdrWhite: true,
            ShouldRefreshSdrWhite: nextFormat == WgcCapturePixelFormat.Rgba16Float,
            PixelFormat: PixelFormat);
    }

    /// <summary>
    /// Resets tracked HDR state, monitor name, and pixel format (for example when a closed window reattaches).
    /// </summary>
    public void Reset(bool isHdrOutput, string? monitorDeviceName)
    {
        IsHdrOutput = isHdrOutput;
        MonitorDeviceName = NormalizeDeviceName(monitorDeviceName);
        PixelFormat = SelectPixelFormat(isHdrOutput, _supportsFp16MipAutogen);
    }

    private static string? NormalizeDeviceName(string? deviceName) =>
        string.IsNullOrWhiteSpace(deviceName) ? null : deviceName;
}
