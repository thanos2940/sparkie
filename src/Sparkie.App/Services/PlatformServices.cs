using Sparkie.Core.Ble;
using Sparkie.Core.Capture;
using Sparkie.Core.Logging;
#if WINDOWS
using Sparkie.Platform.Windows;
using Sparkie.Platform.Windows.Bluetooth;
using Sparkie.Platform.Windows.Capture;
#endif

namespace Sparkie.App.Services;

/// <summary>"Start with Windows" registration.</summary>
public interface IStartupRegistration
{
    bool IsEnabled { get; }

    void SetEnabled(bool enabled);
}

/// <summary>The OS-specific pieces: screen capture, Bluetooth and autostart.</summary>
public sealed record PlatformServices(IScreenCaptureProvider Capture, IBluetoothPlatform? Bluetooth, IStartupRegistration? Startup)
{
    public static PlatformServices CreateDefault(ILog log)
    {
#if WINDOWS
        return new PlatformServices(new WindowsCaptureProvider(log), new WindowsBluetoothPlatform(log), new WindowsStartupRegistration());
#else
        return new PlatformServices(new PortableCaptureProvider(), null, null);
#endif
    }

#if WINDOWS
    private sealed class WindowsStartupRegistration : IStartupRegistration
    {
        public bool IsEnabled => WindowsStartup.IsEnabled();

        public void SetEnabled(bool enabled)
        {
            var path = Environment.ProcessPath ?? throw new InvalidOperationException("Can't find Sparkie.exe.");
            WindowsStartup.SetEnabled(enabled, path);
        }
    }
#endif
}
