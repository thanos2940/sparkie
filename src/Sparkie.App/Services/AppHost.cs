using System.Net;
using Sparkie.Core.Cloud;
using Sparkie.Core.Config;
using Sparkie.Core.Engine;
using Sparkie.Core.Lan;
using Sparkie.Core.Logging;
using Sparkie.Core.Updates;

namespace Sparkie.App.Services;

public sealed class AppHostOptions
{
    public string ConfigPath { get; init; } = ConfigStore.DefaultPath;

    public string? LogPath { get; init; } = Path.Combine(ConfigStore.DefaultDirectory, "sparkie.log");

    public GoveeLanOptions? LanOptions { get; init; }

    /// <summary>Overrides the platform services (tests use the portable capture provider and fake Bluetooth).</summary>
    public Func<ILog, PlatformServices>? Platform { get; init; }

    /// <summary>Answers requests to Govee's cloud in place of the internet (tests).</summary>
    public HttpMessageHandler? CloudHandler { get; init; }

    /// <summary>Answers requests to GitHub Releases in place of the internet (tests).</summary>
    public HttpMessageHandler? UpdateHandler { get; init; }

    /// <summary>Where downloaded updates are kept and which exe they replace (tests use a temporary folder).</summary>
    public AppUpdater? Updater { get; init; }
}

/// <summary>Creates and owns the long-lived services: log, config, LAN client, sync engine and test runner.</summary>
public sealed class AppHost : IAsyncDisposable
{
    private readonly HttpClient _http;
    private readonly HttpClient _updateHttp;

    private AppHost(AppHostOptions options)
    {
        ConfigPath = options.ConfigPath;
        LogPath = options.LogPath;
        Log = new MemoryLog(2000, options.LogPath);
        Config = ConfigStore.Load(ConfigPath, out var problem);
        ConfigProblem = problem;
        if (problem is not null)
        {
            Log.Warn("Config", problem);
        }

        Platform = (options.Platform ?? PlatformServices.CreateDefault)(Log);
        Lan = new GoveeLanClient(Log, options.LanOptions);
        ApplyLanScanTargets();
        try
        {
            Lan.Start();
        }
        catch (Exception ex)
        {
            LanProblem = $"Wi-Fi (LAN) control is unavailable: {ex.Message}";
            Log.Error("LAN", LanProblem, ex);
        }

        _http = options.CloudHandler is { } handler
            ? new HttpClient(handler, disposeHandler: false)
            : new HttpClient();
        _http.Timeout = TimeSpan.FromSeconds(20);
        var userAgent = $"Sparkie/{typeof(AppHost).Assembly.GetName().Version?.ToString(3) ?? "1.0.0"}";
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        Cloud = new GoveeCloudClient(_http);

        _updateHttp = options.UpdateHandler is { } updateHandler
            ? new HttpClient(updateHandler, disposeHandler: false)
            : new HttpClient();
        _updateHttp.Timeout = TimeSpan.FromMinutes(5);
        _updateHttp.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        Updates = new GitHubReleaseClient(_updateHttp);
        Updater = options.Updater ?? AppUpdater.CreateDefault();
        Factory = new LightOutputFactory(Lan, Platform.Bluetooth, Log);
        Engine = new SyncEngine(Platform.Capture, Factory, Log, Platform.Timing);
        Tests = new DeviceTestRunner(Factory);
        Log.Info("App", $"Sparkie {typeof(AppHost).Assembly.GetName().Version?.ToString(3)} started. Settings: {ConfigPath}");
    }

    public MemoryLog Log { get; }

    public string ConfigPath { get; }

    public string? LogPath { get; }

    public AppConfig Config { get; }

    public string? ConfigProblem { get; }

    public PlatformServices Platform { get; }

    public GoveeLanClient Lan { get; }

    public string? LanProblem { get; }

    public LightOutputFactory Factory { get; }

    public SyncEngine Engine { get; }

    public DeviceTestRunner Tests { get; }

    /// <summary>Reads light names from the Govee Home app (only when asked, with a key the person pastes).</summary>
    public GoveeCloudClient Cloud { get; }

    public GitHubReleaseClient Updates { get; }

    /// <summary>Keeps downloaded updates and starts the installer that puts one in place of this Sparkie.exe.</summary>
    public AppUpdater Updater { get; }

    public static AppHost Create(AppHostOptions? options = null) => new(options ?? new AppHostOptions());

    /// <summary>Points every scan (discovery, and finding lights whose IP changed) at the extra addresses from the settings.</summary>
    public void ApplyLanScanTargets() =>
        Lan.ExtraScanTargets = Config.ExtraLanAddresses
            .Select(a => IPAddress.TryParse(a.Trim(), out var ip) ? ip : null)
            .OfType<IPAddress>()
            .ToArray();

    public void SaveConfig()
    {
        try
        {
            ConfigStore.Save(Config, ConfigPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error("Config", $"Couldn't save settings to {ConfigPath}", ex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Tests.DisposeAsync().ConfigureAwait(false);
        await Engine.DisposeAsync().ConfigureAwait(false);
        Lan.Dispose();
        _http.Dispose();
        _updateHttp.Dispose();
        Log.Dispose();
    }
}
