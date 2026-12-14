using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Sparkie.Core.Updates;

namespace Sparkie.App.Services;

/// <summary>The real processes behind an install: the closing Sparkie, the elevated run Windows asks about, the new Sparkie.</summary>
internal sealed class SystemUpdateProcesses : IUpdateProcesses
{
    /// <summary>What Windows returns when the person says No to the permission prompt.</summary>
    private const int ErrorCancelled = 1223;

    public bool WaitForExit(int processId, TimeSpan timeout)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.WaitForExit(timeout);
        }
        catch (ArgumentException)
        {
            return true; // Already gone.
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return false;
        }
    }

    public int RunElevated(IReadOnlyList<string> arguments)
    {
        var self = Environment.ProcessPath ?? throw new InvalidOperationException("The installer's own path is unknown.");
        var info = new ProcessStartInfo(self)
        {
            UseShellExecute = true,
            Verb = "runas",
            Arguments = JoinArguments(arguments),
            WorkingDirectory = Path.GetDirectoryName(self) ?? string.Empty,
        };
        try
        {
            using var process = Process.Start(info) ?? throw new InvalidOperationException("Windows didn't start it.");
            process.WaitForExit();
            return process.ExitCode;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            throw new OperationCanceledException("Permission wasn't given.", ex);
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException(ex.Message, ex);
        }
    }

    public IStartedProcess? Start(string path)
    {
        try
        {
            var process = Process.Start(new ProcessStartInfo(path)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(path) ?? string.Empty,
            });
            return process is null ? null : new StartedProcess(process);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    /// <summary>One command line from separate arguments, quoted the way Windows programs split them again.</summary>
    internal static string JoinArguments(IEnumerable<string> arguments) => string.Join(' ', arguments.Select(Quote));

    private static string Quote(string argument)
    {
        if (argument.Length > 0 && argument.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0)
        {
            return argument;
        }

        var quoted = new StringBuilder("\"");
        var backslashes = 0;
        foreach (var c in argument)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }

            // Backslashes count only before a quote: doubled there, and the quote itself escaped.
            quoted.Append('\\', c == '"' ? (backslashes * 2) + 1 : backslashes).Append(c);
            backslashes = 0;
        }

        return quoted.Append('\\', backslashes * 2).Append('"').ToString();
    }

    private sealed class StartedProcess(Process process) : IStartedProcess
    {
        public int? WaitForExit(TimeSpan timeout) => process.WaitForExit(timeout) ? process.ExitCode : null;

        public void Dispose() => process.Dispose();
    }
}
