using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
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
        new(LogSeverityFilter.All, "All"),
        new(LogSeverityFilter.InfoAndAbove, "Info and above"),
        new(LogSeverityFilter.WarningsAndErrors, "Warnings and errors"),
        new(LogSeverityFilter.ErrorsOnly, "Errors only"),
    ];

    private readonly MemoryLog _log;
    private readonly ConcurrentQueue<LogEntry> _incoming = new();
    private readonly Queue<LogLine> _buffer = new(MaxLines);
    private readonly LogLineCollection _lines = [];
    private readonly DispatcherTimer _flush;
    private readonly DispatcherTimer _searchDebounce;
    private readonly TimeSpan _searchDebounceInterval;
    private readonly string _logFolder;
    private readonly Func<LogDiagnosticSnapshot> _diagnosticsProvider;
    private readonly Func<string, ShellLaunchResult> _openFolder;
    private string _searchText = string.Empty;
    private string _trimmedSearch = string.Empty;
    private bool _searchPending;
    private Choice<LogSeverityFilter> _selectedSeverityFilter = DefaultSeverityFilters[0];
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
        _logFolder = !string.IsNullOrWhiteSpace(logFolder)
            ? logFolder
            : Path.GetDirectoryName(Sparkie.Core.Config.ConfigStore.DefaultPath) ?? string.Empty;
        _diagnosticsProvider = diagnosticsProvider ?? CreateDefaultDiagnostics;
        _openFolder = openFolder ?? ShellLauncher.Open;
        _searchDebounceInterval = searchDebounce ?? DefaultSearchDebounce;
        FollowLatest = true;

        foreach (var entry in log.Snapshot().TakeLast(MaxLines))
        {
            _buffer.Enqueue(LogLine.From(entry));
        }

        RebuildVisibleLines(notifyScroll: false);

        _flush = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _flush.Tick += OnFlushTick;

        _searchDebounce = new DispatcherTimer
        {
            Interval = _searchDebounceInterval > TimeSpan.Zero ? _searchDebounceInterval : DefaultSearchDebounce,
        };
        _searchDebounce.Tick += OnSearchDebounceTick;

        log.EntryAdded += OnLogEntryAdded;
    }

    internal event Action? ScrollToLatestRequested;

    public ObservableCollection<LogLine> Lines => _lines;

    internal bool IsFlushTimerEnabled => _flush.IsEnabled;

    internal bool IsSearchDebounceTimerEnabled => _searchDebounce.IsEnabled;

    internal int PendingIncomingCount => _incoming.Count;

    public IReadOnlyList<Choice<LogSeverityFilter>> SeverityFilters { get; } = DefaultSeverityFilters;

    public Choice<LogSeverityFilter> SelectedSeverityFilter
    {
        get => _selectedSeverityFilter;
        set
        {
            var next = value ?? DefaultSeverityFilters[0];
            if (SetProperty(ref _selectedSeverityFilter, next))
            {
                CancelPendingSearch();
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

            var nextTrimmed = next.Trim();
            if (string.Equals(_trimmedSearch, nextTrimmed, StringComparison.Ordinal))
            {
                return;
            }

            _trimmedSearch = nextTrimmed;
            if (_disposed)
            {
                return;
            }

            if (_searchDebounceInterval <= TimeSpan.Zero)
            {
                CancelPendingSearch();
                RebuildVisibleLines(notifyScroll: FollowLatest);
                return;
            }

            _searchPending = true;
            _searchDebounce.Stop();
            _searchDebounce.Start();
        }
    }

    public bool ShowDebug
    {
        get => _log.MinimumLevel == LogLevel.Debug;
        set
        {
            var target = value ? LogLevel.Debug : LogLevel.Info;
            if (_log.MinimumLevel == target)
            {
                return;
            }

            _log.MinimumLevel = target;
            OnPropertyChanged();
        }
    }

    [ObservableProperty]
    public partial bool FollowLatest { get; set; }

    partial void OnFollowLatestChanged(bool value)
    {
        if (value && _lines.Count > 0)
        {
            ScrollToLatestRequested?.Invoke();
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedLine))]
    public partial LogLine? SelectedLine { get; set; }

    public bool HasSelectedLine => SelectedLine is not null;

    public bool HasVisibleLines => _lines.Count > 0;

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

    public bool IsZeroFilterMatches => _buffer.Count > 0 && _lines.Count == 0;

    public int BufferedCount => _buffer.Count;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFolderError))]
    public partial string? FolderError { get; private set; }

    public bool HasFolderError => !string.IsNullOrWhiteSpace(FolderError);

    public string LogFolder => _logFolder;

    public string AllText()
    {
        FlushPendingSearch(notifyScroll: false);
        if (_lines.Count == 0)
        {
            return string.Empty;
        }

        var diagnostics = _diagnosticsProvider();
        var searchState = _trimmedSearch.Length == 0 ? "(none)" : $"\"{_trimmedSearch}\"";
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
          .Append(", Visible=").Append(_lines.Count).Append('/').Append(_buffer.Count)
          .AppendLine();
        sb.AppendLine("---");

        for (var i = 0; i < _lines.Count; i++)
        {
            if (i > 0)
            {
                sb.AppendLine();
            }

            sb.Append(_lines[i]);
        }

        return sb.ToString();
    }

    [RelayCommand(CanExecute = nameof(HasBufferedLines))]
    private void Clear()
    {
        FlushPendingSearch(notifyScroll: false);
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
        CancelPendingSearch();
        while (_incoming.TryDequeue(out _))
        {
        }

        _buffer.Clear();
        _lines.Clear();
        SelectedLine = null;
        IsConfirmingClear = false;
        NotifyListStateChanged();
    }

    [RelayCommand]
    private void ResetFilters()
    {
        var hadPendingSearch = _searchPending;
        CancelPendingSearch();
        var changed = hadPendingSearch;
        if (!string.IsNullOrEmpty(_searchText))
        {
            _searchText = string.Empty;
            _trimmedSearch = string.Empty;
            OnPropertyChanged(nameof(SearchText));
            changed = true;
        }

        if (_selectedSeverityFilter.Value != LogSeverityFilter.All)
        {
            _selectedSeverityFilter = DefaultSeverityFilters[0];
            OnPropertyChanged(nameof(SelectedSeverityFilter));
            changed = true;
        }

        if (changed)
        {
            RebuildVisibleLines(notifyScroll: FollowLatest);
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
        _searchPending = false;
        _flush.Stop();
        _flush.Tick -= OnFlushTick;
        _searchDebounce.Stop();
        _searchDebounce.Tick -= OnSearchDebounceTick;
        _log.EntryAdded -= OnLogEntryAdded;
    }

    internal void SetActive(bool active)
    {
        if (_disposed)
        {
            return;
        }

        if (active)
        {
            _flush.Start();
            if (_searchPending)
            {
                DrainIncomingToBufferOnly();
                FlushPendingSearch(notifyScroll: FollowLatest);
            }
            else
            {
                Flush();
            }
        }
        else
        {
            _flush.Stop();
            _searchDebounce.Stop();
        }
    }

    internal void FlushSearch() => FlushPendingSearch(notifyScroll: FollowLatest);

    private void OnLogEntryAdded(LogEntry entry)
    {
        _incoming.Enqueue(entry);
        while (_incoming.Count > MaxLines && _incoming.TryDequeue(out _))
        {
        }
    }

    private void OnFlushTick(object? sender, EventArgs e) => Flush();

    private void OnSearchDebounceTick(object? sender, EventArgs e) =>
        FlushPendingSearch(notifyScroll: FollowLatest);

    private void CancelPendingSearch()
    {
        _searchPending = false;
        _searchDebounce.Stop();
    }

    private void FlushPendingSearch(bool notifyScroll)
    {
        _searchDebounce.Stop();
        if (!_searchPending)
        {
            return;
        }

        _searchPending = false;
        if (!_disposed)
        {
            RebuildVisibleLines(notifyScroll: notifyScroll);
        }
    }

    private void DrainIncomingToBufferOnly()
    {
        while (_incoming.TryDequeue(out var entry))
        {
            _buffer.Enqueue(LogLine.From(entry));
        }

        while (_buffer.Count > MaxLines)
        {
            _buffer.Dequeue();
        }
    }

    internal void Flush()
    {
        var bufferAdded = false;
        List<LogLine>? addedVisible = null;

        while (_incoming.TryDequeue(out var entry))
        {
            var line = LogLine.From(entry);
            _buffer.Enqueue(line);
            bufferAdded = true;
            if (MatchesFilter(line))
            {
                addedVisible ??= [];
                addedVisible.Add(line);
            }
        }

        var removedFromExisting = 0;
        var removedFromNew = 0;
        while (bufferAdded && _buffer.Count > MaxLines)
        {
            var removed = _buffer.Dequeue();
            if (removedFromExisting < _lines.Count && ReferenceEquals(_lines[removedFromExisting], removed))
            {
                removedFromExisting++;
            }
            else if (addedVisible is not null
                && removedFromNew < addedVisible.Count
                && ReferenceEquals(addedVisible[removedFromNew], removed))
            {
                removedFromNew++;
            }
        }

        if (addedVisible is not null && removedFromNew > 0)
        {
            addedVisible.RemoveRange(0, removedFromNew);
        }

        if (removedFromExisting > 0)
        {
            _lines.RemoveRange(0, removedFromExisting);
        }

        var visibleAdded = addedVisible is { Count: > 0 };
        if (visibleAdded)
        {
            _lines.AddRange(addedVisible!);
        }

        if (bufferAdded || visibleAdded || removedFromExisting > 0)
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

        if (_trimmedSearch.Length == 0)
        {
            return true;
        }

        return line.Source.Contains(_trimmedSearch, StringComparison.OrdinalIgnoreCase)
            || line.Message.Contains(_trimmedSearch, StringComparison.OrdinalIgnoreCase);
    }

    private void RebuildVisibleLines(bool notifyScroll)
    {
        IsConfirmingClear = false;
        var filtered = new List<LogLine>(_buffer.Count);
        var selected = SelectedLine;
        var selectedVisible = false;

        foreach (var line in _buffer)
        {
            if (MatchesFilter(line))
            {
                filtered.Add(line);
                if (selected is not null && (ReferenceEquals(line, selected) || line.Equals(selected)))
                {
                    selectedVisible = true;
                }
            }
        }

        _lines.ReplaceAll(filtered);

        if (selected is not null && !selectedVisible)
        {
            SelectedLine = null;
        }

        NotifyListStateChanged();

        if (notifyScroll && _lines.Count > 0)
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
        ClearCommand.NotifyCanExecuteChanged();
    }

    private static LogDiagnosticSnapshot CreateDefaultDiagnostics() => new(
        typeof(LogPageViewModel).Assembly.GetName().Version?.ToString(3) ?? "unknown",
        RuntimeInformation.OSDescription,
        "Unknown",
        0);

    private sealed class LogLineCollection : ObservableCollection<LogLine>
    {
        private static readonly PropertyChangedEventArgs CountPropertyChanged = new(nameof(Count));
        private static readonly PropertyChangedEventArgs IndexerPropertyChanged = new("Item[]");
        private static readonly NotifyCollectionChangedEventArgs ResetCollectionChanged =
            new(NotifyCollectionChangedAction.Reset);

        public void AddRange(List<LogLine> items)
        {
            if (items.Count == 0)
            {
                return;
            }

            CheckReentrancy();
            var startIndex = Count;
            ((List<LogLine>)Items).AddRange(items);
            OnPropertyChanged(CountPropertyChanged);
            OnPropertyChanged(IndexerPropertyChanged);
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(
                NotifyCollectionChangedAction.Add,
                items,
                startIndex));
        }

        public void RemoveRange(int index, int count)
        {
            if (count <= 0)
            {
                return;
            }

            CheckReentrancy();
            var list = (List<LogLine>)Items;
            var removed = list.GetRange(index, count);
            list.RemoveRange(index, count);
            OnPropertyChanged(CountPropertyChanged);
            OnPropertyChanged(IndexerPropertyChanged);
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(
                NotifyCollectionChangedAction.Remove,
                removed,
                index));
        }

        public void ReplaceAll(List<LogLine> items)
        {
            CheckReentrancy();
            var list = (List<LogLine>)Items;
            list.Clear();
            list.AddRange(items);
            OnPropertyChanged(CountPropertyChanged);
            OnPropertyChanged(IndexerPropertyChanged);
            OnCollectionChanged(ResetCollectionChanged);
        }
    }
}
