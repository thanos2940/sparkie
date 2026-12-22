using Sparkie.Core.Updates;
using Xunit;

namespace Sparkie.Core.Tests;

public sealed class UpdateInstallerTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 10, 0, 0, TimeSpan.Zero);

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("sparkie-update-");
    private readonly string _target;
    private readonly string _staged;
    private readonly string _ticketPath;
    private readonly string _outcomePath;

    public UpdateInstallerTests()
    {
        var app = Directory.CreateDirectory(Path.Combine(_root.FullName, "Sparkie")).FullName;
        var updates = Directory.CreateDirectory(Path.Combine(_root.FullName, "Updates")).FullName;
        _target = Path.Combine(app, "Sparkie.exe");
        _staged = Path.Combine(updates, "Sparkie-0.2.0.exe");
        _ticketPath = Path.Combine(updates, "install.json");
        _outcomePath = Path.Combine(_root.FullName, "update-result.json");
        File.WriteAllText(_target, "old");
        File.WriteAllText(_staged, "new");
    }

    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public void Restart_and_update_puts_the_new_exe_in_place_starts_it_and_says_how_it_went()
    {
        var processes = new FakeProcesses();
        var ticket = Ticket(startHidden: true, resumeSync: true);

        var code = Installer(new FakeFiles(), processes).Install(ticket, _ticketPath);

        Assert.Equal(UpdateInstaller.ExitInstalled, code);
        Assert.Equal("new", File.ReadAllText(_target));
        Assert.Equal([(4242, UpdateInstaller.ExitWait)], processes.Waits);
        Assert.Equal(["new"], processes.StartedVersions);
        Assert.Equal([_target], processes.Started);
        Assert.Empty(processes.ElevatedRuns);
        AssertNoLeftovers();

        var outcome = UpdateInstaller.TakeOutcome(UpdateFiles.Instance, _outcomePath);
        Assert.NotNull(outcome);
        Assert.Equal(UpdateInstallStatus.Installed, outcome.Status);
        Assert.Equal("0.1.2", outcome.FromVersion);
        Assert.Equal("0.2.0", outcome.ToVersion);
        Assert.Null(outcome.Message);
        Assert.True(outcome.StartHidden);
        Assert.True(outcome.ResumeSync);
        Assert.True(outcome.IsFresh(Now));
    }

    [Fact]
    public void Installing_as_Sparkie_quits_swaps_the_exe_without_starting_it_or_keeping_the_old_one()
    {
        var processes = new FakeProcesses();
        var files = new FakeFiles();

        var code = Installer(files, processes).Install(Ticket(relaunch: false, allowElevation: false), _ticketPath);

        Assert.Equal(UpdateInstaller.ExitInstalled, code);
        Assert.Equal("new", File.ReadAllText(_target));
        Assert.Empty(processes.Started);
        Assert.DoesNotContain(files.Copies, copy => copy.Destination == UpdateInstaller.BackupPath(_target));
        AssertNoLeftovers();
        Assert.Equal(UpdateInstallStatus.Installed, UpdateInstaller.TakeOutcome(UpdateFiles.Instance, _outcomePath)?.Status);
    }

    [Fact]
    public void A_protected_folder_asks_Windows_for_permission_and_the_elevated_run_swaps_the_files()
    {
        var processes = new FakeProcesses();
        var ticket = Ticket();
        UpdateInstaller.WriteTicket(UpdateFiles.Instance, _ticketPath, ticket);

        // The elevated run is the installer again, with the rights to change the folder.
        processes.Elevated = args => Installer(new FakeFiles(), new FakeProcesses()).Run(args);
        var code = Installer(new FakeFiles { Writable = false }, processes).Install(ticket, _ticketPath);

        Assert.Equal(UpdateInstaller.ExitInstalled, code);
        var elevated = Assert.Single(processes.ElevatedRuns);
        Assert.Equal([UpdateInstaller.InstallArgument, _ticketPath, UpdateInstaller.ElevatedArgument], elevated);

        // Permission is asked for first, while the Sparkie that started the install is still in front; it's started
        // again only once it has closed.
        Assert.Equal(["elevate", "wait 4242", "start"], processes.Events);
        Assert.Equal("new", File.ReadAllText(_target));
        Assert.Equal(["new"], processes.StartedVersions);
        AssertNoLeftovers();
        Assert.Equal(UpdateInstallStatus.Installed, UpdateInstaller.TakeOutcome(UpdateFiles.Instance, _outcomePath)?.Status);
    }

    [Fact]
    public void Saying_no_to_Windows_keeps_the_old_version_and_reopens_it()
    {
        var processes = new FakeProcesses { Elevated = _ => throw new OperationCanceledException() };

        var code = Installer(new FakeFiles { Writable = false }, processes).Install(Ticket(), _ticketPath);

        Assert.Equal(UpdateInstaller.ExitFailed, code);
        Assert.Single(processes.ElevatedRuns);
        Assert.Equal("old", File.ReadAllText(_target));
        Assert.Equal(["old"], processes.StartedVersions);
        Assert.Equal(["elevate", "wait 4242", "start"], processes.Events);
        AssertNoLeftovers();
        var outcome = UpdateInstaller.TakeOutcome(UpdateFiles.Instance, _outcomePath);
        Assert.Equal(UpdateInstallStatus.Cancelled, outcome?.Status);
        Assert.Contains("permission", outcome?.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Installing_as_Sparkie_quits_never_asks_for_permission_but_says_the_folder_needs_it()
    {
        var processes = new FakeProcesses();

        var code = Installer(new FakeFiles { Writable = false }, processes)
            .Install(Ticket(relaunch: false, allowElevation: false), _ticketPath);

        Assert.Equal(UpdateInstaller.ExitFailed, code);
        Assert.Empty(processes.ElevatedRuns);
        Assert.Empty(processes.Started);
        Assert.Equal("old", File.ReadAllText(_target));
        var outcome = UpdateInstaller.TakeOutcome(UpdateFiles.Instance, _outcomePath);
        Assert.Equal(UpdateInstallStatus.NeedsPermission, outcome?.Status);
        Assert.Contains(Path.GetDirectoryName(_target)!, outcome?.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_folder_even_the_elevated_run_cant_change_says_to_move_Sparkie()
    {
        var processes = new FakeProcesses { Elevated = _ => UpdateInstaller.ExitAccessDenied };

        var code = Installer(new FakeFiles { Writable = false }, processes).Install(Ticket(), _ticketPath);

        Assert.Equal(UpdateInstaller.ExitFailed, code);
        Assert.Equal("old", File.ReadAllText(_target));
        Assert.Equal(["old"], processes.StartedVersions);
        var outcome = UpdateInstaller.TakeOutcome(UpdateFiles.Instance, _outcomePath);
        Assert.Equal(UpdateInstallStatus.Failed, outcome?.Status);
        Assert.Contains("Move Sparkie.exe to another folder", outcome?.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_new_version_that_closes_as_it_starts_is_replaced_by_the_old_one_which_is_reopened()
    {
        // The first start crashes (an unhandled .NET exception's exit code); the second keeps running.
        var processes = new FakeProcesses();
        processes.ExitCodes.Enqueue(unchecked((int)0xE0434352));

        var code = Installer(new FakeFiles(), processes).Install(Ticket(), _ticketPath);

        Assert.Equal(UpdateInstaller.ExitFailed, code);
        Assert.Equal(["new", "old"], processes.StartedVersions);
        Assert.Equal("old", File.ReadAllText(_target));
        AssertNoLeftovers();
        var outcome = UpdateInstaller.TakeOutcome(UpdateFiles.Instance, _outcomePath);
        Assert.Equal(UpdateInstallStatus.Failed, outcome?.Status);
        Assert.Contains("previous one was put back", outcome?.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_new_version_closed_normally_in_its_first_seconds_is_kept()
    {
        var processes = new FakeProcesses();
        processes.ExitCodes.Enqueue(0);

        var code = Installer(new FakeFiles(), processes).Install(Ticket(), _ticketPath);

        Assert.Equal(UpdateInstaller.ExitInstalled, code);
        Assert.Equal(["new"], processes.StartedVersions);
        Assert.Equal("new", File.ReadAllText(_target));
        AssertNoLeftovers();
    }

    [Fact]
    public void A_briefly_locked_exe_is_tried_again()
    {
        var files = new FakeFiles { FailingMovesToTarget = 2 };

        var code = Installer(files, new FakeProcesses()).Install(Ticket(), _ticketPath);

        Assert.Equal(UpdateInstaller.ExitInstalled, code);
        Assert.Equal(3, files.MovesToTarget);
        Assert.Equal("new", File.ReadAllText(_target));
        AssertNoLeftovers();
    }

    [Fact]
    public void An_exe_that_stays_locked_keeps_the_old_version_reopens_it_and_leaves_nothing_behind()
    {
        var files = new FakeFiles { FailingMovesToTarget = int.MaxValue };
        var processes = new FakeProcesses();

        var code = Installer(files, processes, attempts: 4).Install(Ticket(), _ticketPath);

        Assert.Equal(UpdateInstaller.ExitFailed, code);
        Assert.Equal(4, files.MovesToTarget);
        Assert.Equal("old", File.ReadAllText(_target));
        Assert.Equal(["old"], processes.StartedVersions);
        AssertNoLeftovers();
        var outcome = UpdateInstaller.TakeOutcome(UpdateFiles.Instance, _outcomePath);
        Assert.Equal(UpdateInstallStatus.Failed, outcome?.Status);
        Assert.Contains("Sparkie.exe couldn't be replaced", outcome?.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_installer_puts_its_own_exe_in_place_and_says_so_when_it_is_missing()
    {
        var self = Path.Combine(_root.FullName, "Updates", "running.exe");
        File.WriteAllText(self, "self");
        Assert.Equal(UpdateInstaller.ExitInstalled, Installer(new FakeFiles(), new FakeProcesses(), self: self).Install(Ticket(), _ticketPath));
        Assert.Equal("self", File.ReadAllText(_target));

        File.WriteAllText(_target, "old");
        File.Delete(self);
        var processes = new FakeProcesses();
        Assert.Equal(UpdateInstaller.ExitFailed, Installer(new FakeFiles(), processes, self: self).Install(Ticket(), _ticketPath));
        Assert.Equal("old", File.ReadAllText(_target));
        Assert.Equal(["old"], processes.StartedVersions);
        Assert.Equal("The downloaded update was missing.", UpdateInstaller.TakeOutcome(UpdateFiles.Instance, _outcomePath)?.Message);
    }

    [Fact]
    public void Run_reads_the_ticket_and_installs_and_the_elevated_run_only_swaps_the_files()
    {
        UpdateInstaller.WriteTicket(UpdateFiles.Instance, _ticketPath, Ticket());
        var processes = new FakeProcesses();

        var elevated = Installer(new FakeFiles(), processes)
            .Run([UpdateInstaller.InstallArgument, _ticketPath, UpdateInstaller.ElevatedArgument]);

        Assert.Equal(UpdateInstaller.ExitInstalled, elevated);
        Assert.Equal("new", File.ReadAllText(_target));
        Assert.Equal(["wait 4242"], processes.Events);
        Assert.Empty(processes.Started);
        Assert.False(File.Exists(_outcomePath));
        AssertNoLeftovers();

        Assert.Equal(
            UpdateInstaller.ExitAccessDenied,
            Installer(new FakeFiles { Writable = false }, processes)
                .Run([UpdateInstaller.InstallArgument, _ticketPath, UpdateInstaller.ElevatedArgument]));

        File.WriteAllText(_target, "old");
        Assert.Equal(UpdateInstaller.ExitInstalled, Installer(new FakeFiles(), processes).Run(UpdateInstaller.InstallArguments(_ticketPath)));
        Assert.Equal("new", File.ReadAllText(_target));
        Assert.Equal(["new"], processes.StartedVersions);
    }

    [Fact]
    public void A_command_line_or_ticket_that_doesnt_make_sense_changes_nothing()
    {
        var processes = new FakeProcesses();
        var installer = Installer(new FakeFiles(), processes);
        var missing = Path.Combine(_root.FullName, "missing.json");
        Assert.False(UpdateInstaller.IsInstallCommand([]));
        Assert.False(UpdateInstaller.IsInstallCommand(["--minimized"]));
        Assert.False(UpdateInstaller.IsInstallCommand([UpdateInstaller.InstallArgument]));
        Assert.True(UpdateInstaller.IsInstallCommand([UpdateInstaller.InstallArgument, missing]));

        Assert.Equal(UpdateInstaller.ExitBadCommand, installer.Run([]));
        Assert.Equal(UpdateInstaller.ExitBadCommand, installer.Run([UpdateInstaller.InstallArgument]));
        Assert.Equal(UpdateInstaller.ExitBadCommand, installer.Run([UpdateInstaller.InstallArgument, missing]));

        File.WriteAllText(_ticketPath, "{ not json");
        Assert.Equal(UpdateInstaller.ExitBadCommand, installer.Run([UpdateInstaller.InstallArgument, _ticketPath]));

        foreach (var bad in new[]
                 {
                     Ticket(target: "Sparkie.exe"),
                     Ticket(target: Path.Combine(_root.FullName, "Sparkie", "notes.txt")),
                     Ticket(staged: "Sparkie-0.2.0.exe"),
                 })
        {
            UpdateInstaller.WriteTicket(UpdateFiles.Instance, _ticketPath, bad);
            Assert.Equal(UpdateInstaller.ExitBadCommand, installer.Run([UpdateInstaller.InstallArgument, _ticketPath]));
        }

        Assert.Equal("old", File.ReadAllText(_target));
        Assert.Empty(processes.Waits);
        Assert.Empty(processes.Started);
        Assert.False(File.Exists(_outcomePath));
    }

    [Fact]
    public void A_ticket_round_trips_and_the_outcome_is_read_once_and_fresh_only_briefly()
    {
        var ticket = Ticket(startHidden: true, resumeSync: true);
        UpdateInstaller.WriteTicket(UpdateFiles.Instance, _ticketPath, ticket);
        var read = UpdateInstaller.ReadTicket(UpdateFiles.Instance, _ticketPath);
        Assert.NotNull(read);
        Assert.Equal(
            (ticket.StagedPath, ticket.TargetPath, ticket.ProcessId, ticket.FromVersion, ticket.ToVersion, ticket.Relaunch, ticket.AllowElevation, ticket.StartHidden, ticket.ResumeSync, ticket.OutcomePath),
            (read.StagedPath, read.TargetPath, read.ProcessId, read.FromVersion, read.ToVersion, read.Relaunch, read.AllowElevation, read.StartHidden, read.ResumeSync, read.OutcomePath));
        Assert.Contains("\"targetPath\"", File.ReadAllText(_ticketPath), StringComparison.Ordinal);
        Assert.Null(UpdateInstaller.ReadTicket(UpdateFiles.Instance, Path.Combine(_root.FullName, "missing.json")));

        Assert.Null(UpdateInstaller.TakeOutcome(UpdateFiles.Instance, _outcomePath));
        Installer(new FakeFiles(), new FakeProcesses()).Install(Ticket(relaunch: false), _ticketPath);
        Assert.Contains("\"installed\"", File.ReadAllText(_outcomePath), StringComparison.OrdinalIgnoreCase);
        var outcome = UpdateInstaller.TakeOutcome(UpdateFiles.Instance, _outcomePath);
        Assert.NotNull(outcome);
        Assert.Null(UpdateInstaller.TakeOutcome(UpdateFiles.Instance, _outcomePath));

        Assert.True(outcome.IsFresh(Now));
        Assert.True(outcome.IsFresh(Now + TimeSpan.FromSeconds(90)));
        Assert.False(outcome.IsFresh(Now + TimeSpan.FromMinutes(3)));
        Assert.False(outcome.IsFresh(Now - TimeSpan.FromMinutes(1)));

        File.WriteAllText(_outcomePath, "garbage");
        Assert.Null(UpdateInstaller.TakeOutcome(UpdateFiles.Instance, _outcomePath));
    }

    [Fact]
    public void Ticket_and_outcome_preserve_camelCase_string_enum_wire_format_and_read_legacy_payloads()
    {
        var ticket = Ticket(startHidden: true, resumeSync: true);
        UpdateInstaller.WriteTicket(UpdateFiles.Instance, _ticketPath, ticket);
        var ticketJson = File.ReadAllText(_ticketPath);
        Assert.Contains("\n  \"stagedPath\":", ticketJson, StringComparison.Ordinal);
        Assert.Contains("\"targetPath\":", ticketJson, StringComparison.Ordinal);
        Assert.Contains("\"processId\": 4242", ticketJson, StringComparison.Ordinal);
        Assert.Contains("\"fromVersion\": \"0.1.2\"", ticketJson, StringComparison.Ordinal);
        Assert.Contains("\"toVersion\": \"0.2.0\"", ticketJson, StringComparison.Ordinal);
        Assert.Contains("\"relaunch\": true", ticketJson, StringComparison.Ordinal);
        Assert.Contains("\"allowElevation\": true", ticketJson, StringComparison.Ordinal);
        Assert.Contains("\"startHidden\": true", ticketJson, StringComparison.Ordinal);
        Assert.Contains("\"resumeSync\": true", ticketJson, StringComparison.Ordinal);
        Assert.Contains("\"outcomePath\":", ticketJson, StringComparison.Ordinal);

        // Legacy ticket written by an older version (missing optional flags, plus unknown extra fields).
        var legacyTicketJson = $$"""
            {
              "stagedPath": "{{_staged.Replace("\\", "\\\\", StringComparison.Ordinal)}}",
              "targetPath": "{{_target.Replace("\\", "\\\\", StringComparison.Ordinal)}}",
              "processId": 9876,
              "fromVersion": "0.1.0",
              "toVersion": "0.3.1",
              "relaunch": false,
              "unknownFutureField": "ignored"
            }
            """;
        File.WriteAllText(_ticketPath, legacyTicketJson);
        var legacyTicket = UpdateInstaller.ReadTicket(UpdateFiles.Instance, _ticketPath);
        Assert.NotNull(legacyTicket);
        Assert.Equal(_staged, legacyTicket.StagedPath);
        Assert.Equal(_target, legacyTicket.TargetPath);
        Assert.Equal(9876, legacyTicket.ProcessId);
        Assert.Equal("0.1.0", legacyTicket.FromVersion);
        Assert.Equal("0.3.1", legacyTicket.ToVersion);
        Assert.False(legacyTicket.Relaunch);
        Assert.True(legacyTicket.AllowElevation);
        Assert.False(legacyTicket.StartHidden);
        Assert.False(legacyTicket.ResumeSync);

        // Every UpdateInstallStatus serializes as its string name in camelCase JSON and round-trips.
        foreach (var status in Enum.GetValues<UpdateInstallStatus>())
        {
            var outcome = new UpdateOutcome
            {
                Status = status,
                FromVersion = "0.2.0",
                ToVersion = "0.3.1",
                Message = status == UpdateInstallStatus.Installed ? null : "detail",
                StartHidden = true,
                ResumeSync = true,
                WrittenAt = Now,
            };
            UpdateInstaller.WriteOutcome(UpdateFiles.Instance, _outcomePath, outcome);
            var outcomeJson = File.ReadAllText(_outcomePath);
            Assert.Contains($"\"status\": \"{status}\"", outcomeJson, StringComparison.Ordinal);
            Assert.Contains("\"fromVersion\": \"0.2.0\"", outcomeJson, StringComparison.Ordinal);
            Assert.Contains("\"toVersion\": \"0.3.1\"", outcomeJson, StringComparison.Ordinal);
            Assert.Contains("\"startHidden\": true", outcomeJson, StringComparison.Ordinal);
            Assert.Contains("\"resumeSync\": true", outcomeJson, StringComparison.Ordinal);
            Assert.Contains("\"writtenAt\":", outcomeJson, StringComparison.Ordinal);

            var readOutcome = UpdateInstaller.TakeOutcome(UpdateFiles.Instance, _outcomePath);
            Assert.NotNull(readOutcome);
            Assert.Equal(status, readOutcome.Status);
            Assert.Equal("0.2.0", readOutcome.FromVersion);
            Assert.Equal("0.3.1", readOutcome.ToVersion);
            Assert.Equal(outcome.Message, readOutcome.Message);
            Assert.Equal(Now, readOutcome.WrittenAt);
        }

        // Legacy outcome payload with camelCase keys and string enum value.
        const string legacyOutcomeJson = """
            {
              "status": "NeedsPermission",
              "fromVersion": "0.1.0",
              "toVersion": "0.2.0",
              "message": "Protected folder",
              "writtenAt": "2026-12-14T10:00:00+00:00",
              "extraField": 123
            }
            """;
        File.WriteAllText(_outcomePath, legacyOutcomeJson);
        var legacyOutcome = UpdateInstaller.TakeOutcome(UpdateFiles.Instance, _outcomePath);
        Assert.NotNull(legacyOutcome);
        Assert.Equal(UpdateInstallStatus.NeedsPermission, legacyOutcome.Status);
        Assert.Equal("0.1.0", legacyOutcome.FromVersion);
        Assert.Equal("0.2.0", legacyOutcome.ToVersion);
        Assert.Equal("Protected folder", legacyOutcome.Message);
        Assert.Equal(Now, legacyOutcome.WrittenAt);
    }

    [Fact]
    public void The_real_file_system_knows_a_folder_it_can_write_to()
    {
        Assert.True(UpdateFiles.Instance.CanWrite(_root.FullName));
        Assert.False(UpdateFiles.Instance.CanWrite(Path.Combine(_root.FullName, "no-such-folder")));
        Assert.Equal(["Sparkie", "Updates"], _root.GetFileSystemInfos().Select(info => info.Name).Order(StringComparer.Ordinal));
    }

    private static UpdateInstaller Installer(FakeFiles files, FakeProcesses processes, string? self = null, int attempts = 3) =>
        new(files, processes, self, attempts, TimeSpan.Zero, () => Now);

    private UpdateTicket Ticket(
        bool relaunch = true,
        bool allowElevation = true,
        bool startHidden = false,
        bool resumeSync = false,
        string? target = null,
        string? staged = null) => new()
    {
        StagedPath = staged ?? _staged,
        TargetPath = target ?? _target,
        ProcessId = 4242,
        FromVersion = "0.1.2",
        ToVersion = "0.2.0",
        Relaunch = relaunch,
        AllowElevation = allowElevation,
        StartHidden = startHidden,
        ResumeSync = resumeSync,
        OutcomePath = _outcomePath,
    };

    private void AssertNoLeftovers()
    {
        Assert.False(File.Exists(UpdateInstaller.IncomingPath(_target)), "the .new copy was left behind");
        Assert.False(File.Exists(UpdateInstaller.BackupPath(_target)), "the .old backup was left behind");
    }

    /// <summary>The real files in the test's folder, made to fail the ways Windows does.</summary>
    private sealed class FakeFiles : IUpdateFiles
    {
        public bool Writable { get; init; } = true;

        /// <summary>Renames over Sparkie.exe that fail as if a virus scanner held it open.</summary>
        public int FailingMovesToTarget { get; init; }

        public int MovesToTarget { get; private set; }

        public List<(string Source, string Destination)> Copies { get; } = [];

        public bool Exists(string path) => UpdateFiles.Instance.Exists(path);

        public bool CanWrite(string directory) => Writable && UpdateFiles.Instance.CanWrite(directory);

        public void Copy(string source, string destination)
        {
            Copies.Add((source, destination));
            UpdateFiles.Instance.Copy(source, destination);
        }

        public void Move(string source, string destination)
        {
            if (destination.EndsWith("Sparkie.exe", StringComparison.Ordinal) && source.EndsWith(".new", StringComparison.Ordinal))
            {
                MovesToTarget++;
                if (MovesToTarget <= FailingMovesToTarget)
                {
                    throw new IOException("The process cannot access the file because it is being used by another process.");
                }
            }

            UpdateFiles.Instance.Move(source, destination);
        }

        public void Delete(string path) => UpdateFiles.Instance.Delete(path);

        public string? ReadAllText(string path) => UpdateFiles.Instance.ReadAllText(path);

        public void WriteAllText(string path, string text) => UpdateFiles.Instance.WriteAllText(path, text);
    }

    private sealed class FakeProcesses : IUpdateProcesses
    {
        public List<(int ProcessId, TimeSpan Timeout)> Waits { get; } = [];

        /// <summary>What happened, in order: <c>wait</c>, <c>elevate</c>, <c>start</c>.</summary>
        public List<string> Events { get; } = [];

        public List<IReadOnlyList<string>> ElevatedRuns { get; } = [];

        /// <summary>What the elevated run does; unset, Windows can't start it.</summary>
        public Func<IReadOnlyList<string>, int>? Elevated { get; set; }

        public List<string> Started { get; } = [];

        /// <summary>The contents of the exe each time it was started: which version ran.</summary>
        public List<string> StartedVersions { get; } = [];

        /// <summary>For each start, its exit code in the first seconds (none: it keeps running).</summary>
        public Queue<int> ExitCodes { get; } = new();

        public bool WaitForExit(int processId, TimeSpan timeout)
        {
            Waits.Add((processId, timeout));
            Events.Add($"wait {processId}");
            return true;
        }

        public int RunElevated(IReadOnlyList<string> arguments)
        {
            ElevatedRuns.Add([.. arguments]);
            Events.Add("elevate");
            return Elevated is { } run ? run(arguments) : throw new InvalidOperationException("No elevation in tests.");
        }

        public IStartedProcess? Start(string path)
        {
            Started.Add(path);
            Events.Add("start");
            StartedVersions.Add(File.ReadAllText(path));
            return new StartedProcess(ExitCodes.TryDequeue(out var code) ? code : null);
        }
    }

    private sealed class StartedProcess(int? exitCode) : IStartedProcess
    {
        public int? WaitForExit(TimeSpan timeout) => exitCode;

        public void Dispose()
        {
        }
    }
}
