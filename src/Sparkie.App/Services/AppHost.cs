using System.Net;
using Sparkie.Core.Cloud;
using Sparkie.Core.Config;
using Sparkie.Core.Engine;
using Sparkie.Core.Lan;
using Sparkie.Core.Logging;
using Sparkie.Core.Telemetry;
using Sparkie.Core.Updates;

namespace Sparkie.App.Services;

public sealed class AppHostOptions
{
    public string ConfigPath { get; init; } = ConfigStore.DefaultPath;

    public string? LogPath { get; init; } = Path.Combine(ConfigStore.DefaultDirectory, ConfigStore.LogFileName);

    public ConfigDirectorySource ConfigSource { get; init; } = ConfigDirectorySource.Default;

    public string? ConfigResolutionWarning { get; init; }

    public GoveeLanOptions? LanOptions { get; init; }

    /// <summary>Overrides the platform services (tests use the portable capture provider and fake Bluetooth).</summary>
    public Func<ILog, PlatformServices>? Platform { get; init; }

    /// <summary>Times the pause before recovering from system events (tests).</summary>
    public TimeProvider? LifecycleTimeProvider { get; init; }

    /// <summary>Answers requests to Govee's cloud in place of the internet (tests).</summary>
    public HttpMessageHandler? CloudHandler { get; init; }

    /// <summary>Answers requests to GitHub Releases in place of the internet (tests).</summary>
    public HttpMessageHandler? UpdateHandler { get; init; }

    /// <summary>Where downloaded updates are kept and which exe they replace (tests use a temporary folder).</summary>
    public AppUpdater? Updater { get; init; }

    /// <summary>Optional secret store override (tests use <see cref="InMemorySecretStore"/>).</summary>
    public ISecretStore? SecretStore { get; init; }

    /// <summary>Optional disk path override for the Govee scene catalog cache (null: next to the settings).</summary>
    public string? SceneCachePath { get; init; }

    public static AppHostOptions FromResolution(ConfigDirectoryResolution resolution)
    {
        ArgumentNullException.ThrowIfNull(resolution);
        return new AppHostOptions
        {
            ConfigPath = resolution.ConfigPath,
            LogPath = resolution.LogPath,
            ConfigSource = resolution.Source,
            ConfigResolutionWarning = resolution.Warning,
        };
    }
}

/// <summary>Creates and owns the long-lived services: log, config, LAN client, sync engine and test runner.</summary>
public sealed class AppHost : IAsyncDisposable
{
    private readonly HttpClient _http;
    private readonly HttpClient _updateHttp;
    private readonly CaptureRecoveryCoordinator? _captureRecovery;
    private readonly Lock _saveGate = new();

    internal Lock SaveGate => _saveGate;

    private AppHost(AppHostOptions options)
    {
        ConfigPath = options.ConfigPath;
        LogPath = options.LogPath;
        ConfigSource = options.ConfigSource;
        Log = new MemoryLog(2000, options.LogPath);
        Config = ConfigStore.Load(ConfigPath, out var problem);
        if (!string.IsNullOrWhiteSpace(options.ConfigResolutionWarning))
        {
            Log.Warn("Config", options.ConfigResolutionWarning);
            problem = string.IsNullOrWhiteSpace(problem)
                ? options.ConfigResolutionWarning
                : $"{options.ConfigResolutionWarning} {problem}";
        }

        ConfigProblem = problem;
        if (problem is not null && !string.Equals(problem, options.ConfigResolutionWarning, StringComparison.Ordinal))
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

        var configDir = Path.GetDirectoryName(ConfigPath);
        if (string.IsNullOrWhiteSpace(configDir))
        {
            configDir = ConfigStore.DefaultDirectory;
        }

        Secrets = options.SecretStore ?? PlatformServices.CreateSecretStore(configDir);
        var cachePath = options.SceneCachePath ?? Path.Combine(configDir, GoveeSceneCache.CacheFileName);
        SceneCache = new GoveeSceneCache(cachePath);

        _updateHttp = options.UpdateHandler is { } updateHandler
            ? new HttpClient(updateHandler, disposeHandler: false)
            : new HttpClient();
        _updateHttp.Timeout = TimeSpan.FromMinutes(5);
        _updateHttp.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        Updates = new GitHubReleaseClient(_updateHttp);
        Updater = options.Updater ?? AppUpdater.CreateDefault();
        Telemetry = Platform.Telemetry ?? NullHardwareTelemetryProvider.Instance;
        Factory = new LightOutputFactory(Lan, Platform.Bluetooth, Log);
        Engine = new SyncEngine(Platform.Capture, Factory, Log, Platform.Timing, Telemetry);
        if (Platform.Lifecycle is { } lifecycle)
        {
            _captureRecovery = new CaptureRecoveryCoordinator(lifecycle, OnSystemSettled, Log, options.LifecycleTimeProvider);
        }

        Tests = new DeviceTestRunner(Factory);
        Log.Info("App", $"Sparkie {typeof(AppHost).Assembly.GetName().Version?.ToString(3)} started. Settings: {ConfigPath}");
    }

    public MemoryLog Log { get; }

    public string ConfigPath { get; }

    public string? LogPath { get; }

    public ConfigDirectorySource ConfigSource { get; }

    public bool IsPortableConfig => ConfigSource is ConfigDirectorySource.PortableMarker or ConfigDirectorySource.SiblingConfig;

    public AppConfig Config { get; private set; }

    public string? ConfigProblem { get; }

    public PlatformServices Platform { get; }

    public IHardwareTelemetryProvider Telemetry { get; }

    public GoveeLanClient Lan { get; }

    public string? LanProblem { get; }

    public LightOutputFactory Factory { get; }

    public SyncEngine Engine { get; }

    public DeviceTestRunner Tests { get; }

    /// <summary>Reads light names and native device scenes from Govee OpenAPI v2.</summary>
    public GoveeCloudClient Cloud { get; }

    /// <summary>OS-protected storage for the optional Govee API key (never written to config.json).</summary>
    public ISecretStore Secrets { get; }

    private readonly SemaphoreSlim _secretGate = new(1, 1);
    private string? _goveeApiKey;
    private bool _goveeApiKeyLoaded;

    /// <summary>The saved Govee API key, or null. Read from <see cref="Secrets"/> once: views ask for it often.</summary>
    public string? GoveeApiKey
    {
        get
        {
            if (Volatile.Read(ref _goveeApiKeyLoaded))
            {
                return Volatile.Read(ref _goveeApiKey);
            }

            _secretGate.Wait();
            try
            {
                if (!Volatile.Read(ref _goveeApiKeyLoaded))
                {
                    var saved = Secrets.Load(ISecretStore.GoveeApiKeyName);
                    Volatile.Write(ref _goveeApiKey, string.IsNullOrWhiteSpace(saved) ? null : saved.Trim());
                    Volatile.Write(ref _goveeApiKeyLoaded, true);
                }

                return Volatile.Read(ref _goveeApiKey);
            }
            finally
            {
                _secretGate.Release();
            }
        }
    }

    /// <summary>Reads the saved Govee API key off the calling thread and caches it in memory.</summary>
    public async Task<string?> GetGoveeApiKeyAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _goveeApiKeyLoaded))
        {
            return Volatile.Read(ref _goveeApiKey);
        }

        await _secretGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!Volatile.Read(ref _goveeApiKeyLoaded))
            {
                var saved = await Task.Run(() => Secrets.Load(ISecretStore.GoveeApiKeyName), cancellationToken).ConfigureAwait(false);
                Volatile.Write(ref _goveeApiKey, string.IsNullOrWhiteSpace(saved) ? null : saved.Trim());
                Volatile.Write(ref _goveeApiKeyLoaded, true);
            }

            return Volatile.Read(ref _goveeApiKey);
        }
        finally
        {
            _secretGate.Release();
        }
    }

    /// <exception cref="GoveeCloudException">Windows or the disk refused to store the key.</exception>
    public void SaveGoveeApiKey(string key)
    {
        var trimmed = (key ?? string.Empty).Trim();
        _secretGate.Wait();
        try
        {
            try
            {
                Secrets.Save(ISecretStore.GoveeApiKeyName, trimmed);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or System.Security.Cryptography.CryptographicException)
            {
                Log.Warn("Govee", "Couldn't save the API key", ex);
                throw new GoveeCloudException($"Govee accepted the key, but it couldn't be saved on this PC: {ex.Message}", ex);
            }

            Volatile.Write(ref _goveeApiKey, trimmed.Length == 0 ? null : trimmed);
            Volatile.Write(ref _goveeApiKeyLoaded, true);
        }
        finally
        {
            _secretGate.Release();
        }
    }

    /// <exception cref="GoveeCloudException">Windows or the disk refused to store the key.</exception>
    public async Task SaveGoveeApiKeyAsync(string key, CancellationToken cancellationToken = default)
    {
        var trimmed = (key ?? string.Empty).Trim();
        await _secretGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            try
            {
                await Task.Run(() => Secrets.Save(ISecretStore.GoveeApiKeyName, trimmed), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or System.Security.Cryptography.CryptographicException)
            {
                Log.Warn("Govee", "Couldn't save the API key", ex);
                throw new GoveeCloudException($"Govee accepted the key, but it couldn't be saved on this PC: {ex.Message}", ex);
            }

            Volatile.Write(ref _goveeApiKey, trimmed.Length == 0 ? null : trimmed);
            Volatile.Write(ref _goveeApiKeyLoaded, true);
        }
        finally
        {
            _secretGate.Release();
        }
    }

    /// <summary>Forgets the saved key and the scene lists read with it.</summary>
    public void ClearGoveeApiKey()
    {
        _secretGate.Wait();
        try
        {
            Secrets.Delete(ISecretStore.GoveeApiKeyName);
            SceneCache.Clear();
            Volatile.Write(ref _goveeApiKey, null);
            Volatile.Write(ref _goveeApiKeyLoaded, true);
        }
        finally
        {
            _secretGate.Release();
        }
    }

    /// <summary>Forgets the saved key and the scene lists read with it off the calling thread.</summary>
    public async Task ClearGoveeApiKeyAsync(CancellationToken cancellationToken = default)
    {
        await _secretGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.Run(() => Secrets.Delete(ISecretStore.GoveeApiKeyName), cancellationToken).ConfigureAwait(false);
            await SceneCache.ClearAsync(cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _goveeApiKey, null);
            Volatile.Write(ref _goveeApiKeyLoaded, true);
        }
        finally
        {
            _secretGate.Release();
        }
    }

    /// <summary>Memory and disk cache for per-device Govee firmware scenes and saved DIY modes.</summary>
    public GoveeSceneCache SceneCache { get; }

    public GitHubReleaseClient Updates { get; }

    /// <summary>Keeps downloaded updates and starts the installer that puts one in place of this Sparkie.exe.</summary>
    public AppUpdater Updater { get; }

    /// <summary>Raised on a background thread once the displays have settled after one was connected, removed or changed.</summary>
    public event Action? DisplaysChanged;

    private void OnSystemSettled(bool displaysChanged)
    {
        Log.Debug("System", displaysChanged ? "Displays changed; refreshing screen capture." : "PC woke up or was unlocked; checking screen capture.");
        Engine.RecoverCapture(displaysChanged);
        if (displaysChanged)
        {
            DisplaysChanged?.Invoke();
        }
    }

    public static AppHost Create(AppHostOptions? options = null) => new(options ?? new AppHostOptions());

    /// <summary>Points every scan (discovery, and finding lights whose IP changed) at the extra addresses from the settings.</summary>
    public void ApplyLanScanTargets() =>
        Lan.ExtraScanTargets = Config.ExtraLanAddresses
            .Select(a => IPAddress.TryParse(a.Trim(), out var ip) ? ip : null)
            .OfType<IPAddress>()
            .ToArray();

    /// <summary>Error from the most recent <see cref="SaveConfig()"/> attempt, or null if the last save succeeded.</summary>
    public string? LastConfigSaveError
    {
        get => Volatile.Read(ref _lastConfigSaveError);
        private set => Volatile.Write(ref _lastConfigSaveError, value);
    }

    private string? _lastConfigSaveError;

    /// <summary>Raised after every <see cref="SaveConfig()"/> attempt: null on success, or the error message on failure.</summary>
    public event Action<string?>? ConfigSaveResult;

    public bool SaveConfig() => SaveConfig(out _);

    public bool SaveConfig(out string? error) => SaveConfigSnapshot(Config.Clone(), out error);

    internal bool SaveConfigSnapshot(AppConfig snapshot, out string? error)
    {
        bool succeeded;
        lock (_saveGate)
        {
            try
            {
                ConfigStore.Save(snapshot, ConfigPath);
                error = null;
                succeeded = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Error("Config", $"Couldn't save settings to {ConfigPath}", ex);
                error = $"Couldn't save settings to {ConfigPath}: {ex.Message}";
                succeeded = false;
            }

            LastConfigSaveError = error;
        }

        ConfigSaveResult?.Invoke(error);
        return succeeded;
    }

    /// <summary>Exports a validated settings snapshot atomically to <paramref name="destinationPath"/>.</summary>
    public bool ExportConfig(string destinationPath, AppConfig? snapshot, out string? error)
    {
        if (string.IsNullOrWhiteSpace(destinationPath))
        {
            error = "No export file path was selected.";
            return false;
        }

        lock (_saveGate)
        {
            try
            {
                ConfigStore.Save(snapshot ?? Config.Clone(), destinationPath);
                error = null;
                Log.Info("Config", $"Exported settings to {destinationPath}");
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                Log.Error("Config", $"Couldn't export settings to {destinationPath}", ex);
                error = $"Couldn't export settings to {Path.GetFileName(destinationPath)}: {FileErrorText.Describe(ex)}";
                return false;
            }
        }
    }

    /// <summary>Path to the backup file written before importing settings (<c>config.json.bak</c>).</summary>
    public string BackupConfigPath => ConfigPath + ".bak";

    /// <summary>Returns true when <see cref="BackupConfigPath"/> exists and contains a valid Sparkie config.</summary>
    public bool HasValidBackupConfig() =>
        ConfigStore.TryLoadForImport(BackupConfigPath, out _, out _);

    /// <summary>
    /// Validates <paramref name="sourcePath"/>, backs up the active config to <c>config.json.bak</c>, writes the
    /// imported settings atomically, replaces <see cref="Config"/>, and updates LAN scan targets.
    /// </summary>
    public bool ImportConfig(string sourcePath, out string? backupPath, out string? error)
    {
        backupPath = null;
        if (!ConfigStore.TryLoadForImport(sourcePath, out var imported, out error))
        {
            return false;
        }

        lock (_saveGate)
        {
            try
            {
                if (File.Exists(ConfigPath))
                {
                    var bak = BackupConfigPath;
                    File.Copy(ConfigPath, bak, overwrite: true);
                    backupPath = bak;
                }

                ConfigStore.Save(imported, ConfigPath);
                Config = imported;
                ApplyLanScanTargets();
                LastConfigSaveError = null;
                error = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                Log.Error("Config", $"Couldn't import settings from {sourcePath}", ex);
                error = $"Couldn't import settings: {FileErrorText.Describe(ex)}";
                return false;
            }
        }

        Log.Info("Config", backupPath is not null
            ? $"Imported settings from {sourcePath} (previous settings backed up to {backupPath})"
            : $"Imported settings from {sourcePath}");
        ConfigSaveResult?.Invoke(null);
        return true;
    }

    /// <summary>
    /// Validates <see cref="BackupConfigPath"/> (<c>config.json.bak</c>), preserves the current active config in a
    /// temporary snapshot, restores the backup atomically into <see cref="ConfigPath"/>, replaces
    /// <see cref="BackupConfigPath"/> with the pre-restore snapshot so the restore can be reversed, replaces
    /// <see cref="Config"/>, and updates LAN scan targets.
    /// </summary>
    public bool RestoreBackupConfig(out string? error)
    {
        var backupPath = BackupConfigPath;
        if (!File.Exists(backupPath))
        {
            error = "No previous settings backup was found.";
            return false;
        }

        if (!ConfigStore.TryLoadForImport(backupPath, out var restored, out error))
        {
            error = $"Previous settings backup is invalid: {error}";
            return false;
        }

        lock (_saveGate)
        {
            string? rollbackTempPath = null;
            try
            {
                if (File.Exists(ConfigPath))
                {
                    rollbackTempPath = backupPath + ".rollback.tmp";
                    File.Copy(ConfigPath, rollbackTempPath, overwrite: true);
                }

                ConfigStore.Save(restored, ConfigPath);

                if (rollbackTempPath is not null)
                {
                    try
                    {
                        File.Move(rollbackTempPath, backupPath, overwrite: true);
                        rollbackTempPath = null;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Log.Warn("Config", $"Restored settings from {backupPath}, but couldn't save rollback backup", ex);
                    }
                }

                Config = restored;
                ApplyLanScanTargets();
                LastConfigSaveError = null;
                error = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                Log.Error("Config", $"Couldn't restore settings from {backupPath}", ex);
                error = $"Couldn't restore previous settings: {FileErrorText.Describe(ex)}";
                return false;
            }
            finally
            {
                if (rollbackTempPath is not null)
                {
                    TryDeleteFile(rollbackTempPath);
                }
            }
        }

        Log.Info("Config", $"Restored previous settings from {backupPath}");
        ConfigSaveResult?.Invoke(null);
        return true;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup of temporary rollback file.
        }
    }

    public async ValueTask DisposeAsync()
    {
        _captureRecovery?.Dispose();
        Platform.Lifecycle?.Dispose();
        await Tests.DisposeAsync().ConfigureAwait(false);
        await Engine.DisposeAsync().ConfigureAwait(false);
        try
        {
            using var flushCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await SceneCache.FlushAsync(flushCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Best-effort bounded flush within the app shutdown budget.
        }

        Telemetry.Dispose();
        Lan.Dispose();
        _http.Dispose();
        _updateHttp.Dispose();
        Log.Dispose();
        _secretGate.Dispose();
    }
}
