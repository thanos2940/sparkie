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
                fallback = CreateWgcOrGdiFallback(
                    createWgcDisplay,
                    createGdi,
                    settings.MonitorId,
                    fallbackLog,
                    log,
                    dxgiFailure: ex,
                    transient: transient);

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
        ILog log,
        Exception? dxgiFailure = null,
        bool transient = false)
    {
        IScreenCapture? wgc = null;
        Exception? wgcFailure = null;
        try
        {
            wgc = createWgcDisplay();
        }
        catch (Exception ex)
        {
            wgcFailure = ex;
        }

        if (wgc is not null)
        {
            try
            {
                if (dxgiFailure is not null)
                {
                    var wgcMessage = transient
                        ? $"Desktop Duplication temporarily unavailable ({dxgiFailure.Message}); using Windows Graphics Capture until it recovers."
                        : $"Desktop Duplication unavailable ({dxgiFailure.Message}); using Windows Graphics Capture and retrying periodically.";
                    if (fallbackLog.ShouldLog(monitorId, wgcMessage))
                    {
                        log.Info("Capture", wgcMessage);
                    }
                }

                var result = wgc;
                wgc = null;
                return result;
            }
            finally
            {
                wgc?.Dispose();
            }
        }

        var gdiMessage = dxgiFailure is not null
            ? transient
                ? $"Desktop Duplication temporarily unavailable ({dxgiFailure.Message}) and Windows Graphics Capture failed ({wgcFailure!.Message}); using GDI until it recovers."
                : $"Desktop Duplication unavailable ({dxgiFailure.Message}) and Windows Graphics Capture failed ({wgcFailure!.Message}); using GDI and retrying periodically."
            : $"Windows Graphics Capture unavailable ({wgcFailure!.Message}); falling back to GDI.";

        IScreenCapture? gdi = createGdi();
        try
        {
            if (fallbackLog.ShouldLog(monitorId, gdiMessage))
            {
                log.Info("Capture", gdiMessage);
            }

            var result = gdi;
            gdi = null;
            return result;
        }
        finally
        {
            gdi?.Dispose();
        }
    }
}
