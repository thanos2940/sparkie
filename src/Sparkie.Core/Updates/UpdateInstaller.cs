using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sparkie.Core.Updates;

/// <summary>How installing an update went, as the installer leaves it for the Sparkie that starts next.</summary>
public enum UpdateInstallStatus
{
    /// <summary>The new version replaced the old one.</summary>
    Installed,

    /// <summary>Something went wrong; the previous version is still in place.</summary>
    Failed,

    /// <summary>Windows asked for permission (Sparkie is in a protected folder) and it wasn't given.</summary>
    Cancelled,

    /// <summary>Sparkie's folder needs permission to change, and the install (run as Sparkie closed) didn't ask for it.</summary>
    NeedsPermission,
}

/// <summary>
/// What a closing Sparkie hands its installer, the downloaded new version started as
/// <c>Sparkie.exe --install-update ticket.json</c>: the exe to replace, the process to wait for, and how to start
/// Sparkie again.
/// </summary>
public sealed class UpdateTicket
{
    /// <summary>The downloaded, verified new <c>Sparkie.exe</c> (the installer itself).</summary>
    public string StagedPath { get; set; } = string.Empty;

    /// <summary>The <c>Sparkie.exe</c> to replace.</summary>
    public string TargetPath { get; set; } = string.Empty;

    /// <summary>The closing Sparkie: the exe can only be replaced once it has exited.</summary>
    public int ProcessId { get; set; }

    public string FromVersion { get; set; } = string.Empty;

    public string ToVersion { get; set; } = string.Empty;

    /// <summary>Start Sparkie again once it's installed (Restart &amp; update); off when installing as Sparkie quits.</summary>
    public bool Relaunch { get; set; } = true;

    /// <summary>Ask Windows for permission when Sparkie's folder needs it (such as Program Files).</summary>
    public bool AllowElevation { get; set; } = true;

    /// <summary>Sparkie was hidden in the tray, so it starts there again.</summary>
    public bool StartHidden { get; set; }

    /// <summary>Sparkie was syncing, so it starts syncing again.</summary>
    public bool ResumeSync { get; set; }

    /// <summary>Where the installer writes the <see cref="UpdateOutcome"/>.</summary>
    public string OutcomePath { get; set; } = string.Empty;
}

/// <summary>How an install went, read (once) by the Sparkie that starts next.</summary>
public sealed class UpdateOutcome
{
    /// <summary>How long after an install the Sparkie that starts still picks up where the old one left off.</summary>
    public static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(2);

    public UpdateInstallStatus Status { get; set; }

    public string FromVersion { get; set; } = string.Empty;

    public string ToVersion { get; set; } = string.Empty;

    /// <summary>Why it didn't install, in words for the person; null when it did.</summary>
    public string? Message { get; set; }

    public bool StartHidden { get; set; }

    public bool ResumeSync { get; set; }

    public DateTimeOffset WrittenAt { get; set; }

    /// <summary>Written moments ago: this Sparkie was started by the installer, so it carries on where the old one was.</summary>
    public bool IsFresh(DateTimeOffset now) => now - WrittenAt <= FreshFor && WrittenAt - now <= TimeSpan.FromSeconds(30);
}

/// <summary>The file work of an install, so tests can make it fail the ways Windows does.</summary>
public interface IUpdateFiles
{
    bool Exists(string path);

    /// <summary>True when files can be made in <paramref name="directory"/> without asking Windows for permission.</summary>
    bool CanWrite(string directory);

    /// <summary>Copies <paramref name="source"/> over <paramref name="destination"/>.</summary>
    void Copy(string source, string destination);

    /// <summary>Renames <paramref name="source"/> over <paramref name="destination"/> in one step (same folder).</summary>
    void Move(string source, string destination);

    void Delete(string path);

    string? ReadAllText(string path);

    void WriteAllText(string path, string text);
}

/// <summary>The real file system.</summary>
public sealed class UpdateFiles : IUpdateFiles
{
    public static readonly UpdateFiles Instance = new();

    public bool Exists(string path) => File.Exists(path);

    public bool CanWrite(string directory)
    {
        try
        {
            var probe = Path.Combine(directory, $".sparkie-write-probe-{Guid.NewGuid():N}");
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
            }

            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            return false;
        }
    }

    public void Copy(string source, string destination) => File.Copy(source, destination, overwrite: true);

    public void Move(string source, string destination) => File.Move(source, destination, overwrite: true);

    public void Delete(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    public string? ReadAllText(string path) => File.Exists(path) ? File.ReadAllText(path) : null;

    public void WriteAllText(string path, string text)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temp = path + ".tmp";
        File.WriteAllText(temp, text);
        File.Move(temp, path, overwrite: true);
    }
}

/// <summary>The processes an install deals with: the real ones on Windows, fakes in tests.</summary>
public interface IUpdateProcesses
{
    /// <summary>Waits for the process to exit. True when it has (or wasn't running).</summary>
    bool WaitForExit(int processId, TimeSpan timeout);

    /// <summary>
    /// Runs the installer again with administrator rights (Windows asks the person) and waits for it to finish,
    /// returning its exit code. Throws <see cref="OperationCanceledException"/> when permission isn't given and
    /// <see cref="InvalidOperationException"/> when it can't be started.
    /// </summary>
    int RunElevated(IReadOnlyList<string> arguments);

    /// <summary>Starts a program (as the person, not elevated); null when it couldn't be started.</summary>
    IStartedProcess? Start(string path);
}

/// <summary>A program the installer started, to see whether it keeps running.</summary>
public interface IStartedProcess : IDisposable
{
    /// <summary>Its exit code when it exits within <paramref name="timeout"/>; null while it keeps running.</summary>
    int? WaitForExit(TimeSpan timeout);
}

/// <summary>
/// Installs a downloaded update in place, run by the new <c>Sparkie.exe</c> itself once the old one has closed:
/// waits for the old process to exit, puts the new exe in its place (asking Windows for permission when the folder
/// needs it), starts Sparkie again, and puts the old exe back if the new one closes as it starts. Every step leaves a
/// working <c>Sparkie.exe</c>: the new exe is copied next to the old one first, then renamed over it in one step.
/// </summary>
public sealed class UpdateInstaller
{
    /// <summary>The command line that runs an install: <c>--install-update &lt;ticket.json&gt;</c>.</summary>
    public const string InstallArgument = "--install-update";

    /// <summary>Added for the elevated run that only swaps the files.</summary>
    public const string ElevatedArgument = "--elevated";

    public const int ExitInstalled = 0;
    public const int ExitFailed = 1;
    public const int ExitAccessDenied = 2;
    public const int ExitBadCommand = 64;

    /// <summary>
    /// How long to wait for the old Sparkie to close. It starts the installer before it stops sync and lets go of the
    /// lights, so a Restart &amp; update that can't start leaves it running as it was.
    /// </summary>
    public static readonly TimeSpan ExitWait = TimeSpan.FromSeconds(60);

    /// <summary>A new Sparkie that fails within this long after starting is replaced by the old one again.</summary>
    public static readonly TimeSpan HealthWindow = TimeSpan.FromSeconds(15);

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly IUpdateFiles _files;
    private readonly IUpdateProcesses _processes;
    private readonly string? _selfPath;
    private readonly int _attempts;
    private readonly TimeSpan _retryDelay;
    private readonly Func<DateTimeOffset> _now;

    /// <param name="selfPath">
    /// The running installer's own exe (the new version). It is what gets installed, whatever the ticket says.
    /// </param>
    /// <param name="attempts">Tries for each file step: virus scanners briefly hold new files open.</param>
    public UpdateInstaller(
        IUpdateFiles files,
        IUpdateProcesses processes,
        string? selfPath,
        int attempts = 20,
        TimeSpan? retryDelay = null,
        Func<DateTimeOffset>? now = null)
    {
        _files = files ?? throw new ArgumentNullException(nameof(files));
        _processes = processes ?? throw new ArgumentNullException(nameof(processes));
        _selfPath = string.IsNullOrWhiteSpace(selfPath) ? null : selfPath;
        _attempts = Math.Max(1, attempts);
        _retryDelay = retryDelay ?? TimeSpan.FromMilliseconds(250);
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>True when Sparkie was started to install an update rather than to run.</summary>
    public static bool IsInstallCommand(IReadOnlyList<string> args) =>
        args.Count >= 2 && string.Equals(args[0], InstallArgument, StringComparison.OrdinalIgnoreCase);

    /// <summary>The arguments that start the installer for the ticket at <paramref name="ticketPath"/>.</summary>
    public static string[] InstallArguments(string ticketPath) => [InstallArgument, ticketPath];

    /// <summary>The old exe kept while the new one proves it starts.</summary>
    public static string BackupPath(string targetPath) => targetPath + ".old";

    /// <summary>The new exe, copied next to the old one before it's renamed over it.</summary>
    public static string IncomingPath(string targetPath) => targetPath + ".new";

    /// <summary>Runs what the command line asks for and returns the process exit code.</summary>
    public int Run(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (!IsInstallCommand(args) || ReadTicket(_files, args[1]) is not { } ticket || !IsUsable(ticket))
        {
            return ExitBadCommand;
        }

        if (args.Count >= 3 && string.Equals(args[2], ElevatedArgument, StringComparison.OrdinalIgnoreCase))
        {
            // The elevated run only swaps the files, once the old Sparkie has closed (it was asked for while Sparkie was
            // still closing); the run that started it does the rest as the person.
            _processes.WaitForExit(ticket.ProcessId, ExitWait);
            var swap = Swap(ticket, keepBackup: false);
            return swap.Result switch
            {
                SwapResult.Swapped => ExitInstalled,
                SwapResult.AccessDenied => ExitAccessDenied,
                _ => ExitFailed,
            };
        }

        return Install(ticket, args[1]);
    }

    /// <summary>The whole install: wait, swap (elevated when needed), report, start Sparkie again and watch it start.</summary>
    public int Install(UpdateTicket ticket, string ticketPath)
    {
        ArgumentNullException.ThrowIfNull(ticket);

        SwapOutcome swap;
        var elevated = false;
        if (ticket.AllowElevation && !_files.CanWrite(FolderOf(ticket)))
        {
            // A protected folder: ask Windows for permission straight away, while the Sparkie that started this is still
            // in front (a prompt for a program in the background only flashes in the taskbar). The elevated run waits
            // for Sparkie to close before it swaps the files.
            (swap, elevated) = SwapElevated(ticket, ticketPath);
            _processes.WaitForExit(ticket.ProcessId, ExitWait);
        }
        else
        {
            // If the old Sparkie hasn't closed by then, the swap still gets its tries; an exe still in use fails them
            // and the old version stays.
            _processes.WaitForExit(ticket.ProcessId, ExitWait);
            swap = Swap(ticket, keepBackup: ticket.Relaunch);
            if (swap.Result == SwapResult.AccessDenied && ticket.AllowElevation)
            {
                (swap, elevated) = SwapElevated(ticket, ticketPath);
            }
        }

        var status = swap.Result switch
        {
            SwapResult.Swapped => UpdateInstallStatus.Installed,
            SwapResult.Cancelled => UpdateInstallStatus.Cancelled,
            SwapResult.AccessDenied when !ticket.AllowElevation => UpdateInstallStatus.NeedsPermission,
            _ => UpdateInstallStatus.Failed,
        };
        WriteOutcome(ticket, status, status switch
        {
            UpdateInstallStatus.Installed => null,
            UpdateInstallStatus.NeedsPermission => $"Windows needs permission to change {FolderOf(ticket)}.",
            _ => swap.Message,
        });

        var installed = status == UpdateInstallStatus.Installed;
        if (!ticket.Relaunch)
        {
            return installed ? ExitInstalled : ExitFailed;
        }

        // Only a swap made here kept the old exe, to put back if the new one won't start.
        var watch = installed && !elevated;
        using (var started = _processes.Start(ticket.TargetPath))
        {
            if (watch && started?.WaitForExit(HealthWindow) is int code && code != 0 && Restore(ticket))
            {
                WriteOutcome(ticket, UpdateInstallStatus.Failed, "The new version closed as it started, so the previous one was put back.");
                using var previous = _processes.Start(ticket.TargetPath);
                return ExitFailed;
            }
        }

        if (watch)
        {
            TryDelete(BackupPath(ticket.TargetPath));
        }

        return installed ? ExitInstalled : ExitFailed;
    }

    /// <summary>Writes the ticket the installer is started with.</summary>
    public static void WriteTicket(IUpdateFiles files, string path, UpdateTicket ticket)
    {
        ArgumentNullException.ThrowIfNull(files);
        files.WriteAllText(path, JsonSerializer.Serialize(ticket, JsonOptions));
    }

    public static UpdateTicket? ReadTicket(IUpdateFiles files, string path)
    {
        ArgumentNullException.ThrowIfNull(files);
        try
        {
            return files.ReadAllText(path) is { Length: > 0 } json ? JsonSerializer.Deserialize<UpdateTicket>(json, JsonOptions) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Writes how an install went, for the Sparkie that starts next.</summary>
    public static void WriteOutcome(IUpdateFiles files, string path, UpdateOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(files);
        files.WriteAllText(path, JsonSerializer.Serialize(outcome, JsonOptions));
    }

    /// <summary>Reads how the last install went and removes it, so it's reported once. Null when there's nothing.</summary>
    public static UpdateOutcome? TakeOutcome(IUpdateFiles files, string path)
    {
        ArgumentNullException.ThrowIfNull(files);
        try
        {
            if (files.ReadAllText(path) is not { Length: > 0 } json)
            {
                return null;
            }

            files.Delete(path);
            return JsonSerializer.Deserialize<UpdateOutcome>(json, JsonOptions);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool IsUsable(UpdateTicket ticket) =>
        Path.IsPathFullyQualified(ticket.TargetPath) &&
        ticket.TargetPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
        Path.IsPathFullyQualified(ticket.StagedPath) &&
        (ticket.OutcomePath.Length == 0 || Path.IsPathFullyQualified(ticket.OutcomePath));

    private static string FolderOf(UpdateTicket ticket) => Path.GetDirectoryName(ticket.TargetPath) ?? ticket.TargetPath;

    private static string NotAllowedMessage(UpdateTicket ticket) =>
        $"Windows didn't let Sparkie replace itself in {FolderOf(ticket)}. Move Sparkie.exe to another folder and it can " +
        "update itself there.";

    /// <summary>Asks Windows for permission and swaps the files in an elevated run of the installer.</summary>
    private (SwapOutcome Swap, bool Elevated) SwapElevated(UpdateTicket ticket, string ticketPath)
    {
        try
        {
            var code = _processes.RunElevated([InstallArgument, ticketPath, ElevatedArgument]);
            return (code switch
            {
                ExitInstalled => new SwapOutcome(SwapResult.Swapped, null),
                ExitAccessDenied => new SwapOutcome(SwapResult.AccessDenied, NotAllowedMessage(ticket)),
                _ => new SwapOutcome(SwapResult.Failed, $"{Path.GetFileName(ticket.TargetPath)} couldn't be replaced."),
            }, true);
        }
        catch (OperationCanceledException)
        {
            return (new SwapOutcome(SwapResult.Cancelled, "Windows didn't give permission to change Sparkie's folder."), false);
        }
        catch (InvalidOperationException ex)
        {
            return (new SwapOutcome(SwapResult.Failed, $"Windows couldn't start the installer with permission ({ex.Message})."), false);
        }
    }

    /// <summary>
    /// Puts the new exe in place: copied next to the old one, then renamed over it in one step, so there's always a
    /// whole <c>Sparkie.exe</c>. With <paramref name="keepBackup"/> the old exe is kept, to put back if the new one won't start.
    /// </summary>
    private SwapOutcome Swap(UpdateTicket ticket, bool keepBackup)
    {
        var source = _selfPath ?? ticket.StagedPath;
        var target = ticket.TargetPath;
        var incoming = IncomingPath(target);
        var backup = BackupPath(target);
        if (!_files.Exists(source))
        {
            return new SwapOutcome(SwapResult.Failed, "The downloaded update was missing.");
        }

        if (!_files.CanWrite(FolderOf(ticket)))
        {
            return new SwapOutcome(SwapResult.AccessDenied, NotAllowedMessage(ticket));
        }

        try
        {
            Retry(() => _files.Copy(source, incoming));
            if (keepBackup && _files.Exists(target))
            {
                Retry(() => _files.Copy(target, backup));
            }

            Retry(() => _files.Move(incoming, target));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(incoming);
            TryDelete(backup);
            return new SwapOutcome(SwapResult.Failed, $"{Path.GetFileName(target)} couldn't be replaced: {ex.Message}");
        }

        return new SwapOutcome(SwapResult.Swapped, null);
    }

    /// <summary>Puts the old exe back over a new one that wouldn't start.</summary>
    private bool Restore(UpdateTicket ticket)
    {
        var backup = BackupPath(ticket.TargetPath);
        if (!_files.Exists(backup))
        {
            return false;
        }

        try
        {
            Retry(() => _files.Move(backup, ticket.TargetPath));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void WriteOutcome(UpdateTicket ticket, UpdateInstallStatus status, string? message)
    {
        if (ticket.OutcomePath.Length == 0)
        {
            return;
        }

        var outcome = new UpdateOutcome
        {
            Status = status,
            FromVersion = ticket.FromVersion,
            ToVersion = ticket.ToVersion,
            Message = message,
            StartHidden = ticket.StartHidden,
            ResumeSync = ticket.ResumeSync,
            WrittenAt = _now(),
        };
        try
        {
            WriteOutcome(_files, ticket.OutcomePath, outcome);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Sparkie still starts; it just can't say how the update went.
        }
    }

    private void Retry(Action step)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                step();
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < _attempts)
            {
                if (_retryDelay > TimeSpan.Zero)
                {
                    Thread.Sleep(_retryDelay);
                }
            }
        }
    }

    private void TryDelete(string path)
    {
        try
        {
            _files.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private enum SwapResult
    {
        Swapped,
        AccessDenied,
        Failed,
        Cancelled,
    }

    private readonly record struct SwapOutcome(SwapResult Result, string? Message);
}
