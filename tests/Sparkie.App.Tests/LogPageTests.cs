using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Sparkie.App.Services;
using Sparkie.App.ViewModels;
using Sparkie.App.Views;
using Sparkie.Core.Logging;
using Xunit;

namespace Sparkie.App.Tests;

public sealed class LogPageTests
{
    [AvaloniaFact]
    public void Filtering_by_search_and_severity_preserves_buffered_entries_and_filters_flushed_rows()
    {
        using var log = new MemoryLog();
        log.Info("App", "Sparkie started");
        log.Warn("LAN", "Device 192.168.1.50 timed out");
        log.Error("Capture", "DXGI session lost");

        using var vm = new LogPageViewModel(log, "/tmp/sparkie-logs");
        Assert.Equal(3, vm.BufferedCount);
        Assert.Equal(3, vm.Lines.Count);

        // Case-insensitive search on Source and Message
        vm.SearchText = "dxgi";
        vm.FlushSearch();
        Assert.Single(vm.Lines);
        Assert.Equal("Capture", vm.Lines[0].Source);
        Assert.Equal(3, vm.BufferedCount);

        vm.SearchText = "lan";
        vm.FlushSearch();
        Assert.Single(vm.Lines);
        Assert.Equal("LAN", vm.Lines[0].Source);

        // Newly flushed entries follow active filter while all entries stay buffered
        log.Info("App", "Unrelated heartbeat");
        log.Error("LAN", "Socket closed unexpectedly");
        vm.Flush();

        Assert.Equal(5, vm.BufferedCount);
        Assert.Equal(2, vm.Lines.Count);
        Assert.All(vm.Lines, l => Assert.Equal("LAN", l.Source));

        // Severity filter: Errors only
        vm.SearchText = string.Empty;
        vm.SelectedSeverityFilter = vm.SeverityFilters.Single(f => f.Value == LogSeverityFilter.ErrorsOnly);
        Assert.Equal(2, vm.Lines.Count);
        Assert.All(vm.Lines, l => Assert.Equal(LogLevel.Error, l.Severity));

        // Severity filter: Warnings and errors
        vm.SelectedSeverityFilter = vm.SeverityFilters.Single(f => f.Value == LogSeverityFilter.WarningsAndErrors);
        Assert.Equal(3, vm.Lines.Count);
        Assert.All(vm.Lines, l => Assert.True(l.Severity >= LogLevel.Warning));

        // Severity filter: Info and above
        vm.SelectedSeverityFilter = vm.SeverityFilters.Single(f => f.Value == LogSeverityFilter.InfoAndAbove);
        Assert.Equal(5, vm.Lines.Count);

        // Reset restores all buffered entries
        vm.ResetFiltersCommand.Execute(null);
        Assert.Equal(5, vm.Lines.Count);
    }

    [AvaloniaFact]
    public void Unchecking_ShowDebug_immediately_hides_existing_debug_entries_and_blocks_new_ones()
    {
        using var log = new MemoryLog { MinimumLevel = LogLevel.Debug };
        log.Debug("BLE", "GATT notification received");
        log.Info("App", "Ready");

        using var vm = new LogPageViewModel(log, "/tmp/sparkie-logs");
        Assert.True(vm.ShowDebug);
        Assert.Equal(2, vm.Lines.Count);

        vm.ShowDebug = false;
        Assert.Equal(LogLevel.Info, log.MinimumLevel);
        Assert.Single(vm.Lines);
        Assert.Equal(LogLevel.Info, vm.Lines[0].Severity);
        Assert.Equal(2, vm.BufferedCount);

        // New debug writes are blocked by MemoryLog.MinimumLevel
        log.Debug("BLE", "Should not be recorded");
        vm.Flush();
        Assert.Equal(2, vm.BufferedCount);
        Assert.Single(vm.Lines);

        // Re-enabling ShowDebug brings back previously buffered debug entries
        vm.ShowDebug = true;
        Assert.Equal(LogLevel.Debug, log.MinimumLevel);
        Assert.Equal(2, vm.Lines.Count);
    }

    [AvaloniaFact]
    public void Buffer_caps_at_MaxLines_and_evicts_oldest_matching_rows()
    {
        using var log = new MemoryLog(capacity: 2000);
        using var vm = new LogPageViewModel(log, "/tmp/sparkie-logs");

        for (var i = 0; i < LogPageViewModel.MaxLines + 25; i++)
        {
            log.Info("Loop", $"Entry #{i}");
        }

        vm.Flush();

        Assert.Equal(LogPageViewModel.MaxLines, vm.BufferedCount);
        Assert.Equal(LogPageViewModel.MaxLines, vm.Lines.Count);
        Assert.Equal("Entry #25", vm.Lines[0].Message);
        Assert.Equal($"Entry #{LogPageViewModel.MaxLines + 24}", vm.Lines[^1].Message);
    }

    [AvaloniaFact]
    public void Empty_states_and_command_guards_distinguish_empty_log_from_zero_filter_matches()
    {
        using var log = new MemoryLog();
        using var vm = new LogPageViewModel(log, "/tmp/sparkie-logs");

        // Initially empty
        Assert.True(vm.IsEmptyLog);
        Assert.False(vm.IsZeroFilterMatches);
        Assert.False(vm.HasVisibleLines);
        Assert.False(vm.ClearCommand.CanExecute(null));
        Assert.Equal(string.Empty, vm.AllText());

        // Add entry
        log.Info("App", "Started");
        vm.Flush();
        Assert.False(vm.IsEmptyLog);
        Assert.False(vm.IsZeroFilterMatches);
        Assert.True(vm.HasVisibleLines);
        Assert.True(vm.ClearCommand.CanExecute(null));

        // Filter to zero matches
        vm.SearchText = "does-not-exist";
        vm.FlushSearch();
        Assert.False(vm.IsEmptyLog);
        Assert.True(vm.IsZeroFilterMatches);
        Assert.False(vm.HasVisibleLines);
        Assert.False(vm.ClearCommand.CanExecute(null));
        Assert.Equal(string.Empty, vm.AllText());

        // Reset filters brings entries back
        vm.ResetFiltersCommand.Execute(null);
        Assert.False(vm.IsZeroFilterMatches);
        Assert.True(vm.HasVisibleLines);
        Assert.Single(vm.Lines);

        // Clear transitions to empty log
        vm.ClearCommand.Execute(null);
        Assert.True(vm.IsEmptyLog);
        Assert.False(vm.IsZeroFilterMatches);
        Assert.False(vm.HasVisibleLines);
        Assert.False(vm.ClearCommand.CanExecute(null));
    }

    [AvaloniaFact]
    public void AllText_includes_diagnostic_header_and_excludes_secrets()
    {
        using var log = new MemoryLog();
        log.Info("App", "Connected to desk strip");
        log.Warn("Capture", "Transient DXGI retry");

        using var vm = new LogPageViewModel(
            log,
            "/home/secretuser/.config/Sparkie",
            diagnosticsProvider: () => new LogDiagnosticSnapshot("0.3.1", "TestOS 10.0", "WindowsCaptureProvider (Auto)", 3));

        vm.SelectedSeverityFilter = vm.SeverityFilters.Single(f => f.Value == LogSeverityFilter.WarningsAndErrors);
        vm.SearchText = "DXGI";

        var copied = vm.AllText();
        Assert.StartsWith("Sparkie diagnostics", copied);
        Assert.Contains("Version: 0.3.1", copied);
        Assert.Contains("OS: TestOS 10.0", copied);
        Assert.Contains("Capture: WindowsCaptureProvider (Auto)", copied);
        Assert.Contains("Devices: 3", copied);
        Assert.Contains("Filter: Severity=Warnings and errors, ShowDetails=Off, Search=\"DXGI\", Visible=1/2", copied);
        Assert.Contains("Transient DXGI retry", copied);
        Assert.DoesNotContain("Connected to desk strip", copied);
        Assert.DoesNotContain("secretuser", copied);
    }

    [AvaloniaFact]
    public void ShellLauncher_returns_failure_result_and_LogPageViewModel_surfaces_inline_error_and_logs_warning()
    {
        var emptyResult = ShellLauncher.Open(string.Empty);
        Assert.False(emptyResult.Succeeded);
        Assert.False(string.IsNullOrWhiteSpace(emptyResult.ErrorMessage));

        using var log = new MemoryLog();
        const string folderPath = "/nonexistent/sparkie/logs";
        using var vm = new LogPageViewModel(
            log,
            folderPath,
            openFolder: _ => ShellLaunchResult.Fail("Access is denied."));

        Assert.False(vm.HasFolderError);
        vm.OpenFolderCommand.Execute(null);

        Assert.True(vm.HasFolderError);
        Assert.Contains(folderPath, vm.FolderError);
        Assert.Contains("Access is denied.", vm.FolderError);

        vm.Flush();
        Assert.Contains(vm.Lines, l => l.Severity == LogLevel.Warning && l.Source == "Log" && l.Message.Contains(folderPath));

        vm.DismissFolderErrorCommand.Execute(null);
        Assert.False(vm.HasFolderError);
    }

    [AvaloniaFact]
    public async Task LogPage_UI_tailing_pauses_on_scroll_up_guards_empty_copy_exposes_tooltips_and_renders_states()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Log);

        var logPage = ui.Window.GetVisualDescendants().OfType<LogPage>().Single();
        var entries = logPage.FindControl<ListBox>("Entries")!;
        var copyButton = logPage.FindControl<Button>("CopyButton")!;
        var clearButton = logPage.FindControl<Button>("ClearButton")!;
        var emptyState = logPage.FindControl<StackPanel>("EmptyLogState")!;
        var zeroMatchState = logPage.FindControl<StackPanel>("ZeroMatchesState")!;

        // Populate enough rows to require vertical scrolling
        for (var i = 0; i < 60; i++)
        {
            if (i % 15 == 0)
            {
                ui.Host.Log.Error("VeryLongDiagnosticSourceNameForTooltipCheck", $"Simulated capture error #{i}");
            }
            else if (i % 7 == 0)
            {
                ui.Host.Log.Warn("LanDiscoveryService", $"Retry warning #{i}");
            }
            else
            {
                ui.Host.Log.Info("SyncEngine", $"Frame batch processed #{i}");
            }
        }

        ui.Main.LogPage.Flush();
        UiHarness.Pump();

        Assert.True(ui.Main.LogPage.FollowLatest);
        Assert.True(copyButton.IsEnabled);
        Assert.True(clearButton.IsEnabled);
        Assert.False(emptyState.IsVisible);
        Assert.False(zeroMatchState.IsVisible);

        // Verify live tailing scrolled near the bottom
        var scrollViewer = entries.GetVisualDescendants().OfType<ScrollViewer>().First();
        var maxOffset = Math.Max(0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);
        Assert.True(maxOffset > 0, "Expected log entries to overflow viewport height.");
        Assert.True(scrollViewer.Offset.Y >= maxOffset - 8.0, $"Expected auto-scroll to bottom (Offset={scrollViewer.Offset.Y}, Max={maxOffset}).");

        // Verify diagnostic copy content from MainViewModel wiring
        var allText = ui.Main.LogPage.AllText();
        Assert.Contains("PortableCaptureProvider", allText);
        Assert.Contains($"Devices: {ui.Main.Devices.Count}", allText);

        // Verify Source ToolTip.Tip and SelectableTextBlock on rendered rows
        var sourceBlocks = entries.GetVisualDescendants().OfType<TextBlock>()
            .Where(tb => ToolTip.GetTip(tb) is string s && !string.IsNullOrEmpty(s))
            .ToList();
        Assert.NotEmpty(sourceBlocks);
        Assert.NotEmpty(entries.GetVisualDescendants().OfType<SelectableTextBlock>());

        ui.Screenshot("log-populated");

        // Scrolling upward pauses live tailing
        scrollViewer.Offset = new Vector(0, 0);
        UiHarness.Pump();
        Assert.False(ui.Main.LogPage.FollowLatest);

        // New entries arriving while paused do not pull scroll back to bottom
        ui.Host.Log.Info("SyncEngine", "Arrived while paused");
        ui.Main.LogPage.Flush();
        UiHarness.Pump();
        Assert.False(ui.Main.LogPage.FollowLatest);
        Assert.True(scrollViewer.Offset.Y < maxOffset / 2);

        // Re-enabling FollowLatest scrolls back to bottom
        ui.Main.LogPage.FollowLatest = true;
        UiHarness.Pump();
        var newMaxOffset = Math.Max(0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);
        Assert.True(scrollViewer.Offset.Y >= newMaxOffset - 8.0);

        // Zero-match filter state
        ui.Main.LogPage.SearchText = "nonexistent-filter-query";
        ui.Main.LogPage.FlushSearch();
        UiHarness.Pump();
        Assert.True(zeroMatchState.IsVisible);
        Assert.False(emptyState.IsVisible);
        Assert.False(copyButton.IsEnabled);
        Assert.False(clearButton.IsEnabled);
        ui.Screenshot("log-zero-matches");

        // Reset filters brings entries back
        ui.Main.LogPage.ResetFiltersCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(zeroMatchState.IsVisible);
        Assert.True(copyButton.IsEnabled);

        // Narrow window layout check (1000 px minimum width)
        ui.Window.Width = 1000;
        UiHarness.Pump();
        ui.Screenshot("log-narrow");
        ui.Window.Width = 1280;
        UiHarness.Pump();

        // Clearing log shows empty state, disables Copy/Clear, and invoking Copy does not flash "Copied"
        ui.Main.LogPage.ClearCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(emptyState.IsVisible);
        Assert.False(copyButton.IsEnabled);
        Assert.False(clearButton.IsEnabled);

        copyButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        UiHarness.Pump();
        Assert.Equal("Copy", copyButton.Content);
        ui.Screenshot("log-empty");

        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public void LogPage_inline_folder_error_banner_renders_in_UI()
    {
        using var log = new MemoryLog();
        log.Info("App", "Started");
        const string badFolder = "/missing/sparkie/logs";
        using var vm = new LogPageViewModel(
            log,
            badFolder,
            openFolder: _ => ShellLaunchResult.Fail("No application is associated with the specified folder."));

        var page = new LogPage { DataContext = vm };
        var window = new Window { Content = page, Width = 1100, Height = 700 };
        window.Show();
        try
        {
            UiHarness.Pump();
            var banner = page.FindControl<Border>("FolderErrorBanner")!;
            var errorText = page.FindControl<TextBlock>("FolderErrorText")!;
            Assert.False(banner.IsVisible);

            vm.OpenFolderCommand.Execute(null);
            UiHarness.Pump();

            Assert.True(banner.IsVisible);
            Assert.Contains(badFolder, errorText.Text);
            Assert.Contains("No application is associated", errorText.Text);
            vm.Flush();
            UiHarness.Pump();
            Directory.CreateDirectory(UiHarness.ScreenshotDirectory);
            using var frame = Avalonia.Headless.HeadlessWindowExtensions.CaptureRenderedFrame(window);
            frame?.Save(Path.Combine(UiHarness.ScreenshotDirectory, "log-folder-error.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Timer_is_gated_on_page_and_window_visibility_and_stops_both_timers_on_deactivate()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());

        // Default page is Sync or Lights: log flush timer starts disabled.
        Assert.NotEqual(AppPage.Log, ui.Main.CurrentPage);
        Assert.False(ui.Main.LogPage.IsFlushTimerEnabled);

        // Logging while inactive queues without running the flush timer.
        ui.Host.Log.Info("Bg", "Queued while hidden");
        Assert.DoesNotContain(ui.Main.LogPage.Lines, l => l.Message == "Queued while hidden");

        // Navigating to Logs starts the timer and flushes immediately.
        ui.ShowPage(AppPage.Log);
        Assert.True(ui.Main.LogPage.IsFlushTimerEnabled);
        Assert.Contains(ui.Main.LogPage.Lines, l => l.Message == "Queued while hidden");

        // Start a debounced search, then hide the window: both timers must stop.
        ui.Main.LogPage.SearchText = "Queued";
        Assert.True(ui.Main.LogPage.IsSearchDebounceTimerEnabled);

        ui.Main.IsWindowVisible = false;
        Assert.False(ui.Main.LogPage.IsFlushTimerEnabled);
        Assert.False(ui.Main.LogPage.IsSearchDebounceTimerEnabled);

        // Restoring the window resumes the timer and reconciles pending search.
        ui.Main.IsWindowVisible = true;
        Assert.True(ui.Main.LogPage.IsFlushTimerEnabled);
        Assert.False(ui.Main.LogPage.IsSearchDebounceTimerEnabled);
        Assert.All(ui.Main.LogPage.Lines, l => Assert.Contains("Queued", l.Message, StringComparison.OrdinalIgnoreCase));

        // Navigating away stops the flush timer again.
        ui.ShowPage(AppPage.Sync);
        Assert.False(ui.Main.LogPage.IsFlushTimerEnabled);
    }

    [AvaloniaFact]
    public void Inactive_enqueueing_is_bounded_and_Clear_prevents_old_entries_from_reappearing()
    {
        using var log = new MemoryLog(capacity: 2000);
        log.Info("Boot", "Initial entry");

        using var vm = new LogPageViewModel(log, "/tmp/sparkie-logs");
        Assert.False(vm.IsFlushTimerEnabled);

        for (var i = 0; i < LogPageViewModel.MaxLines + 200; i++)
        {
            log.Info("Burst", $"Entry #{i}");
        }

        Assert.Equal(LogPageViewModel.MaxLines, vm.PendingIncomingCount);

        vm.SetActive(true);
        Assert.True(vm.IsFlushTimerEnabled);
        Assert.Equal(0, vm.PendingIncomingCount);
        Assert.Equal(LogPageViewModel.MaxLines, vm.BufferedCount);
        Assert.Equal(LogPageViewModel.MaxLines, vm.Lines.Count);
        Assert.Equal("Entry #200", vm.Lines[0].Message);
        Assert.Equal($"Entry #{LogPageViewModel.MaxLines + 199}", vm.Lines[^1].Message);

        // Clearing while active and returning later must not resurrect older MemoryLog entries.
        vm.ClearCommand.Execute(null);
        Assert.Empty(vm.Lines);
        Assert.Equal(0, vm.BufferedCount);

        vm.SetActive(false);
        Assert.False(vm.IsFlushTimerEnabled);

        vm.SetActive(true);
        Assert.Empty(vm.Lines);
        Assert.Equal(0, vm.BufferedCount);
    }

    [AvaloniaFact]
    public void Flush_batches_evictions_and_additions_into_at_most_two_collection_notifications()
    {
        using var log = new MemoryLog(capacity: 2000);
        using var vm = new LogPageViewModel(log, "/tmp/sparkie-logs");

        for (var i = 0; i < LogPageViewModel.MaxLines; i++)
        {
            log.Info("Fill", $"Line #{i}");
        }

        vm.Flush();
        Assert.Equal(LogPageViewModel.MaxLines, vm.Lines.Count);

        var events = new List<NotifyCollectionChangedAction>();
        vm.Lines.CollectionChanged += (_, e) => events.Add(e.Action);

        for (var i = 0; i < 300; i++)
        {
            log.Info("Burst", $"New #{i}");
        }

        vm.Flush();

        Assert.InRange(events.Count, 1, 2);
        Assert.Equal([NotifyCollectionChangedAction.Remove, NotifyCollectionChangedAction.Add], events);
        Assert.Equal(LogPageViewModel.MaxLines, vm.BufferedCount);
        Assert.Equal(LogPageViewModel.MaxLines, vm.Lines.Count);
        Assert.Equal("Line #300", vm.Lines[0].Message);
        Assert.Equal("New #299", vm.Lines[^1].Message);
    }

    [AvaloniaFact]
    public void Search_debounces_keystrokes_skips_whitespace_noops_and_AllText_flushes_synchronously()
    {
        using var log = new MemoryLog(capacity: 2000);
        for (var i = 0; i < 200; i++)
        {
            log.Info("Sync", $"Frame #{i}");
        }

        log.Warn("Capture", "DXGI session reset");

        using var vm = new LogPageViewModel(
            log,
            "/tmp/sparkie-logs",
            diagnosticsProvider: () => new LogDiagnosticSnapshot("0.3.1", "TestOS", "TestProvider", 1));

        var events = new List<NotifyCollectionChangedAction>();
        vm.Lines.CollectionChanged += (_, e) => events.Add(e.Action);

        // 10 keystrokes coalesce while debounce is active: 0 immediate notifications.
        var keystrokes = new[] { "d", "dx", "dxg", "dxgi", "dxgi ", "dxgi s", "dxgi se", "dxgi ses", "dxgi sess", "dxgi session" };
        foreach (var text in keystrokes)
        {
            vm.SearchText = text;
        }

        Assert.Empty(events);
        Assert.True(vm.IsSearchDebounceTimerEnabled);

        // Flushing pending search emits a single Reset notification.
        vm.FlushSearch();
        Assert.False(vm.IsSearchDebounceTimerEnabled);
        Assert.Single(events);
        Assert.Equal(NotifyCollectionChangedAction.Reset, events[0]);
        Assert.Single(vm.Lines);
        Assert.Equal("Capture", vm.Lines[0].Source);

        // Trailing/leading whitespace changes that keep trimmed query identical are no-ops.
        events.Clear();
        vm.SearchText = "  dxgi session   ";
        Assert.False(vm.IsSearchDebounceTimerEnabled);
        Assert.Empty(events);

        // AllText() flushes a pending search synchronously so diagnostics match SearchText.
        vm.SearchText = "Frame #42";
        Assert.True(vm.IsSearchDebounceTimerEnabled);
        Assert.Empty(events);

        var copied = vm.AllText();
        Assert.False(vm.IsSearchDebounceTimerEnabled);
        Assert.Single(events);
        Assert.Equal(NotifyCollectionChangedAction.Reset, events[0]);
        Assert.Contains("Search=\"Frame #42\", Visible=1/201", copied);
        Assert.Contains("Frame #42", copied);
        Assert.DoesNotContain("DXGI session reset", copied);
    }

    [AvaloniaFact]
    public void Immediate_search_mode_and_filter_resets_cancel_pending_debounce()
    {
        using var log = new MemoryLog();
        log.Info("App", "Started");
        log.Error("Capture", "DXGI error");

        using var immediateVm = new LogPageViewModel(log, "/tmp/sparkie-logs", searchDebounce: TimeSpan.Zero);
        immediateVm.SearchText = "dxgi";
        Assert.False(immediateVm.IsSearchDebounceTimerEnabled);
        Assert.Single(immediateVm.Lines);
        Assert.Equal("Capture", immediateVm.Lines[0].Source);

        using var debouncedVm = new LogPageViewModel(log, "/tmp/sparkie-logs");
        debouncedVm.SearchText = "dxgi";
        Assert.True(debouncedVm.IsSearchDebounceTimerEnabled);

        // Changing severity filter cancels pending debounce and applies both filters immediately.
        debouncedVm.SelectedSeverityFilter = debouncedVm.SeverityFilters.Single(f => f.Value == LogSeverityFilter.ErrorsOnly);
        Assert.False(debouncedVm.IsSearchDebounceTimerEnabled);
        Assert.Single(debouncedVm.Lines);

        // ResetFilters cancels pending search even if SearchText was cleared during debounce.
        debouncedVm.SearchText = string.Empty;
        Assert.True(debouncedVm.IsSearchDebounceTimerEnabled);
        debouncedVm.ResetFiltersCommand.Execute(null);
        Assert.False(debouncedVm.IsSearchDebounceTimerEnabled);
        Assert.Equal(2, debouncedVm.Lines.Count);

        // Dispose stops pending search debounce timer.
        debouncedVm.SearchText = "Started";
        Assert.True(debouncedVm.IsSearchDebounceTimerEnabled);
        debouncedVm.Dispose();
        Assert.False(debouncedVm.IsSearchDebounceTimerEnabled);
    }
}
