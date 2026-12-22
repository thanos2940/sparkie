using Sparkie.Core.Logging;

namespace Sparkie.Core.Capture;

/// <summary>
/// Portable capture backend selection and fallback policy used by <c>WindowsCaptureProvider</c>.
/// Keeps fallback ordering deterministic and unit-testable without requiring live Windows GPU APIs.
/// </summary>
public static class CaptureSelectionPolicy
{
    public static IScreenCapture Create(
        CaptureSettings settings,
        Func<IScreenCapture> createDxgi,
        Func<IScreenCapture> createWgcDisplay,
        Func<IScreenCapture> createWgcWindow,
        Func<IScreenCapture> createGdi,
        Func<Exception, bool> isTransientDxgiError,
        CaptureFallbackLogState fallbackLog,
        ILog log,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(createDxgi);
        ArgumentNullException.ThrowIfNull(createWgcDisplay);
        ArgumentNullException.ThrowIfNull(createWgcWindow);
        ArgumentNullException.ThrowIfNull(createGdi);
        ArgumentNullException.ThrowIfNull(isTransientDxgiError);
        ArgumentNullException.ThrowIfNull(fallbackLog);
        ArgumentNullException.ThrowIfNull(log);

        switch (settings.Backend)
        {
            case CaptureBackendKind.TestRainbow:
                fallbackLog.Reset();
                return new TestPatternCapture(TestPatternKind.Rainbow);
            case CaptureBackendKind.TestEdges:
                fallbackLog.Reset();
                return new TestPatternCapture(TestPatternKind.Edges);
        }

        if (settings.TargetKind == CaptureTargetKind.Window)
        {
            fallbackLog.Reset();
            return createWgcWindow();
        }

        if (settings.Backend == CaptureBackendKind.Gdi)
        {
            fallbackLog.Reset();
            return createGdi();
        }

        if (settings.Backend == CaptureBackendKind.WindowsGraphicsCapture)
        {
            fallbackLog.Reset();
            return createWgcDisplay();
        }

        Func<IScreenCapture> createDxgiWithReset = () =>
        {
            var recovered = createDxgi();
            fallbackLog.Reset();
            return recovered;
        };

        Func<IScreenCapture> createDisplayFallback = () =>
            CreateWgcOrGdiFallback(createWgcDisplay, createGdi, settings.MonitorId, fallbackLog, log);

        try
        {
            IScreenCapture? dxgi = createDxgi();
            fallbackLog.Reset();
            if (settings.Backend != CaptureBackendKind.Auto)
            {
                return dxgi;
            }

            try
            {
                var wrapped = new AutoUpgradeCapture(
                    createDxgiWithReset,
                    isTransientDxgiError,
                    dxgi,
                    log,
                    timeProvider: timeProvider,
                    createFallback: createDisplayFallback,
                    initialUsingFallback: false);
                dxgi = null;
                return wrapped;
            }
            finally
            {
                dxgi?.Dispose();
            }
        }
        catch (Exception ex) when (settings.Backend == CaptureBackendKind.Auto)
        {
            var transient = isTransientDxgiError(ex);
            IScreenCapture? fallback = null;
            try
            {
                if (ex is NotSupportedException)
                {
                    // Rotated displays or unsupported DXGI modes prefer GPU-accelerated WGC before GDI.
                    try
                    {
                        fallback = createWgcDisplay();
                        var wgcMessage = $"Desktop Duplication unavailable ({ex.Message}); using Windows Graphics Capture.";
                        if (fallbackLog.ShouldLog(settings.MonitorId, wgcMessage))
                        {
                            log.Info("Capture", wgcMessage);
                        }
                    }
                    catch (Exception wgcEx)
                    {
                        var gdiMessage = $"Desktop Duplication unavailable ({ex.Message}) and Windows Graphics Capture failed ({wgcEx.Message}); using GDI and retrying periodically.";
                        if (fallbackLog.ShouldLog(settings.MonitorId, gdiMessage))
                        {
                            log.Info("Capture", gdiMessage);
                        }

                        fallback = createGdi();
                    }
                }
                else
                {
                    var message = transient
                        ? $"Desktop Duplication temporarily unavailable ({ex.Message}); using GDI until it recovers."
                        : $"Desktop Duplication unavailable ({ex.Message}); using GDI and retrying periodically.";
                    if (fallbackLog.ShouldLog(settings.MonitorId, message))
                    {
                        log.Info("Capture", message);
                    }

                    fallback = createGdi();
                }

                var wrapped = new AutoUpgradeCapture(
                    createDxgiWithReset,
                    isTransientDxgiError,
                    fallback,
                    log,
                    timeProvider: timeProvider,
                    initialNonTransientFailure: !transient,
                    createFallback: createDisplayFallback);
                fallback = null;
                return wrapped;
            }
            finally
            {
                fallback?.Dispose();
            }
        }
    }

    private static IScreenCapture CreateWgcOrGdiFallback(
        Func<IScreenCapture> createWgcDisplay,
        Func<IScreenCapture> createGdi,
        string? monitorId,
        CaptureFallbackLogState fallbackLog,
        ILog log)
    {
        try
        {
            return createWgcDisplay();
        }
        catch (Exception ex)
        {
            var message = $"Windows Graphics Capture unavailable ({ex.Message}); falling back to GDI.";
            if (fallbackLog.ShouldLog(monitorId, message))
            {
                log.Info("Capture", message);
            }

            return createGdi();
        }
    }
}
