using Sparkie.Core.Capture;
using Sparkie.Core.Color;
using Sparkie.Core.Devices;
using Sparkie.Core.Layout;

namespace Sparkie.Core.Engine;

public sealed record DeviceSnapshot(
    string DeviceId,
    string Name,
    IReadOnlyList<RectN?> Zones,
    IReadOnlyList<Rgb> Colors,
    OutputState State,
    string Status,
    double FramesPerSecond,
    double PacketsPerSecond,
    IReadOnlyList<Rgb>? VisualColors = null)
{
    public IReadOnlyList<Rgb> VisualColors { get; init; } = VisualColors ?? Colors;
}

/// <summary>What the engine is doing, published many times per second for previews.</summary>
/// <param name="Frame">A copy of the newest frame, or null when there is none or nobody is watching the preview.</param>
/// <param name="CaptureNotice">Something about the picture worth knowing, such as protected video being blacked out.</param>
/// <param name="ScreenAverage">The average colour of the whole picture with black bars trimmed, or null before any frame.</param>
/// <param name="CaptureState">Explicit health state of screen capture (Active, Paused, or Error).</param>
public sealed record EngineSnapshot(
    ScreenFrame? Frame,
    RectN Content,
    IReadOnlyList<DeviceSnapshot> Devices,
    double CaptureFps,
    double LoopFps,
    double ProcessMilliseconds,
    string CaptureDescription,
    string? CaptureError,
    string? CaptureNotice = null,
    Rgb? ScreenAverage = null,
    CaptureHealthState CaptureState = CaptureHealthState.Active);
