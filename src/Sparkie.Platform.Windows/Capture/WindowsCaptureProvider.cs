using SharpGen.Runtime;
using Sparkie.Core.Capture;
using Sparkie.Core.Logging;

namespace Sparkie.Platform.Windows.Capture;

public sealed class WindowsCaptureProvider(ILog log) : IScreenCaptureProvider
{
    private readonly CaptureFallbackLogState _fallbackLog = new();

    public IReadOnlyList<CaptureBackendKind> SupportedBackends { get; } =
    [
        CaptureBackendKind.Auto,
        CaptureBackendKind.DesktopDuplication,
        CaptureBackendKind.WindowsGraphicsCapture,
        CaptureBackendKind.Gdi,
        CaptureBackendKind.TestRainbow,
        CaptureBackendKind.TestEdges,
    ];

    public IReadOnlyList<MonitorDescriptor> GetMonitors() =>
        Monitors.Enumerate().Select((m, i) => m.ToDescriptor(i)).ToList();

    public IReadOnlyList<WindowDescriptor> GetWindows() =>
        WindowsEnumerator.Enumerate();

    public IScreenCapture Create(CaptureSettings settings) =>
        CaptureSelectionPolicy.Create(
            settings,
            createDxgi: () => new DxgiScreenCapture(Monitors.Resolve(settings.MonitorId), settings.SampleWidth, log, settings.MonitorId),
            createWgcDisplay: () => WgcScreenCapture.CreateForMonitor(Monitors.Resolve(settings.MonitorId), settings.SampleWidth, log, settings.MonitorId),
            createWgcWindow: () => WgcScreenCapture.CreateForWindow(settings, log),
            createGdi: () => new GdiScreenCapture(Monitors.Resolve(settings.MonitorId), settings.SampleWidth, settings.MonitorId),
            isTransientDxgiError: IsTransientDxgiError,
            fallbackLog: _fallbackLog,
            log: log);

    internal static bool IsTransientDxgiError(Exception ex) =>
        DxgiCapturePolicy.IsTransientException(ex, static e => e is SharpGenException sg ? sg.ResultCode.Code : null);
}
