using System.Security;
using Microsoft.Win32;
using Sparkie.Core.Startup;

namespace Sparkie.Platform.Windows;

/// <summary>"Start with Windows" through the per-user Run key (no admin rights needed).</summary>
public static class WindowsStartup
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Sparkie";

    public static bool IsEnabled() => IsEnabled(Environment.ProcessPath);

    public static bool IsEnabled(string? currentExecutablePath)
    {
        try
        {
            return WindowsStartupCommand.IsEnabled(ReadRunValue(), currentExecutablePath);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
        {
            return false;
        }
    }

    public static void SetEnabled(bool enabled, string executablePath)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled)
        {
            key.SetValue(ValueName, WindowsStartupCommand.Format(executablePath));
        }
        else if (key.GetValue(ValueName) is not null)
        {
            key.DeleteValue(ValueName);
        }
    }

    public static StartupReconcileResult Reconcile(string? currentExecutablePath) =>
        WindowsStartupCommand.Reconcile(
            currentExecutablePath,
            ReadRunValue,
            WriteRunValue,
            File.Exists);

    private static string? ReadRunValue()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName) as string;
    }

    private static void WriteRunValue(string value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        key.SetValue(ValueName, value);
    }
}
