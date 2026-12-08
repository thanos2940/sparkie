using System.Diagnostics;

namespace Sparkie.App.Services;

internal static class ShellLauncher
{
    /// <summary>Opens a folder or file with the system shell (Explorer on Windows).</summary>
    public static void Open(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
        }
    }
}
