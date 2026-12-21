using System.Runtime.InteropServices;

namespace Sparkie.App.Services;

/// <summary>Keeps one Sparkie running (two would fight over the lights); a second launch brings the first to the front.</summary>
internal sealed partial class SingleInstance : IDisposable
{
    private const string MutexName = @"Local\Sparkie.SingleInstance";
    private const string ShowEventName = @"Local\Sparkie.Show";
    private const int AsfwAny = -1;

    internal static readonly TimeSpan ListenerShutdownTimeout = TimeSpan.FromMilliseconds(500);

    private readonly Mutex _mutex;
    private readonly EventWaitHandle? _showEvent;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _listenerGate = new();
    private Thread? _listenerThread;
    private volatile bool _disposed;

    private SingleInstance(Mutex mutex, EventWaitHandle? showEvent)
    {
        _mutex = mutex;
        _showEvent = showEvent;
    }

    internal static SingleInstance CreateForTesting(EventWaitHandle showEvent)
    {
        ArgumentNullException.ThrowIfNull(showEvent);
        return new SingleInstance(new Mutex(), showEvent);
    }

    public static SingleInstance? TryAcquire()
    {
        Mutex? mutex = null;
        try
        {
            try
            {
                mutex = new Mutex(true, MutexName, out var created);
                if (!created)
                {
                    return null;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                // Named mutexes unavailable: run without the single-instance guard.
                return new SingleInstance(new Mutex(), null);
            }

            EventWaitHandle? showEvent = null;
            if (OperatingSystem.IsWindows())
            {
                showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            }

            var acquired = new SingleInstance(mutex, showEvent);
            mutex = null;
            return acquired;
        }
        finally
        {
            mutex?.Dispose();
        }
    }

    /// <summary>Asks the running instance to show its window.</summary>
    public static void SignalExisting()
    {
        if (OperatingSystem.IsWindows() && EventWaitHandle.TryOpenExisting(ShowEventName, out var handle))
        {
            using (handle)
            {
                try
                {
                    // This second launch is the foreground process: grant foreground activation permission
                    // before signaling so Windows 11 lets the running instance raise its window instead of flashing.
                    _ = AllowSetForegroundWindow(AsfwAny);
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
                {
                }

                handle.Set();
            }
        }
    }

    /// <summary>Calls <paramref name="onShowRequested"/> (on a background thread) whenever another launch asks to show the window.</summary>
    public void Listen(Action onShowRequested)
    {
        ArgumentNullException.ThrowIfNull(onShowRequested);
        if (_showEvent is null)
        {
            return;
        }

        var showEvent = _showEvent;
        var thread = new Thread(() =>
        {
            var handles = new WaitHandle[] { showEvent, _stop.Token.WaitHandle };
            try
            {
                while (!_disposed && WaitHandle.WaitAny(handles) == 0)
                {
                    if (_disposed)
                    {
                        break;
                    }

                    onShowRequested();
                }
            }
            catch (ObjectDisposedException)
            {
            }
        })
        {
            IsBackground = true,
            Name = "Sparkie single instance",
        };

        lock (_listenerGate)
        {
            if (_disposed || _listenerThread is not null)
            {
                return;
            }

            _listenerThread = thread;
            thread.Start();
        }
    }

    public void Dispose()
    {
        Thread? thread;
        lock (_listenerGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            thread = _listenerThread;
            _listenerThread = null;
        }

        _stop.Cancel();
        if (thread is not null && thread != Thread.CurrentThread)
        {
            thread.Join(ListenerShutdownTimeout);
        }

        _showEvent?.Dispose();
        try
        {
            _mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
        }

        _mutex.Dispose();
        _stop.Dispose();
    }

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(int processId);
}
