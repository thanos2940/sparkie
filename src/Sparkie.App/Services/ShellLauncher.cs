using System.ComponentModel;
using System.Diagnostics;

namespace Sparkie.App.Services;

public readonly record struct ShellLaunchResult(bool Succeeded, string? ErrorMessage = null)
{
    public static ShellLaunchResult Ok => new(true);

    public static ShellLaunchResult Fail(string errorMessage) => new(false, errorMessage);
}

internal static class ShellLauncher
{
    /// <summary>Opens a folder or file with the system shell (Explorer on Windows).</summary>
    public static ShellLaunchResult Open(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return ShellLaunchResult.Fail("Target path is empty.");
        }

        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
            return ShellLaunchResult.Ok;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            return ShellLaunchResult.Fail(string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message);
        }
    }
}
