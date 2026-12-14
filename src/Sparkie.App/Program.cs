using Avalonia;
using Sparkie.App.Services;
using Sparkie.Core.Updates;

namespace Sparkie.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (UpdateInstaller.IsInstallCommand(args))
        {
            // Started by a closing Sparkie from a downloaded update: put this exe in place of the old one, then start it.
            // No window and no single-instance check: the old Sparkie is still closing.
            return new UpdateInstaller(UpdateFiles.Instance, new SystemUpdateProcesses(), Environment.ProcessPath).Run(args);
        }

        using var instance = SingleInstance.TryAcquire();
        if (instance is null)
        {
            SingleInstance.SignalExisting();
            return 0;
        }

        App.Instance = instance;
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // Also used by the Avalonia designer.
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
