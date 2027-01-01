using Sparkie.Core.Ble;
using Sparkie.Core.Capture;
using Sparkie.Core.Cloud;
using Sparkie.Core.Engine;
using Sparkie.Core.Logging;
using Sparkie.Core.Telemetry;
#if WINDOWS
using Sparkie.Core.Startup;
using Sparkie.Platform.Windows;
using Sparkie.Platform.Windows.Bluetooth;
using Sparkie.Platform.Windows.Capture;
using Sparkie.Platform.Windows.Telemetry;
#endif

namespace Sparkie.App.Services;

/// <summary>"Start with Windows" registration.</summary>
public interface IStartupRegistration
{
    bool IsEnabled { get; }

    string? StartupProblem { get; }

    void SetEnabled(bool enabled);

    void Reconcile();
}

/// <summary>The OS-specific pieces: screen capture, Bluetooth, autostart, precise timers, hardware telemetry, and system events.</summary>
public sealed record PlatformServices(
    IScreenCaptureProvider Capture,
    IBluetoothPlatform? Bluetooth,
    IStartupRegistration? Startup,
    IPrecisionTiming? Timing = null,
    IHardwareTelemetryProvider? Telemetry = null,
    ISystemLifecycleEvents? Lifecycle = null)
{
    public static ISecretStore CreateSecretStore(string directory)
    {
#if WINDOWS
        return new WindowsSecretStore(directory);
#else
        return new UserFileSecretStore(directory);
#endif
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "Ownership of Telemetry and Lifecycle is transferred to PlatformServices and disposed by AppHost.")]
    public static PlatformServices CreateDefault(ILog log)
    {
#if WINDOWS
        return new PlatformServices(
            new WindowsCaptureProvider(log),
            new WindowsBluetoothPlatform(log),
            new WindowsStartupRegistration(log),
            new WindowsPrecisionTiming(log),
            new WindowsHardwareTelemetryProvider(log),
            new WindowsSystemEventListener(log));
#else
        return new PlatformServices(new PortableCaptureProvider(), null, null, null, NullHardwareTelemetryProvider.Instance);
#endif
    }

#if WINDOWS
    private sealed class WindowsStartupRegistration(ILog log) : IStartupRegistration
    {
        public bool IsEnabled => WindowsStartup.IsEnabled();

        public string? StartupProblem { get; private set; }

        public void SetEnabled(bool enabled)
        {
            var path = Environment.ProcessPath ?? throw new InvalidOperationException("Can't find Sparkie.exe.");
            WindowsStartup.SetEnabled(enabled, path);
            StartupProblem = null;
        }

        public void Reconcile()
        {
            var path = Environment.ProcessPath;
            var result = WindowsStartup.Reconcile(path);
            StartupProblem = result.Problem;

            switch (result.Status)
            {
                case StartupReconcileStatus.RepairedMissingPath:
                    log.Info("Startup", $"Updated Windows startup entry from missing path {result.RegisteredPath} to {path}");
                    break;
                case StartupReconcileStatus.MigratedLegacyMinimized:
                    log.Info("Startup", $"Updated Windows startup entry for {path} to remove legacy --minimized flag");
                    break;
                case StartupReconcileStatus.ConflictDifferentExecutable:
                case StartupReconcileStatus.RepairFailed:
                    if (result.Problem is not null)
                    {
                        log.Warn("Startup", result.Problem);
                    }

                    break;
            }
        }
    }
#endif
}
