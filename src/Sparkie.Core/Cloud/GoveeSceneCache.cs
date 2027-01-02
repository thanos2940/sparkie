using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Sparkie.Core.Config;

namespace Sparkie.Core.Cloud;

/// <summary>Cached list of built-in firmware scenes and saved DIY modes for one Govee device.</summary>
public sealed class GoveeDeviceSceneCatalog
{
    public string Sku { get; set; } = string.Empty;

    public string DeviceId { get; set; } = string.Empty;

    public DateTimeOffset FetchedUtc { get; set; }

    public List<GoveeDeviceScene> Scenes { get; set; } = [];

    public GoveeDeviceSceneCatalog Clone() => new()
    {
        Sku = Sku,
        DeviceId = DeviceId,
        FetchedUtc = FetchedUtc,
        Scenes = Scenes.ConvertAll(static s => s.Clone()),
    };
}

/// <summary>Disk serialization envelope for <see cref="GoveeSceneCache"/>.</summary>
public sealed class GoveeSceneCacheDocument
{
    public int SchemaVersion { get; set; } = 1;

    public List<GoveeDeviceSceneCatalog> Devices { get; set; } = [];
}

/// <summary>
/// Caches per-device Govee OpenAPI v2 built-in scenes and DIY modes in memory and on disk so opening the Ambient page
/// does not repeatedly hit Govee rate limits.
/// </summary>
[SuppressMessage(
    "Reliability",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "SemaphoreSlim without AvailableWaitHandle holds no unmanaged resources; FlushAsync completes pending writes before shutdown.")]
public sealed class GoveeSceneCache
{
    public const string CacheFileName = "govee-scenes-cache.json";

    private readonly string? _cachePath;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly Dictionary<string, GoveeDeviceSceneCatalog> _entries = new(StringComparer.OrdinalIgnoreCase);

    private bool _loaded;
    private Task? _loadTask;
    private long _dirtyGeneration;
    private long _persistedGeneration;
    private bool _pendingDelete;
    private bool _writerRunning;
    private Task _activeWriteTask = Task.CompletedTask;

    private long _diskWriteCount;
    private long _snapshotBuildCount;
    private long _snapshotDeviceCloneCount;

    public GoveeSceneCache(string? cachePath = null)
    {
        _cachePath = string.IsNullOrWhiteSpace(cachePath) ? null : cachePath;
        _loaded = _cachePath is null;
    }

    internal bool IsLoaded => Volatile.Read(ref _loaded);

    internal long DiskWriteCount => Volatile.Read(ref _diskWriteCount);

    internal long SnapshotBuildCount => Volatile.Read(ref _snapshotBuildCount);

    internal long SnapshotDeviceCloneCount => Volatile.Read(ref _snapshotDeviceCloneCount);

    public static string MakeDeviceKey(string sku, string deviceId) =>
        $"{(sku ?? string.Empty).Trim().ToUpperInvariant()}|{(deviceId ?? string.Empty).Trim().ToUpperInvariant()}";

    public Task EnsureLoadedAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _loaded))
        {
            return Task.CompletedTask;
        }

        Task loadTask;
        lock (_gate)
        {
            if (_loaded)
            {
                return Task.CompletedTask;
            }

            _loadTask ??= Task.Run(LoadFromDiskCore, CancellationToken.None);
            loadTask = _loadTask;
        }

        return cancellationToken.CanBeCanceled
            ? loadTask.WaitAsync(cancellationToken)
            : loadTask;
    }

    public bool TryGet(string sku, string deviceId, [NotNullWhen(true)] out GoveeDeviceSceneCatalog? catalog)
    {
        EnsureLoadedSync();

        var key = MakeDeviceKey(sku, deviceId);
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var found))
            {
                catalog = found.Clone();
                return true;
            }
        }

        catalog = null;
        return false;
    }

    public void Set(string sku, string deviceId, IReadOnlyList<GoveeDeviceScene> scenes, DateTimeOffset? fetchedUtc = null) =>
        SetMany([(sku, deviceId, scenes)], fetchedUtc);

    public void SetMany(
        IReadOnlyList<(string Sku, string DeviceId, IReadOnlyList<GoveeDeviceScene> Scenes)> entries,
        DateTimeOffset? fetchedUtc = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0)
        {
            return;
        }

        EnsureLoadedSync();
        ApplyEntriesAndScheduleWrite(entries, fetchedUtc);
        FlushAsync().GetAwaiter().GetResult();
    }

    public async Task SetManyAsync(
        IReadOnlyList<(string Sku, string DeviceId, IReadOnlyList<GoveeDeviceScene> Scenes)> entries,
        DateTimeOffset? fetchedUtc = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0)
        {
            return;
        }

        if (!Volatile.Read(ref _loaded))
        {
            await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
        }

        ApplyEntriesAndScheduleWrite(entries, fetchedUtc);
    }

    public void Clear()
    {
        MarkClearedAndScheduleWrite();
        FlushAsync().GetAwaiter().GetResult();
    }

    public Task ClearAsync(CancellationToken cancellationToken = default)
    {
        MarkClearedAndScheduleWrite();
        return FlushAsync(cancellationToken);
    }

    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            Task writeTask;
            lock (_gate)
            {
                if (_persistedGeneration >= _dirtyGeneration && !_writerRunning)
                {
                    return;
                }

                writeTask = ScheduleWriteLocked();
            }

            await writeTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private void ApplyEntriesAndScheduleWrite(
        IReadOnlyList<(string Sku, string DeviceId, IReadOnlyList<GoveeDeviceScene> Scenes)> entries,
        DateTimeOffset? fetchedUtc)
    {
        var timestamp = fetchedUtc ?? DateTimeOffset.UtcNow;
        var prepared = new List<(string Key, GoveeDeviceSceneCatalog Catalog)>(entries.Count);
        for (var i = 0; i < entries.Count; i++)
        {
            var (sku, deviceId, scenes) = entries[i];
            var normalizedSku = (sku ?? string.Empty).Trim().ToUpperInvariant();
            var normalizedId = (deviceId ?? string.Empty).Trim();
            var key = MakeDeviceKey(normalizedSku, normalizedId);
            var catalog = new GoveeDeviceSceneCatalog
            {
                Sku = normalizedSku,
                DeviceId = normalizedId,
                FetchedUtc = timestamp,
                Scenes = [.. scenes.Select(static s => s.Clone())],
            };
            prepared.Add((key, catalog));
        }

        lock (_gate)
        {
            for (var i = 0; i < prepared.Count; i++)
            {
                var (key, catalog) = prepared[i];
                _entries[key] = catalog;
            }

            _pendingDelete = false;
            _dirtyGeneration++;
            _ = ScheduleWriteLocked();
        }
    }

    private void MarkClearedAndScheduleWrite()
    {
        lock (_gate)
        {
            _entries.Clear();
            Volatile.Write(ref _loaded, true);
            _pendingDelete = true;
            _dirtyGeneration++;
            _ = ScheduleWriteLocked();
        }
    }

    private Task ScheduleWriteLocked()
    {
        if (_cachePath is null)
        {
            _persistedGeneration = _dirtyGeneration;
            _pendingDelete = false;
            return Task.CompletedTask;
        }

        if (!_writerRunning)
        {
            _writerRunning = true;
            _activeWriteTask = Task.Run(DrainWritesAsync);
        }

        return _activeWriteTask;
    }

    private async Task DrainWritesAsync()
    {
        await _writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            while (true)
            {
                long targetGeneration;
                bool deleteFile;
                GoveeSceneCacheDocument? snapshot;

                lock (_gate)
                {
                    if (_persistedGeneration >= _dirtyGeneration)
                    {
                        _writerRunning = false;
                        return;
                    }

                    targetGeneration = _dirtyGeneration;
                    deleteFile = _pendingDelete;
                    snapshot = deleteFile ? null : BuildDocumentLocked();
                }

                if (deleteFile)
                {
                    DeleteCacheFile();
                }
                else if (snapshot is not null)
                {
                    SaveDocument(snapshot);
                }

                lock (_gate)
                {
                    if (targetGeneration > _persistedGeneration)
                    {
                        _persistedGeneration = targetGeneration;
                    }

                    if (_persistedGeneration >= _dirtyGeneration)
                    {
                        _writerRunning = false;
                        return;
                    }
                }
            }
        }
        finally
        {
            lock (_gate)
            {
                if (_writerRunning && _persistedGeneration >= _dirtyGeneration)
                {
                    _writerRunning = false;
                }
            }

            _writeGate.Release();
        }
    }

    private void EnsureLoadedSync()
    {
        if (Volatile.Read(ref _loaded))
        {
            return;
        }

        Task? inFlight;
        TaskCompletionSource? ownLoad = null;
        lock (_gate)
        {
            if (_loaded)
            {
                return;
            }

            if (_loadTask is not null)
            {
                inFlight = _loadTask;
            }
            else
            {
                ownLoad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _loadTask = ownLoad.Task;
                inFlight = null;
            }
        }

        if (inFlight is not null)
        {
            inFlight.GetAwaiter().GetResult();
            return;
        }

        try
        {
            LoadFromDiskCore();
        }
        finally
        {
            ownLoad!.TrySetResult();
        }
    }

    private void LoadFromDiskCore()
    {
        try
        {
            if (_cachePath is null || !File.Exists(_cachePath))
            {
                return;
            }

            var json = File.ReadAllText(_cachePath);
            var doc = JsonSerializer.Deserialize(json, SparkieJsonContext.Default.GoveeSceneCacheDocument);
            if (doc?.Devices is null)
            {
                return;
            }

            lock (_gate)
            {
                if (_loaded)
                {
                    return;
                }

                foreach (var entry in doc.Devices)
                {
                    if (entry is null || string.IsNullOrWhiteSpace(entry.Sku) || string.IsNullOrWhiteSpace(entry.DeviceId))
                    {
                        continue;
                    }

                    entry.Scenes ??= [];
                    entry.Scenes.RemoveAll(static s => s is null || string.IsNullOrWhiteSpace(s.Name));
                    var key = MakeDeviceKey(entry.Sku, entry.DeviceId);
                    _entries.TryAdd(key, entry);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
        }
        finally
        {
            lock (_gate)
            {
                Volatile.Write(ref _loaded, true);
            }
        }
    }

    private GoveeSceneCacheDocument BuildDocumentLocked()
    {
        var devices = new List<GoveeDeviceSceneCatalog>(_entries.Count);
        foreach (var entry in _entries.Values)
        {
            devices.Add(entry.Clone());
        }

        Interlocked.Increment(ref _snapshotBuildCount);
        Interlocked.Add(ref _snapshotDeviceCloneCount, devices.Count);

        return new GoveeSceneCacheDocument
        {
            SchemaVersion = 1,
            Devices = devices,
        };
    }

    private void SaveDocument(GoveeSceneCacheDocument document)
    {
        if (_cachePath is null)
        {
            return;
        }

        try
        {
            var dir = Path.GetDirectoryName(_cachePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var temp = _cachePath + ".tmp";
            var json = JsonSerializer.Serialize(document, SparkieJsonContext.Default.GoveeSceneCacheDocument);
            File.WriteAllText(temp, json);
            File.Move(temp, _cachePath, overwrite: true);
            Interlocked.Increment(ref _diskWriteCount);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void DeleteCacheFile()
    {
        if (_cachePath is null || !File.Exists(_cachePath))
        {
            return;
        }

        try
        {
            File.Delete(_cachePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
