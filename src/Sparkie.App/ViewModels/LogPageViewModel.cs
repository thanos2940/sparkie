using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sparkie.App.Services;
using Sparkie.Core.Logging;

namespace Sparkie.App.ViewModels;

public enum LogSeverityFilter
{
    All,
    InfoAndAbove,
    WarningsAndErrors,
    ErrorsOnly,
}

public sealed record LogDiagnosticSnapshot(
    string Version,
    string OsDescription,
    string CaptureProvider,
    int DeviceCount);

public sealed record LogLine(string Time, string Level, string Source, string Message, LogLevel Severity)
{
    public bool IsWarning => Severity == LogLevel.Warning;

    public bool IsError => Severity == LogLevel.Error;

    public static LogLine From(LogEntry entry) => new(
        entry.Time.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
        entry.Level switch { LogLevel.Warning => "WARN", LogLevel.Error => "ERROR", LogLevel.Debug => "DEBUG", _ => "INFO" },
        entry.Source,
        entry.Message,
        entry.Level);

    public override string ToString() => $"{Time} {Level,-5} [{Source}] {Message}";
}

/// <summary>Recent log messages; entries arrive from any thread and are added in batches.</summary>
public sealed partial class LogPageViewModel : ObservableObject, IDisposable
{
    internal const int MaxLines = 1500;
    internal static readonly TimeSpan DefaultSearchDebounce = TimeSpan.FromMilliseconds(150);

    private static readonly IReadOnlyList<Choice<LogSeverityFilter>> DefaultSeverityFilters =
    [
        new(LogSeverityFilter.All, "All (include debug)"),
        new(LogSeverityFilter.InfoAndAbove, "Info and above"),
        new(LogSeverityFilter.WarningsAndErrors, "Warnings and errors"),
        new(LogSeverityFilter.ErrorsOnly, "Errors only"),
    ];

    private readonly MemoryLog _log;
    private readonly ConcurrentQueue<LogEntry> _incoming = new();
    private readonly List<LogLine> _buffer = [];
    private readonly DispatcherTimer _flush;
    private readonly DispatcherTimer? _searchDebounceTimer;
    private readonly string _logFolder;
    private readonly Func<LogDiagnosticSnapshot> _diagnosticsProvider;
    private readonly Func<string, ShellLaunchResult> _openFolder;
    private string _searchText = string.Empty;
    private string _appliedSearchText = string.Empty;
    private Choice<LogSeverityFilter> _selectedSeverityFilter;
    private bool _isConfirmingClear;
    private bool _disposed;

    public LogPageViewModel(
        MemoryLog log,
        string? logFolder = null,
        Func<LogDiagnosticSnapshot>? diagnosticsProvider = null,
        Func<string, ShellLaunchResult>? openFolder = null,
        TimeSpan? searchDebounce = null)
    {
        _log = log;
        _selectedSeverityFilter = log.MinimumLevel == LogLevel.Debug
            ? DefaultSeverityFilters[0]
            : DefaultSeverityFilters[1];
        _logFolder = !string.IsNullOrWhiteSpace(logFolder)
            ? logFolder
            : Path.GetDirectoryName(Sparkie.Core.Config.ConfigStore.DefaultPath) ?? string.Empty;
        _diagnosticsProvider = diagnosticsProvider ?? CreateDefaultDiagnostics;
        _openFolder = openFolder ?? ShellLauncher.Open;
        FollowLatest = true;

        var debounceInterval = searchDebounce ?? DefaultSearchDebounce;
        if (debounceInterval > TimeSpan.Zero)
        {
            _searchDebounceTimer = new DispatcherTimer { Interval = debounceInterval };
            _searchDebounceTimer.Tick += OnSearchDebounceTick;
        }

        foreach (var entry in log.Snapshot().TakeLast(MaxLines))
        {
            _buffer.Add(LogLine.From(entry));
        }

        RebuildVisibleLines(notifyScroll: false);

        _flush = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _flush.Tick += OnFlushTick;
        _flush.Start();
        log.EntryAdded += _incoming.Enqueue;
    }

    internal event Action? ScrollToLatestRequested;

    public ObservableCollection<LogLine> Lines { get; } = [];

    public IReadOnlyList<Choice<LogSeverityFilter>> SeverityFilters { get; } = DefaultSeverityFilters;

    public Choice<LogSeverityFilter> SelectedSeverityFilter
    {
        get => _selectedSeverityFilter;
        set
        {
            var next = value ?? DefaultSeverityFilters[1];
            if (SetProperty(ref _selectedSeverityFilter, next))
            {
                SyncMinimumLevelWithSeverity();
                StopSearchDebounce();
                _appliedSearchText = _searchText;
                RebuildVisibleLines(notifyScroll: FollowLatest);
            }
        }
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            var next = value ?? string.Empty;
            if (!SetProperty(ref _searchText, next))
            {
                return;
            }

            OnPropertyChanged(nameof(HasSearchText));
            if (next.Length == 0 || _searchDebounceTimer is null)
            {
                StopSearchDebounce();
                _appliedSearchText = next;
                RebuildVisibleLines(notifyScroll: FollowLatest);
                return;
            }

            _searchDebounceTimer.Stop();
            _searchDebounceTimer.Start();
        }
    }

    public bool HasSearchText => !string.IsNullOrEmpty(_searchText);

    public bool ShowDebug
    {
        get => _log.MinimumLevel == LogLevel.Debug;
        set
        {
            if (value)
            {
                SelectedSeverityFilter = DefaultSeverityFilters[0];
                return;
            }

            if (_selectedSeverityFilter.Value == LogSeverityFilter.All)
            {
                SelectedSeverityFilter = DefaultSeverityFilters[1];
                return;
            }

            if (_log.MinimumLevel == LogLevel.Debug)
            {
                _log.MinimumLevel = LogLevel.Info;
                OnPropertyChanged();
                RebuildVisibleLines(notifyScroll: FollowLatest);
            }
        }
    }

    [ObservableProperty]
    public partial bool FollowLatest { get; set; }

    partial void OnFollowLatestChanged(bool value)
    {
        if (value && Lines.Count > 0)
        {
            ScrollToLatestRequested?.Invoke();
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedLine))]
    public partial LogLine? SelectedLine { get; set; }

    public bool HasSelectedLine => SelectedLine is not null;

    public bool HasVisibleLines => Lines.Count > 0;

    public bool HasBufferedLines => _buffer.Count > 0;

    public bool HasHiddenBufferedLines => _buffer.Count > Lines.Count;

    public string ClearButtonLabel => HasHiddenBufferedLines ? "Clear all" : "Clear";

    public bool IsConfirmingClear
    {
        get => _isConfirmingClear;
        private set
        {
            if (SetProperty(ref _isConfirmingClear, value))
            {
                OnPropertyChanged(nameof(ClearConfirmMessage));
            }
        }
    }

    public string ClearConfirmMessage
    {
        get
        {
            var hiddenCount = _buffer.Count - Lines.Count;
            if (hiddenCount <= 0)
            {
                return string.Empty;
            }

            if (Lines.Count == 0)
            {
                return _buffer.Count == 1
                    ? "Clear the 1 buffered log entry? It is currently hidden by the active filter."
                    : $"Clear all {_buffer.Count} buffered log entries? They are currently hidden by the active filter.";
            }

            var hiddenLabel = hiddenCount == 1 ? "1 entry" : $"{hiddenCount} entries";
            return $"Clear all {_buffer.Count} buffered log entries? This includes {hiddenLabel} hidden by the active filter.";
        }
    }

    public bool IsEmptyLog => _buffer.Count == 0;

    public bool IsZeroFilterMatches => _buffer.Count > 0 && Lines.Count == 0;

    public int BufferedCount => _buffer.Count;

    public string EntryCountSummary => _buffer.Count == 0
        ? string.Empty
        : Lines.Count == _buffer.Count
            ? _buffer.Count == 1
                ? "1 entry"
                : string.Create(CultureInfo.InvariantCulture, $"{_buffer.Count} entries")
            : string.Create(CultureInfo.InvariantCulture, $"Showing {Lines.Count} of {_buffer.Count} buffered");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFolderError))]
    public partial string? FolderError { get; private set; }

    public bool HasFolderError => !string.IsNullOrWhiteSpace(FolderError);

    public string LogFolder => _logFolder;

    public string AllText()
    {
        if (Lines.Count == 0)
        {
            return string.Empty;
        }

        var diagnostics = _diagnosticsProvider();
        var searchState = string.IsNullOrWhiteSpace(_appliedSearchText) ? "(none)" : $"\"{_appliedSearchText.Trim()}\"";
        var captureDebugState = ShowDebug ? "On" : "Off";

        var sb = new StringBuilder();
        sb.AppendLine("Sparkie diagnostics");
        sb.Append("Version: ").AppendLine(diagnostics.Version);
        sb.Append("OS: ").AppendLine(diagnostics.OsDescription);
        sb.Append("Capture: ").AppendLine(diagnostics.CaptureProvider);
        sb.Append("Devices: ").AppendLine(diagnostics.DeviceCount.ToString(System.Globalization.CultureInfo.InvariantCulture));
        sb.Append("Filter: Severity=").Append(SelectedSeverityFilter.Label)
          .Append(", CaptureDebug=").Append(captureDebugState)
          .Append(", Search=").Append(searchState)
          .Append(", Visible=").Append(Lines.Count).Append('/').Append(_buffer.Count)
          .AppendLine();
        sb.AppendLine("---");

        for (var i = 0; i < Lines.Count; i++)
        {
            if (i > 0)
            {
                sb.AppendLine();
            }

            sb.Append(Lines[i]);
        }

        return sb.ToString();
    }

    [RelayCommand(CanExecute = nameof(HasBufferedLines))]
    private void Clear()
    {
        if (_buffer.Count == 0)
        {
            return;
        }

        if (HasHiddenBufferedLines)
        {
            IsConfirmingClear = true;
            return;
        }

        ExecuteClear();
    }

    [RelayCommand]
    private void ConfirmClear() => ExecuteClear();

    [RelayCommand]
    private void CancelClear() => IsConfirmingClear = false;

    private void ExecuteClear()
    {
        StopSearchDebounce();
        _appliedSearchText = _searchText;
        while (_incoming.TryDequeue(out _))
        {
        }

        _buffer.Clear();
        Lines.Clear();
        SelectedLine = null;
        IsConfirmingClear = false;
        NotifyListStateChanged();
    }

    [RelayCommand]
    private void ClearSearch() => SearchText = string.Empty;

    [RelayCommand]
    private void ResetFilters()
    {
        StopSearchDebounce();

        var changed = false;
        if (!string.IsNullOrEmpty(_searchText) || !string.IsNullOrEmpty(_appliedSearchText))
        {
            _searchText = string.Empty;
            _appliedSearchText = string.Empty;
            OnPropertyChanged(nameof(SearchText));
            OnPropertyChanged(nameof(HasSearchText));
            changed = true;
        }

        if (_selectedSeverityFilter.Value != LogSeverityFilter.InfoAndAbove)
        {
            _selectedSeverityFilter = DefaultSeverityFilters[1];
            OnPropertyChanged(nameof(SelectedSeverityFilter));
            SyncMinimumLevelWithSeverity();
            changed = true;
        }

        if (changed)
        {
            RebuildVisibleLines(notifyScroll: FollowLatest);
        }
        IsConfirmingClear = false;

        if (_buffer.Count > 0 && Lines.Count == 0 && _selectedSeverityFilter.Value != LogSeverityFilter.All)
        {
            SelectedSeverityFilter = DefaultSeverityFilters[0];
        }
    }

    [RelayCommand]
    private void OpenFolder()
    {
        var result = _openFolder(LogFolder);
        if (result.Succeeded)
        {
            FolderError = null;
            return;
        }

        var reason = string.IsNullOrWhiteSpace(result.ErrorMessage) ? "Unknown error" : result.ErrorMessage;
        FolderError = $"Couldn't open log folder ({LogFolder}): {reason}";
        _log.Warn("Log", FolderError);
    }

    [RelayCommand]
    private void DismissFolderError() => FolderError = null;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _flush.Stop();
        _flush.Tick -= OnFlushTick;
        if (_searchDebounceTimer is not null)
        {
            _searchDebounceTimer.Stop();
            _searchDebounceTimer.Tick -= OnSearchDebounceTick;
        }

        _log.EntryAdded -= _incoming.Enqueue;
    }

    private void OnFlushTick(object? sender, EventArgs e) => Flush();

    private void OnSearchDebounceTick(object? sender, EventArgs e)
    {
        StopSearchDebounce();
        _appliedSearchText = _searchText;
        RebuildVisibleLines(notifyScroll: FollowLatest);
    }

    private void StopSearchDebounce() => _searchDebounceTimer?.Stop();

    private void SyncMinimumLevelWithSeverity()
    {
        var target = _selectedSeverityFilter.Value == LogSeverityFilter.All
            ? LogLevel.Debug
            : LogLevel.Info;
        if (_log.MinimumLevel == target)
        {
            return;
        }

        _log.MinimumLevel = target;
        OnPropertyChanged(nameof(ShowDebug));
    }

    internal void Flush()
    {
        var bufferAdded = false;
        var visibleAdded = false;
        var visibleRemoved = false;

        while (_incoming.TryDequeue(out var entry))
        {
            var line = LogLine.From(entry);
            _buffer.Add(line);
            bufferAdded = true;
            if (MatchesFilter(line))
            {
                Lines.Add(line);
                visibleAdded = true;
            }
        }

        while (bufferAdded && _buffer.Count > MaxLines)
        {
            var removed = _buffer[0];
            _buffer.RemoveAt(0);
            if (Lines.Count > 0 && ReferenceEquals(Lines[0], removed))
            {
                Lines.RemoveAt(0);
                visibleRemoved = true;
            }
        }

        if (bufferAdded || visibleAdded || visibleRemoved)
        {
            NotifyListStateChanged();
        }

        if (visibleAdded && FollowLatest)
        {
            ScrollToLatestRequested?.Invoke();
        }
    }

    private bool MatchesFilter(LogLine line)
    {
        var severityMatches = _selectedSeverityFilter.Value switch
        {
            LogSeverityFilter.InfoAndAbove => line.Severity >= LogLevel.Info,
            LogSeverityFilter.WarningsAndErrors => line.Severity >= LogLevel.Warning,
            LogSeverityFilter.ErrorsOnly => line.Severity >= LogLevel.Error,
            _ => true,
        };
        if (!severityMatches)
        {
            return false;
        }

        var query = _appliedSearchText.Trim();
        if (query.Length == 0)
        {
            return true;
        }

        return line.Source.Contains(query, StringComparison.OrdinalIgnoreCase)
            || line.Message.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private void RebuildVisibleLines(bool notifyScroll)
    {
        IsConfirmingClear = false;
        Lines.Clear();
        foreach (var line in _buffer)
        {
            if (MatchesFilter(line))
            {
                Lines.Add(line);
            }
        }

        if (SelectedLine is not null && !Lines.Contains(SelectedLine))
        {
            SelectedLine = null;
        }

        NotifyListStateChanged();

        if (notifyScroll && Lines.Count > 0)
        {
            ScrollToLatestRequested?.Invoke();
        }
    }

    private void NotifyListStateChanged()
    {
        if (_isConfirmingClear && !HasHiddenBufferedLines)
        {
            IsConfirmingClear = false;
        }

        OnPropertyChanged(nameof(HasVisibleLines));
        OnPropertyChanged(nameof(HasBufferedLines));
        OnPropertyChanged(nameof(HasHiddenBufferedLines));
        OnPropertyChanged(nameof(ClearButtonLabel));
        OnPropertyChanged(nameof(ClearConfirmMessage));
        OnPropertyChanged(nameof(IsEmptyLog));
        OnPropertyChanged(nameof(IsZeroFilterMatches));
        OnPropertyChanged(nameof(BufferedCount));
        OnPropertyChanged(nameof(EntryCountSummary));
        ClearCommand.NotifyCanExecuteChanged();
    }

    private static LogDiagnosticSnapshot CreateDefaultDiagnostics() => new(
        typeof(LogPageViewModel).Assembly.GetName().Version?.ToString(3) ?? "unknown",
        RuntimeInformation.OSDescription,
        "Unknown",
        0);
}
