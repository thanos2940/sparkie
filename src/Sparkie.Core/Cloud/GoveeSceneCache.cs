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
public sealed class GoveeSceneCache
{
    public const string CacheFileName = "govee-scenes-cache.json";

    private readonly string? _cachePath;
    private readonly Lock _gate = new();
    private readonly Lock _fileGate = new();
    private readonly Dictionary<string, GoveeDeviceSceneCatalog> _entries = new(StringComparer.OrdinalIgnoreCase);

    public GoveeSceneCache(string? cachePath = null)
    {
        _cachePath = string.IsNullOrWhiteSpace(cachePath) ? null : cachePath;
        LoadFromDisk();
    }

    public static string MakeDeviceKey(string sku, string deviceId) =>
        $"{(sku ?? string.Empty).Trim().ToUpperInvariant()}|{(deviceId ?? string.Empty).Trim().ToUpperInvariant()}";

    public bool TryGet(string sku, string deviceId, [NotNullWhen(true)] out GoveeDeviceSceneCatalog? catalog)
    {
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

    public void Set(string sku, string deviceId, IReadOnlyList<GoveeDeviceScene> scenes, DateTimeOffset? fetchedUtc = null)
    {
        var (key, entry) = CreateEntry(sku, deviceId, scenes, fetchedUtc ?? DateTimeOffset.UtcNow);
        lock (_gate)
        {
            _entries[key] = entry;
        }

        PersistSnapshot();
    }

    public void SetRange(
        IEnumerable<(string Sku, string DeviceId, IReadOnlyList<GoveeDeviceScene> Scenes)> entries,
        DateTimeOffset? fetchedUtc = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var timestamp = fetchedUtc ?? DateTimeOffset.UtcNow;
        var prepared = new List<(string Key, GoveeDeviceSceneCatalog Entry)>();
        foreach (var (sku, deviceId, scenes) in entries)
        {
            prepared.Add(CreateEntry(sku, deviceId, scenes, timestamp));
        }

        if (prepared.Count == 0)
        {
            return;
        }

        lock (_gate)
        {
            foreach (var (key, entry) in prepared)
            {
                _entries[key] = entry;
            }
        }

        PersistSnapshot();
    }

    public void Clear()
    {
        lock (_fileGate)
        {
            lock (_gate)
            {
                _entries.Clear();
            }

            if (_cachePath is not null && File.Exists(_cachePath))
            {
                try
                {
                    File.Delete(_cachePath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
    }

    private void LoadFromDisk()
    {
        if (_cachePath is null || !File.Exists(_cachePath))
        {
            return;
        }

        try
        {
            var json = File.ReadAllText(_cachePath);
            var doc = JsonSerializer.Deserialize(json, SparkieJsonContext.Default.GoveeSceneCacheDocument);
            if (doc?.Devices is null)
            {
                return;
            }

            lock (_gate)
            {
                _entries.Clear();
                foreach (var entry in doc.Devices)
                {
                    if (entry is null || string.IsNullOrWhiteSpace(entry.Sku) || string.IsNullOrWhiteSpace(entry.DeviceId))
                    {
                        continue;
                    }

                    entry.Scenes ??= [];
                    entry.Scenes.RemoveAll(static s => s is null || string.IsNullOrWhiteSpace(s.Name));
                    _entries[MakeDeviceKey(entry.Sku, entry.DeviceId)] = entry;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
        }
    }

    private static (string Key, GoveeDeviceSceneCatalog Entry) CreateEntry(
        string sku,
        string deviceId,
        IReadOnlyList<GoveeDeviceScene> scenes,
        DateTimeOffset fetchedUtc)
    {
        var normalizedSku = (sku ?? string.Empty).Trim().ToUpperInvariant();
        var normalizedId = (deviceId ?? string.Empty).Trim();
        var key = MakeDeviceKey(normalizedSku, normalizedId);
        var entry = new GoveeDeviceSceneCatalog
        {
            Sku = normalizedSku,
            DeviceId = normalizedId,
            FetchedUtc = fetchedUtc,
            Scenes = [.. scenes.Select(static s => s.Clone())],
        };
        return (key, entry);
    }

    private void PersistSnapshot()
    {
        if (_cachePath is null)
        {
            return;
        }

        lock (_fileGate)
        {
            GoveeSceneCacheDocument snapshot;
            lock (_gate)
            {
                snapshot = BuildDocumentLocked();
            }

            SaveDocumentLocked(snapshot);
        }
    }

    private GoveeSceneCacheDocument BuildDocumentLocked() => new()
    {
        SchemaVersion = 1,
        Devices = _entries.Values.Select(static e => e.Clone()).ToList(),
    };

    private void SaveDocumentLocked(GoveeSceneCacheDocument document)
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
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
