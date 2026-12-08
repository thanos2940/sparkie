using Sparkie.Core.Capture;
using Sparkie.Core.Logging;

namespace Sparkie.Platform.Windows.Capture;

public sealed class WindowsCaptureProvider(ILog log) : IScreenCaptureProvider
{
    public IReadOnlyList<CaptureBackendKind> SupportedBackends { get; } =
    [
        CaptureBackendKind.Auto,
        CaptureBackendKind.DesktopDuplication,
        CaptureBackendKind.Gdi,
        CaptureBackendKind.TestRainbow,
        CaptureBackendKind.TestEdges,
    ];

    public IReadOnlyList<MonitorDescriptor> GetMonitors() =>
        Monitors.Enumerate().Select((m, i) => m.ToDescriptor(i)).ToList();

    public IScreenCapture Create(CaptureSettings settings)
    {
        switch (settings.Backend)
        {
            case CaptureBackendKind.TestRainbow:
                return new TestPatternCapture(TestPatternKind.Rainbow);
            case CaptureBackendKind.TestEdges:
                return new TestPatternCapture(TestPatternKind.Edges);
        }

        var monitor = Monitors.Resolve(settings.MonitorId);
        if (settings.Backend == CaptureBackendKind.Gdi)
        {
            return new GdiScreenCapture(monitor, settings.SampleWidth);
        }

        try
        {
            return new DxgiScreenCapture(monitor, settings.SampleWidth);
        }
        catch (Exception ex) when (settings.Backend == CaptureBackendKind.Auto)
        {
            log.Info("Capture", $"Desktop Duplication unavailable ({ex.Message}); using GDI.");
            return new GdiScreenCapture(monitor, settings.SampleWidth);
        }
    }
}
