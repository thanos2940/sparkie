using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sparkie.App.Services;
using Sparkie.Core.Logging;

namespace Sparkie.App.ViewModels;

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
public sealed partial class LogPageViewModel : ObservableObject
{
    private const int MaxLines = 1500;

    private readonly MemoryLog _log;
    private readonly ConcurrentQueue<LogEntry> _incoming = new();
    private readonly DispatcherTimer _flush;

    public LogPageViewModel(MemoryLog log)
    {
        _log = log;
        foreach (var entry in log.Snapshot().TakeLast(MaxLines))
        {
            Lines.Add(LogLine.From(entry));
        }

        _flush = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _flush.Tick += (_, _) => Flush();
        _flush.Start();
        log.EntryAdded += _incoming.Enqueue;
    }

    public ObservableCollection<LogLine> Lines { get; } = [];

    public bool ShowDebug
    {
        get => _log.MinimumLevel == LogLevel.Debug;
        set
        {
            _log.MinimumLevel = value ? LogLevel.Debug : LogLevel.Info;
            OnPropertyChanged();
        }
    }

    public string LogFolder => Path.GetDirectoryName(Sparkie.Core.Config.ConfigStore.DefaultPath) ?? string.Empty;

    public string AllText() => string.Join(Environment.NewLine, Lines);

    [RelayCommand]
    private void Clear() => Lines.Clear();

    [RelayCommand]
    private void OpenFolder() => ShellLauncher.Open(LogFolder);

    internal void Flush()
    {
        var added = false;
        while (_incoming.TryDequeue(out var entry))
        {
            Lines.Add(LogLine.From(entry));
            added = true;
        }

        while (added && Lines.Count > MaxLines)
        {
            Lines.RemoveAt(0);
        }
    }
}
