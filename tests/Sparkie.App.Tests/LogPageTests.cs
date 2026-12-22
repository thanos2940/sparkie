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

        using var vm = new LogPageViewModel(log, "/tmp/sparkie-logs", searchDebounce: TimeSpan.Zero);
        Assert.Equal(LogSeverityFilter.InfoAndAbove, vm.SelectedSeverityFilter.Value);
        Assert.Equal("All (include debug)", vm.SeverityFilters.Single(f => f.Value == LogSeverityFilter.All).Label);
        Assert.Equal(3, vm.BufferedCount);
        Assert.Equal(3, vm.Lines.Count);
        Assert.Equal("3 entries", vm.EntryCountSummary);

        // Case-insensitive search on Source and Message
        vm.SearchText = "dxgi";
        Assert.Single(vm.Lines);
        Assert.Equal("Capture", vm.Lines[0].Source);
        Assert.Equal(3, vm.BufferedCount);
        Assert.Equal("Showing 1 of 3 buffered", vm.EntryCountSummary);

        vm.SearchText = "lan";
        Assert.Single(vm.Lines);
        Assert.Equal("LAN", vm.Lines[0].Source);

        // Newly flushed entries follow active filter while all entries stay buffered
        log.Info("App", "Unrelated heartbeat");
        log.Error("LAN", "Socket closed unexpectedly");
        vm.Flush();

        Assert.Equal(5, vm.BufferedCount);
        Assert.Equal(2, vm.Lines.Count);
        Assert.Equal("Showing 2 of 5 buffered", vm.EntryCountSummary);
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
        Assert.Equal("5 entries", vm.EntryCountSummary);

        // Reset restores all buffered entries
        vm.ResetFiltersCommand.Execute(null);
        Assert.Equal(5, vm.Lines.Count);
    }

    [AvaloniaFact]
    public void Severity_dropdown_unifies_debug_capture_and_filtering()
    {
        using var log = new MemoryLog();
        log.Info("App", "Started");

        using var vm = new LogPageViewModel(log, "/tmp/sparkie-logs", searchDebounce: TimeSpan.Zero);
        Assert.Equal(LogSeverityFilter.InfoAndAbove, vm.SelectedSeverityFilter.Value);
        Assert.False(vm.ShowDebug);
        Assert.Equal(LogLevel.Info, log.MinimumLevel);

        // Debug writes are ignored while Info and above is selected
        log.Debug("BLE", "Ignored debug line");
        vm.Flush();
        Assert.Equal(1, vm.BufferedCount);
        Assert.Single(vm.Lines);

        // Switching dropdown to All (include debug) enables debug capture and shows debug rows
        vm.SelectedSeverityFilter = vm.SeverityFilters.Single(f => f.Value == LogSeverityFilter.All);
        Assert.True(vm.ShowDebug);
        Assert.Equal(LogLevel.Debug, log.MinimumLevel);

        log.Debug("BLE", "Captured debug line");
        vm.Flush();
        Assert.Equal(2, vm.BufferedCount);
        Assert.Equal(2, vm.Lines.Count);
        Assert.Equal("2 entries", vm.EntryCountSummary);

        // Switching back to Info and above hides buffered debug rows and blocks new debug entries
        vm.SelectedSeverityFilter = vm.SeverityFilters.Single(f => f.Value == LogSeverityFilter.InfoAndAbove);
        Assert.False(vm.ShowDebug);
        Assert.Equal(LogLevel.Info, log.MinimumLevel);
        Assert.Single(vm.Lines);
        Assert.Equal(LogLevel.Info, vm.Lines[0].Severity);
        Assert.Equal("Showing 1 of 2 buffered", vm.EntryCountSummary);

        log.Debug("BLE", "Blocked again");
        vm.Flush();
        Assert.Equal(2, vm.BufferedCount);
        Assert.Single(vm.Lines);
    }

    [AvaloniaFact]
    public void Unchecking_ShowDebug_immediately_hides_existing_debug_entries_and_blocks_new_ones()
    {
        using var log = new MemoryLog { MinimumLevel = LogLevel.Debug };
        log.Debug("BLE", "GATT notification received");
        log.Info("App", "Ready");

        using var vm = new LogPageViewModel(log, "/tmp/sparkie-logs", searchDebounce: TimeSpan.Zero);
        Assert.True(vm.ShowDebug);
        Assert.Equal(LogSeverityFilter.All, vm.SelectedSeverityFilter.Value);
        Assert.Equal(2, vm.Lines.Count);

        // Turning off ShowDebug switches back to Info and above, hiding buffered debug rows
        vm.ShowDebug = false;
        Assert.Equal(LogLevel.Info, log.MinimumLevel);
        Assert.Equal(LogSeverityFilter.InfoAndAbove, vm.SelectedSeverityFilter.Value);
        Assert.Single(vm.Lines);
        Assert.Equal(LogLevel.Info, vm.Lines[0].Severity);
        Assert.Equal(2, vm.BufferedCount);

        // New debug writes are blocked by MemoryLog.MinimumLevel
        log.Debug("BLE", "Should not be recorded");
        vm.Flush();
        Assert.Equal(2, vm.BufferedCount);
        Assert.Single(vm.Lines);

        // Re-enabling ShowDebug switches to All (include debug) and resumes capturing
        vm.ShowDebug = true;
        Assert.Equal(LogLevel.Debug, log.MinimumLevel);
        Assert.Equal(LogSeverityFilter.All, vm.SelectedSeverityFilter.Value);
        Assert.Equal(2, vm.Lines.Count);

        log.Debug("BLE", "Captured after re-enable");
        vm.Flush();
        Assert.Equal(3, vm.BufferedCount);
        Assert.Equal(3, vm.Lines.Count);
    }

    [AvaloniaFact]
    public void ResetFilters_reveals_buffered_debug_only_rows()
    {
        using var log = new MemoryLog { MinimumLevel = LogLevel.Debug };
        log.Debug("BLE", "Only debug row in buffer");
        log.MinimumLevel = LogLevel.Info;

        using var vm = new LogPageViewModel(log, "/tmp/sparkie-logs", searchDebounce: TimeSpan.Zero);
        Assert.False(vm.ShowDebug);
        Assert.Empty(vm.Lines);
        Assert.True(vm.IsZeroFilterMatches);

        // ResetFilters reveals the buffered debug row by switching to All (include debug)
        vm.ResetFiltersCommand.Execute(null);
        Assert.Single(vm.Lines);
        Assert.Equal(LogLevel.Debug, vm.Lines[0].Severity);
        Assert.Equal(LogSeverityFilter.All, vm.SelectedSeverityFilter.Value);
        Assert.True(vm.ShowDebug);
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
        using var vm = new LogPageViewModel(log, "/tmp/sparkie-logs", searchDebounce: TimeSpan.Zero);

        // Initially empty
        Assert.True(vm.IsEmptyLog);
        Assert.False(vm.IsZeroFilterMatches);
        Assert.False(vm.HasVisibleLines);
        Assert.False(vm.HasBufferedLines);
        Assert.False(vm.ClearCommand.CanExecute(null));
        Assert.Equal(string.Empty, vm.EntryCountSummary);
        Assert.Equal(string.Empty, vm.AllText());

        // Add entry
        log.Info("App", "Started");
        vm.Flush();
        Assert.False(vm.IsEmptyLog);
        Assert.False(vm.IsZeroFilterMatches);
        Assert.True(vm.HasVisibleLines);
        Assert.True(vm.HasBufferedLines);
        Assert.True(vm.ClearCommand.CanExecute(null));
        Assert.Equal("1 entry", vm.EntryCountSummary);

        // Filter to zero matches: Clear stays enabled for buffered rows and prompts before clearing hidden rows
        vm.SearchText = "does-not-exist";
        Assert.False(vm.IsEmptyLog);
        Assert.True(vm.IsZeroFilterMatches);
        Assert.False(vm.HasVisibleLines);
        Assert.True(vm.HasBufferedLines);
        Assert.True(vm.ClearCommand.CanExecute(null));
        Assert.Equal("Clear all", vm.ClearButtonLabel);
        Assert.Equal("Showing 0 of 1 buffered", vm.EntryCountSummary);
        Assert.Equal(string.Empty, vm.AllText());

        // Invoking Clear while filtered requests inline confirmation instead of deleting hidden entries immediately
        vm.ClearCommand.Execute(null);
        Assert.True(vm.IsConfirmingClear);
        Assert.Contains("1 buffered log entry", vm.ClearConfirmMessage);
        Assert.Equal(1, vm.BufferedCount);

        // New entries arriving while confirmation is open update the message
        log.Warn("LAN", "Second buffered entry");
        vm.Flush();
        Assert.True(vm.IsConfirmingClear);
        Assert.Contains("2 buffered log entries", vm.ClearConfirmMessage);

        // Cancel dismisses confirmation without deleting entries
        vm.CancelClearCommand.Execute(null);
        Assert.False(vm.IsConfirmingClear);
        Assert.Equal(2, vm.BufferedCount);

        // Filter changes also dismiss an open confirmation
        vm.ClearCommand.Execute(null);
        Assert.True(vm.IsConfirmingClear);
        vm.ResetFiltersCommand.Execute(null);
        Assert.False(vm.IsConfirmingClear);
        Assert.False(vm.IsZeroFilterMatches);
        Assert.True(vm.HasVisibleLines);
        Assert.Equal("Clear", vm.ClearButtonLabel);
        Assert.Equal(2, vm.Lines.Count);
        Assert.Equal("2 entries", vm.EntryCountSummary);

        // Clear when unfiltered deletes immediately without confirmation
        vm.ClearCommand.Execute(null);
        Assert.False(vm.IsConfirmingClear);
        Assert.True(vm.IsEmptyLog);
        Assert.False(vm.IsZeroFilterMatches);
        Assert.False(vm.HasVisibleLines);
        Assert.False(vm.HasBufferedLines);
        Assert.False(vm.ClearCommand.CanExecute(null));
        Assert.Equal(string.Empty, vm.EntryCountSummary);
    }

    [AvaloniaFact]
    public async Task Search_is_debounced_clears_immediately_and_cancels_pending_timer_on_clear_or_reset()
    {
        using var log = new MemoryLog();
        log.Info("App", "Sparkie started");
        log.Warn("LAN", "Device timed out");
        log.Error("Capture", "DXGI session lost");

        using var vm = new LogPageViewModel(log, "/tmp/sparkie-logs", searchDebounce: TimeSpan.FromMilliseconds(40));
        Assert.Equal(3, vm.Lines.Count);
        Assert.False(vm.HasSearchText);

        // Non-empty search is debounced rather than rebuilding synchronously
        vm.SearchText = "dxgi";
        Assert.True(vm.HasSearchText);
        Assert.Equal(3, vm.Lines.Count);

        // Rapid updates coalesce into the latest query once the debounce interval elapses
        vm.SearchText = "lan";
        Assert.Equal(3, vm.Lines.Count);

        await Task.Delay(120, TestContext.Current.CancellationToken);
        UiHarness.Pump();
        Assert.Single(vm.Lines);
        Assert.Equal("LAN", vm.Lines[0].Source);
        Assert.Equal("Showing 1 of 3 buffered", vm.EntryCountSummary);

        // Clearing search via ClearSearchCommand rebuilds immediately without waiting for debounce
        vm.ClearSearchCommand.Execute(null);
        Assert.False(vm.HasSearchText);
        Assert.Equal(string.Empty, vm.SearchText);
        Assert.Equal(3, vm.Lines.Count);

        // ResetFilters cancels any pending search timer so stale queries do not apply later
        vm.SearchText = "nonexistent";
        Assert.Equal(3, vm.Lines.Count);
        vm.ResetFiltersCommand.Execute(null);
        Assert.Equal(string.Empty, vm.SearchText);
        Assert.False(vm.HasSearchText);

        await Task.Delay(120, TestContext.Current.CancellationToken);
        UiHarness.Pump();
        Assert.Equal(3, vm.Lines.Count);

        // ClearCommand cancels any pending search timer and wipes the buffer cleanly
        vm.SearchText = "dxgi";
        vm.ClearCommand.Execute(null);
        Assert.True(vm.IsEmptyLog);

        await Task.Delay(120, TestContext.Current.CancellationToken);
        UiHarness.Pump();
        Assert.True(vm.IsEmptyLog);
        Assert.Empty(vm.Lines);
    }

    [AvaloniaFact]
    public void ConfirmClear_drains_incoming_and_deletes_hidden_buffered_entries()
    {
        using var log = new MemoryLog();
        log.Info("App", "Visible info");
        log.Warn("LAN", "Hidden warning");

        using var vm = new LogPageViewModel(log, "/tmp/sparkie-logs", searchDebounce: TimeSpan.Zero);
        vm.SearchText = "Visible";
        Assert.Single(vm.Lines);
        Assert.Equal(2, vm.BufferedCount);
        Assert.Equal("Clear all", vm.ClearButtonLabel);

        vm.ClearCommand.Execute(null);
        Assert.True(vm.IsConfirmingClear);
        Assert.Contains("2 buffered log entries", vm.ClearConfirmMessage);
        Assert.Contains("1 entry hidden", vm.ClearConfirmMessage);

        // Enqueue an un-flushed entry before confirming
        log.Error("Capture", "Pending incoming error");
        vm.ConfirmClearCommand.Execute(null);

        Assert.False(vm.IsConfirmingClear);
        Assert.True(vm.IsEmptyLog);
        Assert.Equal(0, vm.BufferedCount);
        Assert.Empty(vm.Lines);

        // Flush should see nothing left in _incoming
        vm.Flush();
        Assert.Equal(0, vm.BufferedCount);
        Assert.Empty(vm.Lines);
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
            diagnosticsProvider: () => new LogDiagnosticSnapshot("0.3.1", "TestOS 10.0", "WindowsCaptureProvider (Auto)", 3),
            searchDebounce: TimeSpan.Zero);

        vm.SelectedSeverityFilter = vm.SeverityFilters.Single(f => f.Value == LogSeverityFilter.WarningsAndErrors);
        vm.SearchText = "DXGI";

        var copied = vm.AllText();
        Assert.StartsWith("Sparkie diagnostics", copied);
        Assert.Contains("Version: 0.3.1", copied);
        Assert.Contains("OS: TestOS 10.0", copied);
        Assert.Contains("Capture: WindowsCaptureProvider (Auto)", copied);
        Assert.Contains("Devices: 3", copied);
        Assert.Contains("Filter: Severity=Warnings and errors, CaptureDebug=Off, Search=\"DXGI\", Visible=1/2", copied);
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
        var clearSearchButton = logPage.FindControl<Button>("ClearSearchButton")!;
        var entryCountText = logPage.FindControl<TextBlock>("EntryCountText")!;
        var clearConfirmBanner = logPage.FindControl<Border>("ClearConfirmBanner")!;
        var clearConfirmText = logPage.FindControl<TextBlock>("ClearConfirmText")!;
        var emptyState = logPage.FindControl<StackPanel>("EmptyLogState")!;
        var zeroMatchState = logPage.FindControl<StackPanel>("ZeroMatchesState")!;

        Assert.Null(logPage.FindControl<CheckBox>("ShowDetailsCheckBox"));
        Assert.Equal("Clear all buffered log entries", ToolTip.GetTip(clearButton));
        Assert.False(clearSearchButton.IsVisible);
        Assert.False(clearConfirmBanner.IsVisible);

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
        Assert.True(entryCountText.IsVisible);
        Assert.Contains("entries", entryCountText.Text);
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

        // Zero-match filter state (debounced search): Copy is disabled, Clear all stays enabled and opens inline confirmation
        ui.Main.LogPage.SearchText = "nonexistent-filter-query";
        UiHarness.Pump();
        Assert.True(clearSearchButton.IsVisible);

        await Task.Delay(220, TestContext.Current.CancellationToken);
        UiHarness.Pump();
        Assert.True(zeroMatchState.IsVisible);
        Assert.False(emptyState.IsVisible);
        Assert.False(copyButton.IsEnabled);
        Assert.True(clearButton.IsEnabled);
        Assert.Equal("Clear all", clearButton.Content);
        Assert.True(entryCountText.IsVisible);
        Assert.StartsWith("Showing 0 of ", entryCountText.Text);
        ui.Screenshot("log-zero-matches");

        ui.Main.LogPage.ClearCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(clearConfirmBanner.IsVisible);
        Assert.Contains("buffered log entries", clearConfirmText.Text);
        ui.Screenshot("log-clear-confirm");

        ui.Main.LogPage.CancelClearCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(clearConfirmBanner.IsVisible);

        // Inline search clear button restores entries immediately
        clearSearchButton.Command!.Execute(clearSearchButton.CommandParameter);
        UiHarness.Pump();
        Assert.False(clearSearchButton.IsVisible);
        Assert.False(zeroMatchState.IsVisible);
        Assert.True(copyButton.IsEnabled);

        // Filtered-with-matches state shows visible vs buffered count
        ui.Main.LogPage.SelectedSeverityFilter = ui.Main.LogPage.SeverityFilters.Single(f => f.Value == LogSeverityFilter.WarningsAndErrors);
        UiHarness.Pump();
        Assert.StartsWith("Showing ", entryCountText.Text);
        Assert.Contains("buffered", entryCountText.Text);

        // Reset filters brings entries back
        ui.Main.LogPage.ResetFiltersCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(zeroMatchState.IsVisible);
        Assert.True(copyButton.IsEnabled);
        Assert.Equal("Clear", clearButton.Content);

        // Narrow window layout check (1000 px minimum width)
        ui.Window.Width = 1000;
        UiHarness.Pump();
        ui.Screenshot("log-narrow");
        ui.Window.Width = 1280;
        UiHarness.Pump();

        // Clearing log shows empty state, disables Copy/Clear, hides entry count, and invoking Copy does not flash "Copied"
        ui.Main.LogPage.ClearCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(emptyState.IsVisible);
        Assert.False(entryCountText.IsVisible);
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
}
