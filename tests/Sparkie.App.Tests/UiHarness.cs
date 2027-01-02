using System.Net;
using System.Net.Sockets;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Logging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Sparkie.App.Services;
using Sparkie.App.Tests.Fakes;
using Sparkie.App.ViewModels;
using Sparkie.App.Views;
using Sparkie.Core.Capture;
using Sparkie.Core.Cloud;
using Sparkie.Core.Config;
using Sparkie.Core.Engine;
using Sparkie.Core.Lan;
using Sparkie.Core.Telemetry;
using Sparkie.Core.Tests.Fakes;

namespace Sparkie.App.Tests;

/// <summary>A Sparkie window on the headless platform, wired to a fake LAN light and fake Bluetooth.</summary>
public sealed class UiHarness : IAsyncDisposable
{
    private readonly BindingErrorSink _sink = new();

    private UiHarness(
        AppConfig config,
        HttpMessageHandler? updateHandler,
        bool canInstallUpdates,
        bool updateFolderNeedsPermission,
        int? listenPort,
        TimeSpan? listenRetryInterval,
        IStartupRegistration? startup,
        IScreenCaptureProvider? captureProvider,
        ConfigDirectorySource configSource,
        IHardwareTelemetryProvider? telemetryProvider,
        ISystemLifecycleEvents? lifecycle,
        TimeProvider? lifecycleTimeProvider,
        ISecretStore? secretStore,
        string? configResolutionWarning)
    {
        Logger.Sink = _sink;
        Directory = Path.Combine(Path.GetTempPath(), "sparkie-ui-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(Directory);
        ConfigPath = Path.Combine(Directory, "config.json");

        var replyPort = listenPort ?? FreeUdpPort();
        Light = new FakeGoveeLanDevice(replyPort);
        foreach (var device in config.Devices.Where(d => d.Address == "LAN"))
        {
            device.Address = "127.0.0.1";
        }

        ConfigStore.Save(config, ConfigPath);

        // The Sparkie.exe an update would replace. A folder that isn't there can't be written to, as a protected one can't.
        var appFolder = Path.Combine(Directory, updateFolderNeedsPermission ? "protected" : "app");
        if (!updateFolderNeedsPermission)
        {
            System.IO.Directory.CreateDirectory(appFolder);
        }

        UpdateTarget = Path.Combine(appFolder, "Sparkie.exe");
        Bluetooth = new FakeBluetooth();
        Cloud = new FakeGoveeCloud();
        Secrets = secretStore ?? new InMemorySecretStore();
        Host = AppHost.Create(new AppHostOptions
        {
            CloudHandler = Cloud,
            SecretStore = Secrets,
            SceneCachePath = Path.Combine(Directory, "govee-scene-cache.json"),
            UpdateHandler = updateHandler ?? new EmptyUpdateHandler(),
            Updater = new AppUpdater(Path.Combine(Directory, "local"), UpdateTarget, canInstallUpdates),
            ConfigPath = ConfigPath,
            LogPath = null,
            ConfigSource = configSource,
            ConfigResolutionWarning = configResolutionWarning,
            LanOptions = new GoveeLanOptions
            {
                CommandPort = Light.CommandPort,
                ScanPort = Light.ScanPort,
                ListenPort = replyPort,
                ListenRetryInterval = listenRetryInterval ?? TimeSpan.FromSeconds(5),
                UseMulticast = false,
                UseBroadcast = false,
            },
            Platform = _ => new PlatformServices(
                captureProvider ?? new PortableCaptureProvider(),
                Bluetooth,
                startup,
                Telemetry: telemetryProvider,
                Lifecycle: lifecycle),
            LifecycleTimeProvider = lifecycleTimeProvider,
        });
        Host.Platform.Startup?.Reconcile();
        Main = new MainViewModel(Host);
        Window = new MainWindow { DataContext = Main, Width = 1280, Height = 840 };
        Window.Show();
        Pump();
    }

    public string Directory { get; }

    public string ConfigPath { get; }

    /// <summary>The Sparkie.exe a downloaded update would replace (never the test runner itself).</summary>
    public string UpdateTarget { get; }

    public FakeGoveeLanDevice Light { get; }

    public FakeBluetooth Bluetooth { get; }

    /// <summary>Govee's cloud, for reading names from the Govee Home app.</summary>
    public FakeGoveeCloud Cloud { get; }

    public ISecretStore Secrets { get; }

    public AppHost Host { get; }

    public MainViewModel Main { get; }

    public MainWindow Window { get; }

    public IReadOnlyList<string> BindingErrors => _sink.Snapshot();

    public static UiHarness Create(
        AppConfig config,
        HttpMessageHandler? updateHandler = null,
        bool canInstallUpdates = true,
        bool updateFolderNeedsPermission = false,
        int? listenPort = null,
        TimeSpan? listenRetryInterval = null,
        IStartupRegistration? startup = null,
        IScreenCaptureProvider? captureProvider = null,
        ConfigDirectorySource configSource = ConfigDirectorySource.Default,
        IHardwareTelemetryProvider? telemetryProvider = null,
        ISystemLifecycleEvents? lifecycle = null,
        TimeProvider? lifecycleTimeProvider = null,
        ISecretStore? secretStore = null,
        string? configResolutionWarning = null) =>
        new(config, updateHandler, canInstallUpdates, updateFolderNeedsPermission, listenPort, listenRetryInterval, startup, captureProvider, configSource, telemetryProvider, lifecycle, lifecycleTimeProvider, secretStore, configResolutionWarning);

    private sealed class EmptyUpdateHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    public static string ScreenshotDirectory =>
        Environment.GetEnvironmentVariable("SPARKIE_SCREENSHOTS") is { Length: > 0 } dir
            ? dir
            : Path.Combine(AppContext.BaseDirectory, "screenshots");

    public static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    public static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            Pump();
            if (condition())
            {
                return true;
            }

            await Task.Delay(25);
        }

        Pump();
        return condition();
    }

    public void ShowPage(AppPage page)
    {
        Main.CurrentPage = page;
        Pump();
    }

    public string Screenshot(string name) => Screenshot(Window, name);

    /// <summary>Saves what another window (such as the tray flyout) shows, next to the main window's screenshots.</summary>
    public static string Screenshot(TopLevel topLevel, string name)
    {
        Pump();
        using var frame = topLevel.CaptureRenderedFrame() ?? throw new InvalidOperationException("Nothing was rendered.");
        System.IO.Directory.CreateDirectory(ScreenshotDirectory);
        var path = Path.Combine(ScreenshotDirectory, name + ".png");
        frame.Save(path, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        return path;
    }

    /// <summary>Scrolls the current page to the bottom, for screenshots of what is below the fold.</summary>
    public void ScrollToEnd()
    {
        foreach (var scroller in Window.GetVisualDescendants().OfType<ScrollViewer>().Where(v => v.IsEffectivelyVisible))
        {
            scroller.ScrollToEnd();
        }

        Pump();
    }

    public IEnumerable<string> VisibleTexts() => VisibleTexts(Window);

    public static IEnumerable<string> VisibleTexts(Visual root) =>
        root.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text))
            .Select(t => t.Text!);

    public async ValueTask DisposeAsync()
    {
        await Main.StopSyncAsync();
        await Main.StopTestAsync();
        await Main.StopCalibrationAsync();
        Main.Dispose();
        Window.Close();
        await Host.DisposeAsync();
        Light.Dispose();
        Pump();
        try
        {
            System.IO.Directory.Delete(Directory, true);
        }
        catch (IOException)
        {
        }
    }

    private static int FreeUdpPort()
    {
        using var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
    }

    /// <summary>Collects binding failures, which compiled bindings can't catch for $parent casts and paths through nulls.</summary>
    private sealed class BindingErrorSink : ILogSink
    {
        private readonly List<string> _errors = [];

        public void Clear()
        {
            lock (_errors)
            {
                _errors.Clear();
            }
        }

        public IReadOnlyList<string> Snapshot()
        {
            lock (_errors)
            {
                return [.. _errors];
            }
        }

        public bool IsEnabled(LogEventLevel level, string area) => level >= LogEventLevel.Warning && area == LogArea.Binding;

        public void Log(LogEventLevel level, string area, object? source, string messageTemplate) =>
            Log(level, area, source, messageTemplate, []);

        public void Log(LogEventLevel level, string area, object? source, string messageTemplate, params object?[] propertyValues)
        {
            if (IsEnabled(level, area))
            {
                lock (_errors)
                {
                    _errors.Add($"{messageTemplate} :: {string.Join(" | ", propertyValues)} (source: {source})");
                }
            }
        }
    }
}
