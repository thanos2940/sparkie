using System.Globalization;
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
    public const int MaxImportBackups = 5;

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

    private string? _goveeApiKey;
    private bool _goveeApiKeyLoaded;

    /// <summary>The saved Govee API key, or null. Read from <see cref="Secrets"/> once: views ask for it often.</summary>
    public string? GoveeApiKey
    {
        get
        {
            if (!_goveeApiKeyLoaded)
            {
                var saved = Secrets.Load(ISecretStore.GoveeApiKeyName);
                _goveeApiKey = string.IsNullOrWhiteSpace(saved) ? null : saved;
                _goveeApiKeyLoaded = true;
            }

            return _goveeApiKey;
        }
    }

    /// <exception cref="GoveeCloudException">Windows or the disk refused to store the key.</exception>
    public void SaveGoveeApiKey(string key)
    {
        try
        {
            Secrets.Save(ISecretStore.GoveeApiKeyName, key);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or System.Security.Cryptography.CryptographicException)
        {
            Log.Warn("Govee", "Couldn't save the API key", ex);
            throw new GoveeCloudException($"Govee accepted the key, but it couldn't be saved on this PC: {ex.Message}", ex);
        }

        _goveeApiKeyLoaded = false;
    }

    /// <summary>Forgets the saved key and the scene lists read with it.</summary>
    public void ClearGoveeApiKey()
    {
        Secrets.Delete(ISecretStore.GoveeApiKeyName);
        SceneCache.Clear();
        _goveeApiKeyLoaded = false;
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

    /// <summary>Path to the legacy backup file written before importing settings (<c>config.json.bak</c>).</summary>
    public string BackupConfigPath => ConfigPath + ".bak";

    /// <summary>Path to the most recent pre-import backup file (timestamped <c>config.backup-*.json</c>, or legacy <c>config.json.bak</c>), if any.</summary>
    public string? LatestBackupConfigPath => FindLatestBackupPath();

    /// <summary>Returns true when a latest pre-import backup exists and contains a valid Sparkie config.</summary>
    public bool HasValidBackupConfig() =>
        FindLatestBackupPath() is { } backupPath && ConfigStore.TryLoadForImport(backupPath, out _, out _);

    /// <summary>
    /// Validates <paramref name="sourcePath"/>, saves a rotating timestamped backup of the active config, writes the
    /// imported settings atomically, replaces <see cref="Config"/>, and updates LAN scan targets.
    /// </summary>
    public bool ImportConfig(string sourcePath, out string? backupPath, out string? error)
    {
        backupPath = null;
        if (!ConfigStore.TryLoadForImport(sourcePath, out var imported, out error))
        {
            return false;
        }

        return ImportConfig(imported, sourcePath, out backupPath, out error);
    }

    /// <summary>
    /// Saves a rotating timestamped backup of the active config, writes <paramref name="imported"/> atomically,
    /// replaces <see cref="Config"/>, and updates LAN scan targets.
    /// </summary>
    public bool ImportConfig(AppConfig imported, string sourceLabel, out string? backupPath, out string? error)
    {
        ArgumentNullException.ThrowIfNull(imported);
        backupPath = null;

        var copy = imported.Clone();
        lock (_saveGate)
        {
            try
            {
                if (File.Exists(ConfigPath))
                {
                    backupPath = CreateTimestampedBackup(ConfigPath);
                    PruneOldBackups(ConfigPath, MaxImportBackups);
                }

                ConfigStore.Save(copy, ConfigPath);
                Config = copy;
                ApplyLanScanTargets();
                LastConfigSaveError = null;
                error = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                Log.Error("Config", $"Couldn't import settings from {sourceLabel}", ex);
                error = $"Couldn't import settings: {FileErrorText.Describe(ex)}";
                return false;
            }
        }

        Log.Info("Config", backupPath is not null
            ? $"Imported settings from {sourceLabel} (previous settings backed up to {backupPath})"
            : $"Imported settings from {sourceLabel}");
        ConfigSaveResult?.Invoke(null);
        return true;
    }

    /// <summary>
    /// Restores a previously captured <see cref="AppConfig"/> snapshot atomically without creating a new backup file,
    /// replaces <see cref="Config"/>, and updates LAN scan targets.
    /// </summary>
    public bool RestoreConfig(AppConfig snapshot, out string? error)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var copy = snapshot.Clone();
        lock (_saveGate)
        {
            try
            {
                ConfigStore.Save(copy, ConfigPath);
                Config = copy;
                ApplyLanScanTargets();
                LastConfigSaveError = null;
                error = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                Log.Error("Config", "Couldn't restore previous settings", ex);
                error = $"Couldn't restore previous settings: {FileErrorText.Describe(ex)}";
                return false;
            }
        }

        Log.Info("Config", "Restored previous settings after import undo.");
        ConfigSaveResult?.Invoke(null);
        return true;
    }

    /// <summary>
    /// Validates the most recent pre-import backup (timestamped <c>config.backup-*.json</c> or legacy
    /// <see cref="BackupConfigPath"/>), preserves the current active config in a temporary snapshot, restores
    /// the backup atomically into <see cref="ConfigPath"/>, replaces the backup file with the pre-restore
    /// snapshot so the restore can be reversed, replaces
    /// <see cref="Config"/>, and updates LAN scan targets.
    /// </summary>
    public bool RestoreBackupConfig(out string? error)
    {
        var backupPath = FindLatestBackupPath();
        if (backupPath is null || !File.Exists(backupPath))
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

    private string? FindLatestBackupPath()
    {
        var directory = Path.GetDirectoryName(ConfigPath);
        if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
        {
            var baseName = Path.GetFileNameWithoutExtension(ConfigPath);
            var prefix = $"{baseName}.backup-";
            var latestTimestamped = Directory.GetFiles(directory, $"{prefix}*.json")
                .OrderByDescending(path => ParseBackupOrderKey(path, prefix))
                .FirstOrDefault();
            if (latestTimestamped is not null)
            {
                return latestTimestamped;
            }
        }

        return File.Exists(BackupConfigPath) ? BackupConfigPath : null;
    }

    private static string CreateTimestampedBackup(string configPath)
    {
        var directory = Path.GetDirectoryName(configPath) ?? ".";
        var baseName = Path.GetFileNameWithoutExtension(configPath);
        var prefix = $"{baseName}.backup-";
        var timestamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);

        var maxExistingSuffix = -1;
        if (Directory.Exists(directory))
        {
            foreach (var existing in Directory.GetFiles(directory, $"{prefix}{timestamp}*.json"))
            {
                var key = ParseBackupOrderKey(existing, prefix);
                if (string.Equals(key.Timestamp, timestamp, StringComparison.OrdinalIgnoreCase) &&
                    key.Suffix > maxExistingSuffix)
                {
                    maxExistingSuffix = key.Suffix;
                }
            }
        }

        var nextSuffix = maxExistingSuffix + 1;
        var candidate = nextSuffix == 0
            ? Path.Combine(directory, $"{prefix}{timestamp}.json")
            : Path.Combine(directory, $"{prefix}{timestamp}-{nextSuffix:D2}.json");

        while (File.Exists(candidate))
        {
            nextSuffix++;
            candidate = Path.Combine(directory, $"{prefix}{timestamp}-{nextSuffix:D2}.json");
        }

        File.Copy(configPath, candidate, overwrite: false);
        return candidate;
    }

    private void PruneOldBackups(string configPath, int maxCount)
    {
        var directory = Path.GetDirectoryName(configPath);
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
        {
            return;
        }

        var baseName = Path.GetFileNameWithoutExtension(configPath);
        var prefix = $"{baseName}.backup-";
        var backups = Directory.GetFiles(directory, $"{prefix}*.json")
            .OrderByDescending(path => ParseBackupOrderKey(path, prefix))
            .ToList();

        for (var i = maxCount; i < backups.Count; i++)
        {
            try
            {
                File.Delete(backups[i]);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn("Config", $"Couldn't remove old backup {backups[i]}: {ex.Message}");
            }
        }
    }

    private static (string Timestamp, int Suffix) ParseBackupOrderKey(string path, string prefix)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        var remainder = stem.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? stem[prefix.Length..]
            : stem;

        // Expected formats: "YYYYMMDD-HHMMSS" or "YYYYMMDD-HHMMSS-NN"
        var parts = remainder.Split('-');
        if (parts.Length >= 3 && int.TryParse(parts[^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var suffix))
        {
            var timestamp = string.Join('-', parts, 0, parts.Length - 1);
            return (timestamp, suffix);
        }

        return (remainder, 0);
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
        Telemetry.Dispose();
        Lan.Dispose();
        _http.Dispose();
        _updateHttp.Dispose();
        Log.Dispose();
    }
}
