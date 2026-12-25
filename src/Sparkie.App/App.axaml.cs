using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;
using Sparkie.App.Services;
using Sparkie.App.ViewModels;
using Sparkie.App.Views;
using Sparkie.Core.Config;
using Sparkie.Core.Logging;
using Sparkie.Core.Updates;

namespace Sparkie.App;

[SuppressMessage(
    "Reliability",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "Avalonia Application lifecycle disposes _main and _tray in QuitCoreAsync and OnShutdownRequested.")]
public partial class App : Application
{
    private AppHost? _host;
    private MainViewModel? _main;
    private MainWindow? _window;
    private TrayIcon? _tray;
    private NativeMenuItem? _syncItem;
    private NativeMenuItem? _powerOffAllItem;
    private NativeMenuItem? _updateItem;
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
            var resolution = ConfigStore.ResolveDirectory(desktop.Args, Environment.ProcessPath);
            _host = AppHost.Create(AppHostOptions.FromResolution(resolution));
            _host.Platform.Startup?.Reconcile();

            // Left by the installer when an update started this Sparkie: say how it went, and carry on as the old one was.
            // A success note is only for the version it installed (not another copy of Sparkie opened later).
            var updateOutcome = _host.Updater.TakeOutcome();
            if (updateOutcome is { Status: UpdateInstallStatus.Installed } installed &&
                !string.Equals(installed.ToVersion, MainViewModel.CurrentVersion.ToString(3), StringComparison.Ordinal))
            {
                updateOutcome = null;
            }

            var resume = updateOutcome?.IsFresh(DateTimeOffset.UtcNow) == true ? updateOutcome : null;
            var log = _host.Log;
            Dispatcher.UIThread.UnhandledException += (_, e) =>
            {
                // Keep running: a failed button handler shouldn't take the lights down with it.
                log.Error("App", "Unexpected error", e.Exception);
                try
                {
                    _main?.ReportUiException(e.Exception);
                }
                catch
                {
                    // Never allow notice reporting to re-throw inside the unhandled exception handler.
                }

                e.Handled = true;
            };
            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                log.Warn("App", "Background task failed", e.Exception);
                e.SetObserved();
            };
            _main = new MainViewModel(_host);
            _main.RestartForUpdateRequested += RestartForUpdate;
            _window = new MainWindow { DataContext = _main };
            _window.Closing += OnWindowClosing;
            CreateTray();

            var startHidden = _tray is not null &&
                (resume?.StartHidden ?? (desktop.Args?.Contains("--minimized", StringComparer.OrdinalIgnoreCase) == true || _host.Config.StartMinimized));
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
            if (resume?.ResumeSync ?? _host.Config.StartSyncOnLaunch)
            {
                Dispatcher.UIThread.Post(() => _ = _main.StartSyncAsync(), DispatcherPriority.Background);
            }

            if (updateOutcome is not null)
            {
                _main.ShowUpdateOutcome(updateOutcome);
            }

            _main.StartAutomaticUpdateChecks();
            _ = CleanUpUpdatesLaterAsync(_host.Updater);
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
            _syncItem.Click += (_, _) => _main.ToggleLightingCommand.Execute(null);
            _powerOffAllItem = new NativeMenuItem("Power off all lights")
            {
                IsEnabled = _main.CanPowerOffAllLights,
            };
            _powerOffAllItem.Click += (_, _) => _main.PowerOffAllLightsCommand.Execute(null);
            _updateItem = new NativeMenuItem(_main.TrayUpdateText) { IsVisible = _main.IsUpdateReadyToInstall };
            _updateItem.Click += (_, _) => _main.InstallUpdateCommand.Execute(null);
            var quit = new NativeMenuItem("Quit");
            quit.Click += (_, _) => Quit();

            _tray = new TrayIcon
            {
                Icon = new WindowIcon(stream),
                ToolTipText = TrayToolTip(),
                Menu = [open, _syncItem, _powerOffAllItem, _updateItem, new NativeMenuItemSeparator(), quit],
                IsVisible = true,
            };
            // Left-click opens the quick-controls flyout; right-click still shows the native menu above.
            _tray.Clicked += (_, _) => ToggleFlyout();
            TrayIcon.SetIcons(this, [_tray]);
            _main.SyncStateChanged += UpdateTray;
            _main.PropertyChanged += OnMainPropertyChanged;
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

        ApplyTrayUpdates(_main, _tray, _syncItem, _updateItem, _powerOffAllItem);
    }

    internal static int ApplyTrayUpdates(
        MainViewModel main,
        TrayIcon tray,
        NativeMenuItem syncItem,
        NativeMenuItem? updateItem,
        NativeMenuItem? powerOffAllItem = null)
    {
        var writes = 0;

        var syncHeader = main.SyncButtonText;
        if (!string.Equals(syncItem.Header, syncHeader, StringComparison.Ordinal))
        {
            syncItem.Header = syncHeader;
            writes++;
        }

        var toolTip = main.TrayToolTipText;
        if (!string.Equals(tray.ToolTipText, toolTip, StringComparison.Ordinal))
        {
            tray.ToolTipText = toolTip;
            writes++;
        }

        if (powerOffAllItem is not null)
        {
            var canPowerOffAll = main.CanPowerOffAllLights;
            if (powerOffAllItem.IsEnabled != canPowerOffAll)
            {
                powerOffAllItem.IsEnabled = canPowerOffAll;
                writes++;
            }
        }

        if (updateItem is not null)
        {
            var updateHeader = main.TrayUpdateText;
            if (!string.Equals(updateItem.Header, updateHeader, StringComparison.Ordinal))
            {
                updateItem.Header = updateHeader;
                writes++;
            }

            var updateVisible = main.IsUpdateReadyToInstall;
            if (updateItem.IsVisible != updateVisible)
            {
                updateItem.IsVisible = updateVisible;
                writes++;
            }
        }

        return writes;
    }

    internal static bool IsTrayProperty(string? propertyName) =>
        propertyName is nameof(MainViewModel.IsUpdateReadyToInstall)
            or nameof(MainViewModel.TrayUpdateText)
            or nameof(MainViewModel.SyncButtonText)
            or nameof(MainViewModel.TrayToolTipText)
            or nameof(MainViewModel.CanPowerOffAllLights);

    private void OnMainPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (IsTrayProperty(e.PropertyName))
        {
            UpdateTray();
        }
    }

    private string TrayToolTip() => _main?.TrayToolTipText ?? "Sparkie · Off";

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
                _flyout.SetAnchor(null);
                _flyout.Show();
                _flyout.Activate();
                return;
            }

            var scaling = screen.Scaling;
            var marginPx = (int)Math.Round(12 * scaling);
            _flyout.SetAnchor(new TrayFlyoutAnchor(screen.Bounds, screen.WorkingArea, scaling, cursor, marginPx));
            _flyout.MaxHeight = Math.Max(200, (screen.WorkingArea.Height / scaling) - 24);

            // Place it before it becomes visible, with the best size known so far, so it never flashes elsewhere.
            PlaceFlyout(TrayFlyoutPlacement.EstimateSize(_flyout.FrameSize, _flyout.MaxHeight));
            _flyout.Show();
            PlaceFlyout();
            _flyout.Activate();

            // SizeToContent settles after the first layout pass: place it again with the final size.
            Dispatcher.UIThread.Post(() =>
            {
                if (_flyout is { IsVisible: true } flyout)
                {
                    PlaceFlyout();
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

    private void PlaceFlyout(Size? size = null) => _flyout?.Place(size);

    private void CloseFlyout()
    {
        if (_flyout is null)
        {
            return;
        }

        (_flyout.DataContext as IDisposable)?.Dispose();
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
            var main = _main;
            var host = _host;
            if (main is not null || host is not null)
            {
                var flushSaveTask = main is not null ? main.StartShutdownSaveAsync() : Task.CompletedTask;
                var disposeMainTask = main is not null ? main.DisposeAsync().AsTask() : Task.CompletedTask;
                // Run async config flush and calibration/engine/output teardown off the UI thread with a bounded
                // timeout so Windows logoff/shutdown cleanly persists settings, disables Razer mode, and closes BLE
                // links without deadlocking the dispatcher.
                Task.Run(async () =>
                {
                    try
                    {
                        await flushSaveTask.ConfigureAwait(false);
                    }
                    catch
                    {
                        // Best-effort during OS shutdown.
                    }

                    try
                    {
                        await disposeMainTask.ConfigureAwait(false);
                    }
                    catch
                    {
                        // Best-effort during OS shutdown.
                    }

                    if (host is not null)
                    {
                        try
                        {
                            await host.DisposeAsync().ConfigureAwait(false);
                        }
                        catch
                        {
                            // Best-effort during OS shutdown.
                        }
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
            Instance?.Dispose();
            Instance = null;
        }
    }

    /// <summary>
    /// Removes what earlier updates left, a minute in: by then the installer that started this Sparkie has finished
    /// watching it start, and lets go of its files.
    /// </summary>
    private static async Task CleanUpUpdatesLaterAsync(AppUpdater updater)
    {
        await Task.Delay(TimeSpan.FromMinutes(1)).ConfigureAwait(false);
        updater.CleanUp(MainViewModel.CurrentVersion);
    }

    private async void Quit() => await QuitCoreAsync(restartForUpdate: false);

    private async void RestartForUpdate() => await QuitCoreAsync(restartForUpdate: true);

    private async Task QuitCoreAsync(bool restartForUpdate)
    {
        if (_quitting)
        {
            return;
        }

        // The installer starts before anything closes: it waits for Sparkie to exit, and a Restart & update whose
        // installer can't start leaves Sparkie running as it was.
        if (!StartUpdateInstaller(restartForUpdate))
        {
            return;
        }

        _quitting = true;
        Interlocked.Exchange(ref _shutdownCleaned, 1);
        _flyout?.HideFlyout();
        if (restartForUpdate)
        {
            // Out of the way at once: the new version opens in a few seconds.
            _window?.Hide();
        }

        try
        {
            if (_main is not null)
            {
                await _main.FlushSaveAsync();
                await _main.StopSyncAsync();
                await _main.StopTestAsync();
                await _main.StopCalibrationAsync();
                await _main.DisposeAsync();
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
            (ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
        }
    }

    /// <summary>
    /// Starts the downloaded update's installer: for Restart &amp; update, or quietly as Sparkie quits when an update is
    /// ready (and needs no permission from Windows). False when Restart &amp; update couldn't start it.
    /// </summary>
    private bool StartUpdateInstaller(bool restart)
    {
        if (_host is null || _main is null)
        {
            return !restart;
        }

        if (_main.TakeUpdateTicket(restart) is not { } ticket)
        {
            if (restart)
            {
                _main.UpdateCouldNotStart("the downloaded update is missing. Check for updates to fetch it again.");
            }

            return !restart;
        }

        try
        {
            _host.Updater.StartInstaller(ticket);
            _host.Log.Info("App", restart
                ? $"Restarting to install Sparkie {ticket.ToVersion}"
                : $"Installing Sparkie {ticket.ToVersion} as Sparkie quits");
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            _host.Log.Error("App", "Couldn't start the update", ex);
            if (restart)
            {
                _main.UpdateCouldNotStart(ex.Message);
                return false;
            }

            return true;
        }
    }
}
