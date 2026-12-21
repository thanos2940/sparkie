using System.Security;

namespace Sparkie.Core.Startup;

/// <summary>Outcome of checking and auto-healing the Windows Run key entry on launch.</summary>
public enum StartupReconcileStatus
{
    /// <summary>No startup entry is registered (or the current executable path is unknown).</summary>
    Disabled,

    /// <summary>The Run key already points to the current executable without the legacy <c>--minimized</c> flag.</summary>
    UpToDate,

    /// <summary>The Run key pointed to a missing executable and was silently updated to the current executable.</summary>
    RepairedMissingPath,

    /// <summary>The Run key pointed to the current executable with the legacy <c>--minimized</c> flag and was rewritten without it.</summary>
    MigratedLegacyMinimized,

    /// <summary>The Run key points to a different executable that still exists on disk and was left untouched.</summary>
    ConflictDifferentExecutable,

    /// <summary>Reading or updating the Run key failed.</summary>
    RepairFailed,
}

/// <summary>Result of reconciling the Windows Run key on launch.</summary>
public sealed record StartupReconcileResult(
    StartupReconcileStatus Status,
    string? RegisteredPath = null,
    string? Problem = null);

/// <summary>Parses, formats, compares, and reconciles Windows HKCU Run key values for Sparkie.</summary>
public static class WindowsStartupCommand
{
    private const string LegacyMinimizedFlag = "--minimized";

    /// <summary>Formats the Run key value for <paramref name="executablePath"/> without forcing <c>--minimized</c>.</summary>
    public static string Format(string executablePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        return $"\"{executablePath.Trim()}\"";
    }

    /// <summary>
    /// Parses a Windows Run key command line into its executable path and remaining arguments.
    /// Supports quoted paths, unquoted paths without spaces, and unquoted <c>.exe</c> paths containing spaces.
    /// </summary>
    public static bool TryParse(string? rawValue, out string executablePath, out string arguments)
    {
        executablePath = string.Empty;
        arguments = string.Empty;

        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return false;
        }

        var trimmed = rawValue.Trim();
        if (trimmed[0] == '"')
        {
            var closeQuote = trimmed.IndexOf('"', 1);
            if (closeQuote < 0)
            {
                var unclosed = trimmed[1..].Trim();
                if (unclosed.Length == 0)
                {
                    return false;
                }

                executablePath = unclosed;
                return true;
            }

            var quoted = trimmed[1..closeQuote].Trim();
            if (quoted.Length == 0)
            {
                return false;
            }

            executablePath = quoted;
            arguments = trimmed[(closeQuote + 1)..].Trim();
            return true;
        }

        // Unquoted value: check for a ".exe" boundary followed by whitespace or end-of-string so
        // unquoted paths with spaces (e.g. C:\Program Files\Sparkie\Sparkie.exe --minimized) parse accurately.
        var searchStart = 0;
        while (searchStart < trimmed.Length)
        {
            var exeIndex = trimmed.IndexOf(".exe", searchStart, StringComparison.OrdinalIgnoreCase);
            if (exeIndex < 0)
            {
                break;
            }

            var endOfExe = exeIndex + 4;
            if (endOfExe == trimmed.Length || char.IsWhiteSpace(trimmed[endOfExe]))
            {
                executablePath = trimmed[..endOfExe].Trim();
                arguments = endOfExe < trimmed.Length ? trimmed[endOfExe..].Trim() : string.Empty;
                return executablePath.Length > 0;
            }

            searchStart = endOfExe;
        }

        var firstSpace = trimmed.IndexOfAny([' ', '\t']);
        if (firstSpace < 0)
        {
            executablePath = trimmed;
            return true;
        }

        executablePath = trimmed[..firstSpace];
        arguments = trimmed[(firstSpace + 1)..].Trim();
        return executablePath.Length > 0;
    }

    /// <summary>Returns true when <paramref name="arguments"/> contains the legacy <c>--minimized</c> flag.</summary>
    public static bool HasMinimizedFlag(string? arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments))
        {
            return false;
        }

        foreach (var token in arguments.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (string.Equals(token, LegacyMinimizedFlag, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Compares two executable paths using Windows case-insensitive path normalization.</summary>
    public static bool PathsMatch(string? registeredPath, string? currentExecutablePath)
    {
        if (string.IsNullOrWhiteSpace(registeredPath) || string.IsNullOrWhiteSpace(currentExecutablePath))
        {
            return false;
        }

        return string.Equals(
            NormalizePath(registeredPath),
            NormalizePath(currentExecutablePath),
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Returns true only when <paramref name="rawValue"/> parses to an executable path matching <paramref name="currentExecutablePath"/>.</summary>
    public static bool IsEnabled(string? rawValue, string? currentExecutablePath) =>
        TryParse(rawValue, out var registeredPath, out _) && PathsMatch(registeredPath, currentExecutablePath);

    /// <summary>
    /// Inspects the Windows Run key value and silently rewrites it when the previously registered file is missing
    /// or still carries the legacy <c>--minimized</c> flag for the current executable. Never overwrites a valid
    /// entry pointing to another existing executable on disk.
    /// </summary>
    public static StartupReconcileResult Reconcile(
        string? currentExecutablePath,
        Func<string?> readRunValue,
        Action<string> writeRunValue,
        Func<string, bool> fileExists)
    {
        ArgumentNullException.ThrowIfNull(readRunValue);
        ArgumentNullException.ThrowIfNull(writeRunValue);
        ArgumentNullException.ThrowIfNull(fileExists);

        if (string.IsNullOrWhiteSpace(currentExecutablePath))
        {
            return new StartupReconcileResult(StartupReconcileStatus.Disabled);
        }

        string? rawValue;
        try
        {
            rawValue = readRunValue();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidOperationException or SecurityException)
        {
            return new StartupReconcileResult(
                StartupReconcileStatus.RepairFailed,
                Problem: $"Couldn't check the Windows startup setting: {ex.Message}");
        }

        if (!TryParse(rawValue, out var registeredPath, out var arguments))
        {
            return new StartupReconcileResult(StartupReconcileStatus.Disabled);
        }

        if (PathsMatch(registeredPath, currentExecutablePath))
        {
            if (!HasMinimizedFlag(arguments))
            {
                return new StartupReconcileResult(StartupReconcileStatus.UpToDate, registeredPath);
            }

            try
            {
                writeRunValue(Format(currentExecutablePath));
                return new StartupReconcileResult(StartupReconcileStatus.MigratedLegacyMinimized, registeredPath);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidOperationException or SecurityException)
            {
                return new StartupReconcileResult(
                    StartupReconcileStatus.RepairFailed,
                    registeredPath,
                    $"Couldn't update the Windows startup setting: {ex.Message}");
            }
        }

        if (fileExists(registeredPath))
        {
            return new StartupReconcileResult(
                StartupReconcileStatus.ConflictDifferentExecutable,
                registeredPath,
                $"Windows is set to start a different copy of Sparkie ({registeredPath}). Turn this on to switch startup to this copy.");
        }

        try
        {
            writeRunValue(Format(currentExecutablePath));
            return new StartupReconcileResult(StartupReconcileStatus.RepairedMissingPath, registeredPath);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidOperationException or SecurityException)
        {
            return new StartupReconcileResult(
                StartupReconcileStatus.RepairFailed,
                registeredPath,
                $"Couldn't update the Windows startup setting: {ex.Message}");
        }
    }

    private static string NormalizePath(string path)
    {
        var trimmed = path.Trim();
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        if (!OperatingSystem.IsWindows() && IsWindowsStylePath(trimmed))
        {
            return trimmed.Replace('/', '\\');
        }

        try
        {
            return Path.GetFullPath(trimmed);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return trimmed;
        }
    }

    private static bool IsWindowsStylePath(string path) =>
        (path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':') ||
        path.StartsWith(@"\\", StringComparison.Ordinal);
}
