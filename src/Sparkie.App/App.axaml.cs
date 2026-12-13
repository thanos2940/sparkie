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
    private TrayFlyoutWindow? _flyout;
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
            AppUpdater.CleanupStaleFiles();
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
            _main.RestartForUpdateRequested += stagedPath => Quit(stagedPath);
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
            // ShowWindow also hides the tray flyout, so a second launch never leaves it floating over the window.
            Instance?.Listen(() => Dispatcher.UIThread.Post(ShowWindow));
            if (_host.Config.StartSyncOnLaunch)
            {
                Dispatcher.UIThread.Post(() => _ = _main.StartSyncAsync(), DispatcherPriority.Background);
            }

            if (_host.Config.CheckForUpdatesOnLaunch)
            {
                _ = CheckForUpdatesAfterDelayAsync(_main);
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
                ToolTipText = TrayToolTip(),
                Menu = [open, _syncItem, new NativeMenuItemSeparator(), quit],
                IsVisible = true,
            };
            // Left-click opens the quick-controls flyout; right-click still shows the native menu above.
            _tray.Clicked += (_, _) => ToggleFlyout();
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
        _tray.ToolTipText = TrayToolTip();
    }

    private string TrayToolTip() => "Sparkie · " + (_main?.IsSyncing == true ? "On" : "Off");

    private void ToggleFlyout()
    {
        if (_main is null || _quitting)
        {
            return;
        }

        try
        {
            _flyout ??= new TrayFlyoutWindow { DataContext = new TrayFlyoutViewModel(_main, ShowWindow, Quit) };
            if (_flyout.IsVisible)
            {
                _flyout.HideFlyout();
                return;
            }

            if (!TrayFlyoutPlacement.ShouldReopen(Environment.TickCount64, _flyout.HiddenAtTicks))
            {
                return;
            }

            var cursor = TrayFlyoutNative.CursorPosition();
            var screen = (cursor is { } point ? _flyout.Screens.ScreenFromPoint(point) : null) ?? _flyout.Screens.Primary;
            if (screen is null)
            {
                _flyout.Show();
                _flyout.Activate();
                return;
            }

            var scaling = screen.Scaling;
            _flyout.MaxHeight = Math.Max(200, (screen.WorkingArea.Height / scaling) - 24);

            // Place it before it becomes visible, with the best size known so far, so it never flashes elsewhere.
            PlaceFlyout(screen, cursor, TrayFlyoutPlacement.EstimateSize(_flyout.FrameSize, _flyout.MaxHeight));
            _flyout.Show();
            PlaceFlyout(screen, cursor);
            _flyout.Activate();

            // SizeToContent settles after the first layout pass: place it again with the final size.
            Dispatcher.UIThread.Post(() =>
            {
                if (_flyout is { IsVisible: true } flyout)
                {
                    PlaceFlyout(screen, cursor);
                    flyout.Activate();
                }
            }, DispatcherPriority.Loaded);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            // A flyout that can't open falls back to the main window.
            _host?.Log.Warn("App", "Tray flyout unavailable", ex);
            ShowWindow();
        }
    }

    private void PlaceFlyout(Avalonia.Platform.Screen screen, PixelPoint? cursor, Size? size = null)
    {
        if (_flyout is null)
        {
            return;
        }

        var scaling = screen.Scaling;
        var flyoutPx = TrayFlyoutPlacement.ToPixels(size ?? _flyout.FrameSize ?? _flyout.Bounds.Size, scaling);
        _flyout.Position = TrayFlyoutPlacement.Compute(screen.Bounds, screen.WorkingArea, flyoutPx, cursor, (int)Math.Round(12 * scaling));
    }

    private void CloseFlyout()
    {
        if (_flyout is null)
        {
            return;
        }

        try
        {
            _flyout.AllowClose = true;
            _flyout.Close();
        }
        catch (InvalidOperationException)
        {
            // Already closing.
        }

        _flyout = null;
    }

    private void ShowWindow()
    {
        _flyout?.HideFlyout();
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
            CloseFlyout();
            _tray?.Dispose();
            _tray = null;
        }
    }

    private static async Task CheckForUpdatesAfterDelayAsync(MainViewModel main)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2.5));
            await Dispatcher.UIThread.InvokeAsync(() => main.CheckForUpdatesAsync(silent: true));
        }
        catch (Exception)
        {
        }
    }

    private async void Quit() => await QuitCoreAsync(null);

    private async void Quit(string stagedUpdatePath) => await QuitCoreAsync(stagedUpdatePath);

    private async Task QuitCoreAsync(string? stagedUpdatePath)
    {
        if (_quitting)
        {
            return;
        }

        _quitting = true;
        Interlocked.Exchange(ref _shutdownCleaned, 1);
        _flyout?.HideFlyout();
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
            CloseFlyout();
            _tray?.Dispose();
            _tray = null;
            Instance?.Dispose();
            Instance = null;
            if (!string.IsNullOrEmpty(stagedUpdatePath))
            {
                try
                {
                    AppUpdater.LaunchSwapAndRelaunch(stagedUpdatePath);
                }
                catch (Exception ex)
                {
                    _host?.Log.Error("App", "Couldn't launch updater", ex);
                }
            }

            (ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
        }
    }
}
