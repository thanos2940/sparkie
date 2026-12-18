using System.Diagnostics;
using SharpGen.Runtime;
using Sparkie.Core.Capture;
using Sparkie.Core.Logging;

namespace Sparkie.Platform.Windows.Capture;

public sealed class WindowsCaptureProvider(ILog log) : IScreenCaptureProvider
{
    private const int HResultAccessDenied = unchecked((int)0x80070005);
    private const int HResultDxgiNotCurrentlyAvailable = unchecked((int)0x887A0022);
    private const int HResultDxgiAccessLost = unchecked((int)0x887A0026);
    private const int HResultDxgiSessionDisconnected = unchecked((int)0x887A0028);
    private const int HResultDxgiDeviceRemoved = unchecked((int)0x887A0005);
    private const int HResultDxgiDeviceReset = unchecked((int)0x887A0007);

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
            var dxgi = new DxgiScreenCapture(monitor, settings.SampleWidth);
            return settings.Backend == CaptureBackendKind.Auto
                ? new AutoUpgradeCapture(settings.MonitorId, settings.SampleWidth, dxgi, usingFallback: false, log)
                : dxgi;
        }
        catch (Exception ex) when (settings.Backend == CaptureBackendKind.Auto)
        {
            if (IsTransientDxgiError(ex))
            {
                log.Info("Capture", $"Desktop Duplication temporarily unavailable ({ex.Message}); using GDI until it recovers.");
                return new AutoUpgradeCapture(settings.MonitorId, settings.SampleWidth, new GdiScreenCapture(monitor, settings.SampleWidth, settings.MonitorId), usingFallback: true, log);
            }

            log.Info("Capture", $"Desktop Duplication unavailable ({ex.Message}); using GDI.");
            return new GdiScreenCapture(monitor, settings.SampleWidth, settings.MonitorId);
        }
    }

    internal static bool IsTransientDxgiError(Exception ex) => ex switch
    {
        SharpGenException sg => sg.ResultCode.Code is
            HResultAccessDenied or
            HResultDxgiNotCurrentlyAvailable or
            HResultDxgiAccessLost or
            HResultDxgiSessionDisconnected or
            HResultDxgiDeviceRemoved or
            HResultDxgiDeviceReset,
        InvalidOperationException => true, // Output temporarily missing during display mode switch / sleep-resume.
        _ => false,
    };

    /// <summary>
    /// Temporarily uses GDI when DXGI Desktop Duplication fails with a transient interruption (UAC, lock screen,
    /// fullscreen switch, display mode change, sleep/resume), and periodically retries upgrading back to DXGI.
    /// </summary>
    private sealed class AutoUpgradeCapture : IScreenCapture
    {
        private static readonly TimeSpan UpgradeInterval = TimeSpan.FromSeconds(3);

        private readonly string? _monitorId;
        private readonly int _sampleWidth;
        private readonly ILog _log;
        private IScreenCapture _active;
        private bool _usingFallback;
        private bool _permanentFallback;
        private long _lastAttempt = Stopwatch.GetTimestamp();
        private bool _disposed;

        public AutoUpgradeCapture(string? monitorId, int sampleWidth, IScreenCapture initial, bool usingFallback, ILog log)
        {
            _monitorId = monitorId;
            _sampleWidth = sampleWidth;
            _active = initial;
            _usingFallback = usingFallback;
            _log = log;
        }

        public string Description => _active.Description;

        public string? Notice => _active.Notice;

        public ScreenFrame? CaptureFrame(int timeoutMs)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_usingFallback && !_permanentFallback && Stopwatch.GetElapsedTime(_lastAttempt) >= UpgradeInterval)
            {
                _lastAttempt = Stopwatch.GetTimestamp();
                TryUpgradeToDxgi();
            }

            try
            {
                return _active.CaptureFrame(timeoutMs);
            }
            catch (NotSupportedException ex) when (!_usingFallback)
            {
                _log.Info("Capture", $"Desktop Duplication unavailable ({ex.Message}); falling back to GDI.");
                var failing = _active;
                var monitor = Monitors.Resolve(_monitorId);
                var gdi = new GdiScreenCapture(monitor, _sampleWidth, _monitorId);
                _active = gdi;
                _usingFallback = true;
                _permanentFallback = true;
                failing.Dispose();
                return _active.CaptureFrame(timeoutMs);
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _active.Dispose();
        }

        private void TryUpgradeToDxgi()
        {
            try
            {
                var monitor = Monitors.Resolve(_monitorId);
                var dxgi = new DxgiScreenCapture(monitor, _sampleWidth);
                var previous = _active;
                _active = dxgi;
                _usingFallback = false;
                previous.Dispose();
                _log.Info("Capture", $"Desktop Duplication recovered: {dxgi.Description}");
            }
            catch (Exception ex) when (IsTransientDxgiError(ex))
            {
                // Still interrupted (e.g. UAC / lock screen / fullscreen transition); keep GDI and retry later.
            }
            catch (Exception ex)
            {
                // Permanent unavailability (e.g. display was rotated); stop retrying DXGI.
                _permanentFallback = true;
                _log.Info("Capture", $"Desktop Duplication unavailable ({ex.Message}); staying on GDI.");
            }
        }
    }
}
