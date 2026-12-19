namespace Sparkie.App.Services;

/// <summary>Keeps one Sparkie running (two would fight over the lights); a second launch brings the first to the front.</summary>
internal sealed class SingleInstance : IDisposable
{
    private const string MutexName = @"Local\Sparkie.SingleInstance";
    private const string ShowEventName = @"Local\Sparkie.Show";

    private readonly Mutex _mutex;
    private readonly EventWaitHandle? _showEvent;
    private readonly CancellationTokenSource _stop = new();

    private SingleInstance(Mutex mutex, EventWaitHandle? showEvent)
    {
        _mutex = mutex;
        _showEvent = showEvent;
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
                handle.Set();
            }
        }
    }

    /// <summary>Calls <paramref name="onShowRequested"/> (on a background thread) whenever another launch asks to show the window.</summary>
    public void Listen(Action onShowRequested)
    {
        if (_showEvent is null)
        {
            return;
        }

        var thread = new Thread(() =>
        {
            var handles = new WaitHandle[] { _showEvent, _stop.Token.WaitHandle };
            while (WaitHandle.WaitAny(handles) == 0)
            {
                onShowRequested();
            }
        })
        {
            IsBackground = true,
            Name = "Sparkie single instance",
        };
        thread.Start();
    }

    public void Dispose()
    {
        _stop.Cancel();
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
}
