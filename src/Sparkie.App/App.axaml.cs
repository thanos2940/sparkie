using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;
using Sparkie.App.Services;
using Sparkie.App.ViewModels;
using Sparkie.App.Views;
using Sparkie.Core.Logging;

namespace Sparkie.App;

public partial class App : Application
{
    private AppHost? _host;
    private MainViewModel? _main;
    private MainWindow? _window;
    private TrayIcon? _tray;
    private NativeMenuItem? _syncItem;
    private bool _quitting;
    private int _shutdownCleaned;

    /// <summary>Set by Program before start-up so a second launch can bring this window forward.</summary>
    internal static SingleInstance? Instance { get; set; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _host = AppHost.Create();
            var log = _host.Log;
            Dispatcher.UIThread.UnhandledException += (_, e) =>
            {
                // Keep running: a failed button handler shouldn't take the lights down with it.
                log.Error("App", "Unexpected error", e.Exception);
                e.Handled = true;
            };
            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                log.Warn("App", "Background task failed", e.Exception);
                e.SetObserved();
            };
            _main = new MainViewModel(_host);
            _window = new MainWindow { DataContext = _main };
            _window.Closing += OnWindowClosing;
            CreateTray();

            var startHidden = _tray is not null &&
                (desktop.Args?.Contains("--minimized", StringComparer.OrdinalIgnoreCase) == true || _host.Config.StartMinimized);
            if (startHidden)
            {
                _main.IsWindowVisible = false;
            }
            else
            {
                desktop.MainWindow = _window;
            }

            desktop.ShutdownRequested += OnShutdownRequested;
            Instance?.Listen(() => Dispatcher.UIThread.Post(ShowWindow));
            if (_host.Config.StartSyncOnLaunch)
            {
                Dispatcher.UIThread.Post(() => _ = _main.StartSyncAsync(), DispatcherPriority.Background);
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void CreateTray()
    {
        if (_main is null)
        {
            return;
        }

        try
        {
            using var stream = AssetLoader.Open(new Uri("avares://Sparkie/Assets/sparkie.ico"));
            var open = new NativeMenuItem("Open Sparkie");
            open.Click += (_, _) => ShowWindow();
            _syncItem = new NativeMenuItem(_main.SyncButtonText);
            _syncItem.Click += (_, _) => _main.ToggleSyncCommand.Execute(null);
            var quit = new NativeMenuItem("Quit");
            quit.Click += (_, _) => Quit();

            _tray = new TrayIcon
            {
                Icon = new WindowIcon(stream),
                ToolTipText = "Sparkie",
                Menu = [open, _syncItem, new NativeMenuItemSeparator(), quit],
                IsVisible = true,
            };
            _tray.Clicked += (_, _) => ShowWindow();
            TrayIcon.SetIcons(this, [_tray]);
            _main.SyncStateChanged += UpdateTray;
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or IOException)
        {
            _host?.Log.Warn("App", "Tray icon unavailable", ex);
            _tray = null;
        }
    }

    private void UpdateTray()
    {
        if (_main is null || _tray is null || _syncItem is null)
        {
            return;
        }

        _syncItem.Header = _main.SyncButtonText;
        _tray.ToolTipText = _main.IsSyncing ? "Sparkie: syncing" : "Sparkie";
    }

    private void ShowWindow()
    {
        if (_window is null || _main is null)
        {
            return;
        }

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: null } desktop)
        {
            desktop.MainWindow = _window;
        }

        _window.Show();
        if (_window.WindowState == WindowState.Minimized)
        {
            _window.WindowState = WindowState.Normal;
        }

        _window.Activate();
        _main.IsWindowVisible = true;
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_quitting || _host is null || _main is null || _window is null)
        {
            return;
        }

        e.Cancel = true;
        if (_host.Config.MinimizeToTray && _tray is not null)
        {
            _window.Hide();
            _main.IsWindowVisible = false;
            return;
        }

        Quit();
    }

    private void OnShutdownRequested(object? sender, ShutdownRequestedEventArgs e)
    {
        if (Interlocked.Exchange(ref _shutdownCleaned, 1) != 0)
        {
            return;
        }

        try
        {
            _main?.FlushSave();
            _main?.Dispose();
            if (_host is { } host)
            {
                // Run async engine/output teardown off the UI thread with a bounded timeout so Windows logoff/shutdown
                // cleanly disables Razer mode and closes BLE links without deadlocking the dispatcher.
                Task.Run(async () =>
                {
                    try
                    {
                        await host.DisposeAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        // Best-effort during OS shutdown.
                    }
                }).Wait(TimeSpan.FromSeconds(3));
            }
        }
        catch
        {
            // Never block OS shutdown.
        }
        finally
        {
            _tray?.Dispose();
            _tray = null;
        }
    }

    private async void Quit()
    {
        if (_quitting)
        {
            return;
        }

        _quitting = true;
        Interlocked.Exchange(ref _shutdownCleaned, 1);
        try
        {
            _main?.FlushSave();
            if (_main is not null)
            {
                await _main.StopSyncAsync();
                await _main.StopTestAsync();
                await _main.StopCalibrationAsync();
                _main.Dispose();
            }

            if (_host is not null)
            {
                await _host.DisposeAsync();
            }
        }
        catch (Exception ex)
        {
            _host?.Log.Error("App", "Error while quitting", ex);
        }
        finally
        {
            _tray?.Dispose();
            _tray = null;
            (ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
        }
    }
}
