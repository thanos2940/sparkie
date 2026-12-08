using System.Collections.Concurrent;
using System.Text;

namespace Sparkie.Core.Logging;

public enum LogLevel
{
    Debug,
    Info,
    Warning,
    Error,
}

public readonly record struct LogEntry(DateTime Time, LogLevel Level, string Source, string Message)
{
    public override string ToString() => $"{Time:HH:mm:ss.fff} {Level,-7} [{Source}] {Message}";
}

public interface ILog
{
    void Write(LogLevel level, string source, string message, Exception? exception = null);
}

public static class LogExtensions
{
    public static void Debug(this ILog log, string source, string message) => log.Write(LogLevel.Debug, source, message);

    public static void Info(this ILog log, string source, string message) => log.Write(LogLevel.Info, source, message);

    public static void Warn(this ILog log, string source, string message, Exception? exception = null) =>
        log.Write(LogLevel.Warning, source, message, exception);

    public static void Error(this ILog log, string source, string message, Exception? exception = null) =>
        log.Write(LogLevel.Error, source, message, exception);
}

public sealed class NullLog : ILog
{
    public static readonly NullLog Instance = new();

    public void Write(LogLevel level, string source, string message, Exception? exception = null)
    {
    }
}

/// <summary>
/// Thread-safe ring buffer of recent log entries (for the UI) with an optional file sink.
/// </summary>
public sealed class MemoryLog : ILog, IDisposable
{
    private readonly object _gate = new();
    private readonly LogEntry[] _buffer;
    private readonly StreamWriter? _file;
    private int _start;
    private int _count;

    public MemoryLog(int capacity = 2000, string? filePath = null)
    {
        _buffer = new LogEntry[Math.Max(16, capacity)];
        if (filePath is not null)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
                var stream = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
                _file = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
            }
            catch (IOException)
            {
                // Another instance may hold the file; in-memory logging still works.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    public LogLevel MinimumLevel { get; set; } = LogLevel.Info;

    /// <summary>Raised on the writing thread for every stored entry.</summary>
    public event Action<LogEntry>? EntryAdded;

    public void Write(LogLevel level, string source, string message, Exception? exception = null)
    {
        if (level < MinimumLevel)
        {
            return;
        }

        if (exception is not null)
        {
            message = $"{message}: {exception.GetType().Name}: {exception.Message}";
        }

        var entry = new LogEntry(DateTime.Now, level, source, message);
        lock (_gate)
        {
            var index = (_start + _count) % _buffer.Length;
            _buffer[index] = entry;
            if (_count < _buffer.Length)
            {
                _count++;
            }
            else
            {
                _start = (_start + 1) % _buffer.Length;
            }

            try
            {
                _file?.WriteLine(entry.ToString());
            }
            catch (IOException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        EntryAdded?.Invoke(entry);
    }

    public IReadOnlyList<LogEntry> Snapshot()
    {
        lock (_gate)
        {
            var result = new LogEntry[_count];
            for (var i = 0; i < _count; i++)
            {
                result[i] = _buffer[(_start + i) % _buffer.Length];
            }

            return result;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _file?.Dispose();
        }
    }
}

/// <summary>
/// Suppresses repeats of the same message key within a time window, so hot loops
/// (30+ sends per second) cannot flood the log when a device misbehaves.
/// </summary>
public sealed class LogThrottle
{
    private readonly ConcurrentDictionary<string, long> _last = new();
    private readonly long _windowTicks;

    public LogThrottle(TimeSpan window) => _windowTicks = (long)(window.TotalSeconds * System.Diagnostics.Stopwatch.Frequency);

    public bool ShouldLog(string key)
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        while (true)
        {
            if (!_last.TryGetValue(key, out var previous))
            {
                if (_last.TryAdd(key, now))
                {
                    return true;
                }

                continue;
            }

            if (now - previous < _windowTicks)
            {
                return false;
            }

            if (_last.TryUpdate(key, now, previous))
            {
                return true;
            }
        }
    }
}
