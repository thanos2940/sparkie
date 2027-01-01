using Microsoft.Win32;
using Sparkie.Core.Engine;
using Sparkie.Core.Logging;

namespace Sparkie.Platform.Windows;

/// <summary>Listens for wake-up, unlock and display changes through <see cref="SystemEvents"/>.</summary>
public sealed class WindowsSystemEventListener : ISystemLifecycleEvents
{
    private readonly ILog _log;
    private readonly Lock _gate = new();
    private bool _subscribed;
    private bool _disposed;

    public WindowsSystemEventListener(ILog log)
    {
        _log = log;

        // From a thread-pool thread SystemEvents makes its own message thread, so its events neither depend on the UI
        // thread's message loop nor hold it up, and creating its window doesn't delay Sparkie's start.
        Subscription = Task.Run(Subscribe);
    }

    public event Action? RecoverySuggested;

    public event Action? DisplaysChanged;

    internal Task Subscription { get; }

    private void Subscribe()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                _subscribed = true;
                SystemEvents.PowerModeChanged += OnPowerModeChanged;
                SystemEvents.SessionSwitch += OnSessionSwitch;
                SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            }
            catch (Exception ex)
            {
                // Capture still recovers by itself, only later.
                _log.Warn("System", "Couldn't listen for wake-up and display changes.", ex);
            }
        }
    }

    internal void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
        {
            RecoverySuggested?.Invoke();
        }
    }

    internal void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionUnlock)
        {
            RecoverySuggested?.Invoke();
        }
    }

    internal void OnDisplaySettingsChanged(object? sender, EventArgs e) => DisplaysChanged?.Invoke();

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_subscribed)
            {
                // These events are static: anything left attached would keep this object alive.
                SystemEvents.PowerModeChanged -= OnPowerModeChanged;
                SystemEvents.SessionSwitch -= OnSessionSwitch;
                SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            }
        }
    }
}
