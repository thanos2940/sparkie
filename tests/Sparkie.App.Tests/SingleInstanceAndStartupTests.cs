using System.Diagnostics;
using Avalonia.Headless.XUnit;
using Sparkie.App.Services;
using Sparkie.App.ViewModels;
using Sparkie.Core.Startup;
using Xunit;

namespace Sparkie.App.Tests;

public sealed class SingleInstanceAndStartupTests
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task SingleInstance_listener_receives_signals_and_disposes_cleanly_without_race()
    {
        using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset);
        var signalReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;

        var instance = SingleInstance.CreateForTesting(showEvent);
        instance.Listen(() =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                signalReceived.TrySetResult();
            }
        });

        showEvent.Set();
        await signalReceived.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
        Assert.Equal(1, Volatile.Read(ref calls));

        // Dispose must cancel, join the listener thread, and dispose wait handles without ObjectDisposedException.
        instance.Dispose();
        // Repeated disposal (e.g. App.QuitCoreAsync followed by Program.Main's using) must be idempotent.
        instance.Dispose();
    }

    [Fact]
    public async Task SingleInstance_dispose_respects_bounded_join_timeout_when_callback_blocks()
    {
        using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset);
        var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseCallback = new ManualResetEventSlim(false);

        var instance = SingleInstance.CreateForTesting(showEvent);
        instance.Listen(() =>
        {
            callbackEntered.TrySetResult();
            releaseCallback.Wait(WaitTimeout);
        });

        showEvent.Set();
        await callbackEntered.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);

        var sw = Stopwatch.StartNew();
        try
        {
            instance.Dispose();
        }
        finally
        {
            releaseCallback.Set();
        }

        sw.Stop();
        // Bounded by ListenerShutdownTimeout (500 ms), with generous headroom for CI scheduling jitter.
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Dispose took {sw.Elapsed.TotalMilliseconds:F0} ms");
    }

    [AvaloniaFact]
    public async Task SettingsPage_shows_startup_problem_when_another_executable_is_registered_and_clears_when_enabled()
    {
        var startup = new FakeStartupRegistration(
            currentExecutablePath: @"C:\Users\Alex\Sparkie\Sparkie.exe",
            initialRunValue: "\"C:\\OldFolder\\Sparkie.exe\"",
            existingFiles: [@"C:\OldFolder\Sparkie.exe", @"C:\Users\Alex\Sparkie\Sparkie.exe"]);

        await using var ui = UiHarness.Create(UiTests.DemoConfig(), startup: startup);
        ui.ShowPage(AppPage.Settings);

        var settings = ui.Main.SettingsPage;
        Assert.True(settings.CanStartWithWindows);
        Assert.False(settings.StartWithWindows);
        Assert.NotNull(settings.StartupProblem);
        Assert.Contains(@"C:\OldFolder\Sparkie.exe", settings.StartupProblem, StringComparison.Ordinal);
        Assert.Equal("\"C:\\OldFolder\\Sparkie.exe\"", startup.RunValue);
        Assert.Contains(ui.VisibleTexts(), text => text.Contains(@"C:\OldFolder\Sparkie.exe", StringComparison.Ordinal));
        Assert.Empty(ui.BindingErrors);

        ui.Screenshot("settings-startup-problem");

        // Turning "Start Sparkie when I sign in to Windows" on switches startup to this copy and clears the warning.
        settings.StartWithWindows = true;
        UiHarness.Pump();

        Assert.True(settings.StartWithWindows);
        Assert.Null(settings.StartupProblem);
        Assert.Equal("\"C:\\Users\\Alex\\Sparkie\\Sparkie.exe\"", startup.RunValue);
        Assert.DoesNotContain("--minimized", startup.RunValue!, StringComparison.OrdinalIgnoreCase);
    }

    [AvaloniaFact]
    public async Task SettingsPage_shows_startup_problem_when_reconcile_registry_write_fails()
    {
        var startup = new FakeStartupRegistration(
            currentExecutablePath: @"C:\Users\Alex\Sparkie\Sparkie.exe",
            initialRunValue: "\"C:\\Missing\\Sparkie.exe\" --minimized",
            existingFiles: [@"C:\Users\Alex\Sparkie\Sparkie.exe"],
            writeFailure: new UnauthorizedAccessException("Registry write denied."));

        await using var ui = UiHarness.Create(UiTests.DemoConfig(), startup: startup);
        ui.ShowPage(AppPage.Settings);

        var settings = ui.Main.SettingsPage;
        Assert.False(settings.StartWithWindows);
        Assert.NotNull(settings.StartupProblem);
        Assert.Contains("Registry write denied.", settings.StartupProblem, StringComparison.Ordinal);
        Assert.Empty(ui.BindingErrors);
    }

    private sealed class FakeStartupRegistration(
        string currentExecutablePath,
        string? initialRunValue,
        IEnumerable<string> existingFiles,
        Exception? writeFailure = null) : IStartupRegistration
    {
        private readonly HashSet<string> _existingFiles = new(existingFiles, StringComparer.OrdinalIgnoreCase);

        public string? RunValue { get; private set; } = initialRunValue;

        public bool IsEnabled => WindowsStartupCommand.IsEnabled(RunValue, currentExecutablePath);

        public string? StartupProblem { get; private set; }

        public void SetEnabled(bool enabled)
        {
            if (writeFailure is not null)
            {
                throw writeFailure;
            }

            RunValue = enabled ? WindowsStartupCommand.Format(currentExecutablePath) : null;
            StartupProblem = null;
        }

        public void Reconcile()
        {
            var result = WindowsStartupCommand.Reconcile(
                currentExecutablePath,
                readRunValue: () => RunValue,
                writeRunValue: value =>
                {
                    if (writeFailure is not null)
                    {
                        throw writeFailure;
                    }

                    RunValue = value;
                },
                fileExists: _existingFiles.Contains);

            StartupProblem = result.Problem;
        }
    }
}
