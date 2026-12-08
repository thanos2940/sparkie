namespace Sparkie.Core.Capture;

public enum CaptureBackendKind
{
    /// <summary>Desktop Duplication when available, otherwise GDI.</summary>
    Auto,

    /// <summary>DXGI Desktop Duplication: GPU-side downscale, lowest CPU use (Windows 8+).</summary>
    DesktopDuplication,

    /// <summary>GDI StretchBlt: slower but works with odd drivers and remote sessions.</summary>
    Gdi,

    /// <summary>Animated rainbow, no screen access needed. Handy to check lights end to end.</summary>
    TestRainbow,

    /// <summary>Red left, green top, blue right, yellow bottom, with a white dot running clockwise.
    /// Use it to verify each light's position and direction.</summary>
    TestEdges,
}

public sealed record MonitorDescriptor(string Id, string Name, int Width, int Height, bool IsPrimary)
{
    public override string ToString() => $"{Name} ({Width}x{Height}){(IsPrimary ? ", primary" : string.Empty)}";
}

public sealed class CaptureSettings
{
    public CaptureBackendKind Backend { get; set; } = CaptureBackendKind.Auto;

    /// <summary>Monitor id from <see cref="IScreenCaptureProvider.GetMonitors"/>; null means the primary monitor.</summary>
    public string? MonitorId { get; set; }

    public int TargetFps { get; set; } = 30;

    /// <summary>Maximum width of the downscaled frame used for sampling.</summary>
    public int SampleWidth { get; set; } = 160;

    /// <summary>Ignore black letterbox/pillarbox bars so movies don't turn the top and bottom lights off.</summary>
    public bool LetterboxDetection { get; set; }

    public CaptureSettings Clone() => (CaptureSettings)MemberwiseClone();
}

public interface IScreenCapture : IDisposable
{
    /// <summary>
    /// What is captured and how, as short facts separated by " · " (method, display, resolution, HDR). It can
    /// change once frames arrive, for example when HDR is detected.
    /// </summary>
    string Description { get; }

    /// <summary>Something about the picture the user should know (such as protected video being blacked out), or null.</summary>
    string? Notice => null;

    /// <summary>
    /// Returns a new frame, or null when the screen did not change within <paramref name="timeoutMs"/>
    /// (the caller keeps using the previous frame). Throws if the capture is lost and must be recreated.
    /// Captures reuse pixel buffers to spare the garbage collector: a frame stays valid while it is the newest or
    /// second-newest frame returned, so copy its pixels to keep them longer.
    /// </summary>
    ScreenFrame? CaptureFrame(int timeoutMs);
}

public interface IScreenCaptureProvider
{
    IReadOnlyList<CaptureBackendKind> SupportedBackends { get; }

    IReadOnlyList<MonitorDescriptor> GetMonitors();

    IScreenCapture Create(CaptureSettings settings);
}

/// <summary>Provider for platforms without screen capture support: test patterns only.</summary>
public sealed class PortableCaptureProvider : IScreenCaptureProvider
{
    public IReadOnlyList<CaptureBackendKind> SupportedBackends { get; } =
        [CaptureBackendKind.TestRainbow, CaptureBackendKind.TestEdges];

    public IReadOnlyList<MonitorDescriptor> GetMonitors() => [new MonitorDescriptor("test", "Test pattern", 1920, 1080, true)];

    public IScreenCapture Create(CaptureSettings settings) =>
        new TestPatternCapture(settings.Backend == CaptureBackendKind.TestEdges ? TestPatternKind.Edges : TestPatternKind.Rainbow);
}
