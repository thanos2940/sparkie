using SharpGen.Runtime;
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
            return new GdiScreenCapture(monitor, settings.SampleWidth, settings.MonitorId);
        }

        try
        {
            var dxgi = new DxgiScreenCapture(monitor, settings.SampleWidth, settings.MonitorId);
            return settings.Backend == CaptureBackendKind.Auto
                ? new AutoUpgradeCapture(
                    () => new DxgiScreenCapture(Monitors.Resolve(settings.MonitorId), settings.SampleWidth, settings.MonitorId),
                    IsTransientDxgiError,
                    dxgi,
                    log,
                    createFallback: () => new GdiScreenCapture(Monitors.Resolve(settings.MonitorId), settings.SampleWidth, settings.MonitorId),
                    initialUsingFallback: false)
                : dxgi;
        }
        catch (Exception ex) when (settings.Backend == CaptureBackendKind.Auto)
        {
            var transient = IsTransientDxgiError(ex);
            log.Info(
                "Capture",
                transient
                    ? $"Desktop Duplication temporarily unavailable ({ex.Message}); using GDI until it recovers."
                    : $"Desktop Duplication unavailable ({ex.Message}); using GDI and retrying periodically.");

            GdiScreenCapture? fallback = new GdiScreenCapture(monitor, settings.SampleWidth, settings.MonitorId);
            try
            {
                var wrapped = new AutoUpgradeCapture(
                    () => new DxgiScreenCapture(Monitors.Resolve(settings.MonitorId), settings.SampleWidth, settings.MonitorId),
                    IsTransientDxgiError,
                    fallback,
                    log,
                    initialNonTransientFailure: !transient);
                fallback = null;
                return wrapped;
            }
            finally
            {
                fallback?.Dispose();
            }
        }
    }

    internal static bool IsTransientDxgiError(Exception ex) =>
        DxgiCapturePolicy.IsTransientException(ex, static e => e is SharpGenException sg ? sg.ResultCode.Code : null);
}
