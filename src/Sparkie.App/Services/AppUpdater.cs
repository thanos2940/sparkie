using System.Diagnostics;
using System.Runtime.InteropServices;
using Sparkie.Core.Updates;

namespace Sparkie.App.Services;

/// <summary>
/// Where downloaded updates wait and how one is installed. The downloaded <c>Sparkie.exe</c> is its own installer
/// (<see cref="UpdateInstaller"/>): started with a ticket as Sparkie closes, it replaces this exe in place and starts
/// Sparkie again, so nobody has to fetch anything from a web page.
/// </summary>
public sealed partial class AppUpdater
{
    private const string StagedPrefix = "Sparkie-";

    /// <param name="directory">Holds <c>Updates\</c> (downloads and the install ticket) and the last install's result.</param>
    /// <param name="targetPath">The <c>Sparkie.exe</c> an update replaces: the one running.</param>
    /// <param name="canInstall">Whether this copy can replace itself; null works it out.</param>
    public AppUpdater(string directory, string? targetPath, bool? canInstall = null)
    {
        UpdatesDirectory = Path.Combine(directory, "Updates");
        OutcomePath = Path.Combine(directory, "update-result.json");
        TargetPath = string.IsNullOrWhiteSpace(targetPath) ? null : targetPath;
        CanInstall = canInstall ?? (OperatingSystem.IsWindows() && IsPublishedExe(TargetPath));
    }

    /// <summary>%LOCALAPPDATA%\Sparkie: downloads are big and belong to this PC, so they don't roam.</summary>
    public static string DefaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Sparkie");

    public string UpdatesDirectory { get; }

    /// <summary>Where the installer says how it went, for the Sparkie it starts.</summary>
    public string OutcomePath { get; }

    public string? TargetPath { get; }

    /// <summary>This is the published single-file <c>Sparkie.exe</c> on Windows, so it can replace itself.</summary>
    public bool CanInstall { get; }

    /// <summary>
    /// Sparkie's folder can't be changed without Windows asking for permission (Program Files, for example). Checked
    /// each time, by making and removing a file there.
    /// </summary>
    public bool NeedsPermission =>
        CanInstall && Path.GetDirectoryName(TargetPath) is { Length: > 0 } folder && !UpdateFiles.Instance.CanWrite(folder);

    private string TicketPath => Path.Combine(UpdatesDirectory, "install.json");

    public static AppUpdater CreateDefault() => new(DefaultDirectory, Environment.ProcessPath);

    /// <summary>
    /// The published Sparkie.exe carries everything inside it. A build folder (or <c>dotnet run</c>) has
    /// <c>Sparkie.dll</c> beside the exe, and replacing only the exe there would mix two versions.
    /// </summary>
    internal static bool IsPublishedExe(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
        {
            return false;
        }

        var name = Path.GetFileNameWithoutExtension(path);
        if (string.Equals(name, "dotnet", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "testhost", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var folder = Path.GetDirectoryName(path);
        return !string.IsNullOrEmpty(folder) && !File.Exists(Path.Combine(folder, name + ".dll"));
    }

    /// <summary>Where the download of <paramref name="version"/> is kept until it's installed.</summary>
    public string StagedPathFor(Version version) =>
        Path.Combine(UpdatesDirectory, $"{StagedPrefix}{version.Major}.{version.Minor}.{Math.Max(0, version.Build)}.exe");

    /// <summary>
    /// A download of <paramref name="release"/> kept from before (Later, then Windows shut down), so it isn't fetched
    /// again. Downloads are only given this name once verified; the size check catches a file changed since.
    /// </summary>
    public string? FindStaged(UpdateRelease release)
    {
        ArgumentNullException.ThrowIfNull(release);
        var path = StagedPathFor(release.Version);
        try
        {
            var file = new FileInfo(path);
            return file.Exists && file.Length > 2 && (release.AssetSizeBytes <= 0 || file.Length == release.AssetSizeBytes) ? path : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The ticket that installs <paramref name="stagedPath"/> over this Sparkie as it closes.</summary>
    /// <param name="restart">Restart &amp; update: start Sparkie again where it was, asking Windows for permission if needed.
    /// Otherwise it installs quietly as Sparkie quits.</param>
    public UpdateTicket TicketFor(string stagedPath, Version from, Version to, bool restart, bool startHidden, bool resumeSync) => new()
    {
        StagedPath = stagedPath,
        TargetPath = TargetPath ?? string.Empty,
        ProcessId = Environment.ProcessId,
        FromVersion = Display(from),
        ToVersion = Display(to),
        Relaunch = restart,
        AllowElevation = restart,
        StartHidden = restart && startHidden,
        ResumeSync = restart && resumeSync,
        OutcomePath = OutcomePath,
    };

    /// <summary>Writes the ticket and starts the downloaded Sparkie.exe as the installer; it waits for this process to exit.</summary>
    public void StartInstaller(UpdateTicket ticket)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        UpdateInstaller.WriteTicket(UpdateFiles.Instance, TicketPath, ticket);
        using var process = Process.Start(InstallerStartInfo(ticket.StagedPath, TicketPath))
            ?? throw new InvalidOperationException("Windows didn't start the installer.");
        if (OperatingSystem.IsWindows())
        {
            try
            {
                // Sparkie is in front (the person just chose Restart & update): let the installer bring Windows'
                // permission prompt to the front too, rather than have it flash in the taskbar.
                _ = AllowSetForegroundWindow(process.Id);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
            }
        }
    }

    internal static ProcessStartInfo InstallerStartInfo(string stagedPath, string ticketPath)
    {
        var info = new ProcessStartInfo(stagedPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(stagedPath) ?? string.Empty,
        };
        foreach (var argument in UpdateInstaller.InstallArguments(ticketPath))
        {
            info.ArgumentList.Add(argument);
        }

        return info;
    }

    /// <summary>How the last install went, read once. Null when there's nothing to say.</summary>
    public UpdateOutcome? TakeOutcome() => UpdateInstaller.TakeOutcome(UpdateFiles.Instance, OutcomePath);

    /// <summary>
    /// Removes what earlier updates left: installed or older downloads, half-finished downloads of them, the ticket,
    /// and the old exe kept beside Sparkie while a new one proved it starts. A download newer than
    /// <paramref name="current"/> is kept: it's still to be installed.
    /// </summary>
    public void CleanUp(Version current)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (TargetPath is { } target)
        {
            // ".bak" is what Sparkie 0.1 left when it updated itself.
            foreach (var leftover in new[] { target + ".bak", UpdateInstaller.BackupPath(target), UpdateInstaller.IncomingPath(target) })
            {
                TryDelete(leftover);
            }
        }

        try
        {
            if (!Directory.Exists(UpdatesDirectory))
            {
                return;
            }

            foreach (var file in Directory.EnumerateFiles(UpdatesDirectory))
            {
                if (StagedVersion(Path.GetFileName(file)) is not { } version || version <= current)
                {
                    TryDelete(file);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>The version in a download's name (<c>Sparkie-1.2.3.exe</c>, or <c>.exe.tmp</c> while downloading).</summary>
    private static Version? StagedVersion(string fileName)
    {
        if (!fileName.StartsWith(StagedPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var end = fileName.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return end > StagedPrefix.Length && Version.TryParse(fileName[StagedPrefix.Length..end], out var version) ? version : null;
    }

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(int processId);

    private static string Display(Version version) => $"{version.Major}.{version.Minor}.{Math.Max(0, version.Build)}";

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Still in use (the installer runs a few seconds more), or a folder that needs permission: next time.
        }
    }
}
