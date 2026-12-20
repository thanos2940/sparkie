using System.Security;
using Sparkie.Core.Startup;
using Xunit;

namespace Sparkie.Core.Tests;

public sealed class WindowsStartupCommandTests
{
    [Theory]
    [InlineData("\"C:\\Apps\\Sparkie.exe\"", @"C:\Apps\Sparkie.exe", "")]
    [InlineData("\"C:\\Apps\\Sparkie.exe\" --minimized", @"C:\Apps\Sparkie.exe", "--minimized")]
    [InlineData("  \"C:\\Program Files\\Sparkie\\Sparkie.exe\"  --minimized  ", @"C:\Program Files\Sparkie\Sparkie.exe", "--minimized")]
    [InlineData(@"C:\Apps\Sparkie.exe", @"C:\Apps\Sparkie.exe", "")]
    [InlineData(@"C:\Apps\Sparkie.exe --minimized", @"C:\Apps\Sparkie.exe", "--minimized")]
    [InlineData(@"C:\Program Files\Sparkie\Sparkie.exe", @"C:\Program Files\Sparkie\Sparkie.exe", "")]
    [InlineData(@"C:\Program Files\Sparkie\Sparkie.exe --minimized", @"C:\Program Files\Sparkie\Sparkie.exe", "--minimized")]
    public void TryParse_handles_quoted_and_unquoted_run_key_values(
        string rawValue,
        string expectedPath,
        string expectedArgs)
    {
        Assert.True(WindowsStartupCommand.TryParse(rawValue, out var path, out var args));
        Assert.Equal(expectedPath, path);
        Assert.Equal(expectedArgs, args);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\"\"")]
    [InlineData("\"\" --minimized")]
    [InlineData("\"   \"")]
    public void TryParse_rejects_empty_or_malformed_values(string? rawValue)
    {
        Assert.False(WindowsStartupCommand.TryParse(rawValue, out _, out _));
    }

    [Fact]
    public void Format_quotes_executable_path_without_minimized_flag()
    {
        var formatted = WindowsStartupCommand.Format(@"C:\Users\Alex\Sparkie\Sparkie.exe");
        Assert.Equal("\"C:\\Users\\Alex\\Sparkie\\Sparkie.exe\"", formatted);
        Assert.DoesNotContain("--minimized", formatted, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("\"C:\\Apps\\Sparkie.exe\"", @"C:\Apps\Sparkie.exe", true)]
    [InlineData("\"c:/apps/sparkie.exe\" --minimized", @"C:\Apps\Sparkie.exe", true)]
    [InlineData(@"C:\Apps\Sparkie.exe", @"C:\Apps\Sparkie.exe", true)]
    [InlineData(@"C:\Apps\Sparkie.exe --minimized", @"C:\Apps\Sparkie.exe", true)]
    [InlineData("\"C:\\Old\\Sparkie.exe\"", @"C:\New\Sparkie.exe", false)]
    [InlineData("", @"C:\New\Sparkie.exe", false)]
    [InlineData(null, @"C:\New\Sparkie.exe", false)]
    public void IsEnabled_returns_true_only_when_registered_path_matches_current_executable(
        string? rawValue,
        string currentExecutablePath,
        bool expected)
    {
        Assert.Equal(expected, WindowsStartupCommand.IsEnabled(rawValue, currentExecutablePath));
    }

    [Fact]
    public void Reconcile_returns_disabled_when_run_key_is_absent()
    {
        string? written = null;
        var result = WindowsStartupCommand.Reconcile(
            @"C:\New\Sparkie.exe",
            readRunValue: () => null,
            writeRunValue: v => written = v,
            fileExists: _ => false);

        Assert.Equal(StartupReconcileStatus.Disabled, result.Status);
        Assert.Null(result.Problem);
        Assert.Null(written);
    }

    [Fact]
    public void Reconcile_does_not_write_when_already_matching_without_minimized()
    {
        string? written = null;
        var result = WindowsStartupCommand.Reconcile(
            @"C:\Apps\Sparkie.exe",
            readRunValue: () => "\"C:\\Apps\\Sparkie.exe\"",
            writeRunValue: v => written = v,
            fileExists: _ => true);

        Assert.Equal(StartupReconcileStatus.UpToDate, result.Status);
        Assert.Null(result.Problem);
        Assert.Null(written);
    }

    [Fact]
    public void Reconcile_rewrites_legacy_minimized_entry_for_same_executable()
    {
        string? written = null;
        var result = WindowsStartupCommand.Reconcile(
            @"C:\Apps\Sparkie.exe",
            readRunValue: () => "\"C:\\Apps\\Sparkie.exe\" --minimized",
            writeRunValue: v => written = v,
            fileExists: _ => true);

        Assert.Equal(StartupReconcileStatus.MigratedLegacyMinimized, result.Status);
        Assert.Null(result.Problem);
        Assert.Equal("\"C:\\Apps\\Sparkie.exe\"", written);
    }

    [Fact]
    public void Reconcile_auto_heals_stale_missing_path_without_minimized_flag()
    {
        string? written = null;
        var result = WindowsStartupCommand.Reconcile(
            @"C:\NewFolder\Sparkie.exe",
            readRunValue: () => "\"C:\\OldFolder\\Sparkie.exe\" --minimized",
            writeRunValue: v => written = v,
            fileExists: _ => false);

        Assert.Equal(StartupReconcileStatus.RepairedMissingPath, result.Status);
        Assert.Equal(@"C:\OldFolder\Sparkie.exe", result.RegisteredPath);
        Assert.Null(result.Problem);
        Assert.Equal("\"C:\\NewFolder\\Sparkie.exe\"", written);
    }

    [Fact]
    public void Reconcile_leaves_existing_different_executable_intact_and_reports_conflict()
    {
        string? written = null;
        var result = WindowsStartupCommand.Reconcile(
            @"C:\NewFolder\Sparkie.exe",
            readRunValue: () => "\"C:\\OldFolder\\Sparkie.exe\"",
            writeRunValue: v => written = v,
            fileExists: path => string.Equals(path, @"C:\OldFolder\Sparkie.exe", StringComparison.OrdinalIgnoreCase));

        Assert.Equal(StartupReconcileStatus.ConflictDifferentExecutable, result.Status);
        Assert.Equal(@"C:\OldFolder\Sparkie.exe", result.RegisteredPath);
        Assert.Null(written);
        Assert.NotNull(result.Problem);
        Assert.Contains(@"C:\OldFolder\Sparkie.exe", result.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void Reconcile_records_problem_when_registry_write_fails_during_repair()
    {
        var result = WindowsStartupCommand.Reconcile(
            @"C:\NewFolder\Sparkie.exe",
            readRunValue: () => "\"C:\\Missing\\Sparkie.exe\"",
            writeRunValue: _ => throw new UnauthorizedAccessException("Access to the registry key is denied."),
            fileExists: _ => false);

        Assert.Equal(StartupReconcileStatus.RepairFailed, result.Status);
        Assert.NotNull(result.Problem);
        Assert.Contains("Access to the registry key is denied.", result.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void Reconcile_records_problem_when_registry_read_fails()
    {
        var result = WindowsStartupCommand.Reconcile(
            @"C:\Apps\Sparkie.exe",
            readRunValue: () => throw new SecurityException("Registry read blocked."),
            writeRunValue: _ => { },
            fileExists: _ => false);

        Assert.Equal(StartupReconcileStatus.RepairFailed, result.Status);
        Assert.NotNull(result.Problem);
        Assert.Contains("Registry read blocked.", result.Problem, StringComparison.Ordinal);
    }
}
