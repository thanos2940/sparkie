using System.Diagnostics;

namespace Sparkie.App.Services;

/// <summary>
/// Stages downloaded <c>Sparkie.exe</c> updates and swaps the running single-file executable on Windows
/// via a detached helper script that waits for this process to exit, replaces the binary, and relaunches it.
/// </summary>
public static class AppUpdater
{
    public static string UpdatesDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Sparkie", "Updates");

    public static string StagedPathFor(Version version) =>
        Path.Combine(UpdatesDirectory, $"Sparkie-{version.Major}.{version.Minor}.{Math.Max(0, version.Build)}.exe");

    public static bool CanApplyInPlace(string? processPath = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        var path = processPath ?? Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(path) || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var fileName = Path.GetFileName(path);
        if (string.Equals(fileName, "dotnet.exe", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(fileName, "testhost.exe", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var dir = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
        {
            return false;
        }

        try
        {
            var probe = Path.Combine(dir, $".sparkie-write-probe-{Guid.NewGuid():N}");
            using (File.Create(probe))
            {
            }

            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    public static void CleanupStaleFiles(string? processPath = null)
    {
        try
        {
            var target = processPath ?? Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(target))
            {
                var bak = target + ".bak";
                if (File.Exists(bak))
                {
                    File.Delete(bak);
                }
            }

            if (Directory.Exists(UpdatesDirectory))
            {
                foreach (var file in Directory.EnumerateFiles(UpdatesDirectory))
                {
                    try
                    {
                        File.Delete(file);
                    }
                    catch (IOException)
                    {
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public static string BuildSwapScript(int processId, string stagedExePath, string targetExePath)
    {
        var backupPath = targetExePath + ".bak";
        return $"""
@echo off
setlocal EnableExtensions
set "PID={processId}"
set "STAGED={stagedExePath}"
set "TARGET={targetExePath}"
set "BACKUP={backupPath}"

for /L %%i in (1,1,30) do (
    tasklist /FI "PID eq %PID%" 2>NUL | findstr /B /C:"Sparkie" /C:"%PID%" >NUL
    if errorlevel 1 goto swap
    powershell -NoProfile -Command "Start-Sleep -Milliseconds 500" >NUL 2>&1
)

:swap
for /L %%r in (1,1,15) do (
    if exist "%BACKUP%" del /F /Q "%BACKUP%" >NUL 2>&1
    if exist "%TARGET%" move /Y "%TARGET%" "%BACKUP%" >NUL 2>&1
    move /Y "%STAGED%" "%TARGET%" >NUL 2>&1
    if not errorlevel 1 (
        if exist "%BACKUP%" del /F /Q "%BACKUP%" >NUL 2>&1
        start "" "%TARGET%"
        goto cleanup
    )
    if not exist "%TARGET%" if exist "%BACKUP%" move /Y "%BACKUP%" "%TARGET%" >NUL 2>&1
    powershell -NoProfile -Command "Start-Sleep -Milliseconds 300" >NUL 2>&1
)

:cleanup
(goto) 2>NUL & del "%~f0"
""";
    }

    public static void LaunchSwapAndRelaunch(string stagedExePath, string? targetExePath = null)
    {
        var target = targetExePath ?? Environment.ProcessPath
            ?? throw new InvalidOperationException("Cannot determine Sparkie executable path.");
        var scriptPath = Path.Combine(Path.GetTempPath(), $"sparkie-update-{Guid.NewGuid():N}.cmd");
        var script = BuildSwapScript(Environment.ProcessId, stagedExePath, target);
        File.WriteAllText(scriptPath, script);

        Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/C \"{scriptPath}\"",
            CreateNoWindow = true,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden,
        });
    }
}
