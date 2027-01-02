using System.Diagnostics.CodeAnalysis;
using System.Text;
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

    public bool TryFindScene(
        string sku,
        string deviceId,
        string sceneKey,
        string matchKey,
        [NotNullWhen(true)] out GoveeDeviceScene? scene)
    {
        if (string.IsNullOrEmpty(matchKey))
        {
            scene = null;
            return false;
        }

        var key = MakeDeviceKey(sku, deviceId);
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var found))
            {
                GoveeDeviceScene? matchKeyFallback = null;
                foreach (var candidate in found.Scenes)
                {
                    if (!MatchesMatchKey(candidate, matchKey))
                    {
                        continue;
                    }

                    if (string.Equals(candidate.Key, sceneKey, StringComparison.Ordinal))
                    {
                        scene = candidate.Clone();
                        return true;
                    }

                    matchKeyFallback ??= candidate;
                }

                if (matchKeyFallback is not null)
                {
                    scene = matchKeyFallback.Clone();
                    return true;
                }
            }
        }

        scene = null;
        return false;
    }

    private static bool MatchesMatchKey(GoveeDeviceScene candidate, string matchKey)
    {
        var prefix = candidate.Kind switch
        {
            GoveeDeviceSceneKind.BuiltIn => "BuiltIn:",
            GoveeDeviceSceneKind.Diy => "Diy:",
            _ => null,
        };
        if (prefix is not null)
        {
            if (!matchKey.StartsWith(prefix, StringComparison.Ordinal))
            {
                return false;
            }

            var trimmedName = (candidate.Name ?? string.Empty).AsSpan().Trim();
            var expectedName = matchKey.AsSpan(prefix.Length);
            if (Ascii.IsValid(trimmedName) && Ascii.IsValid(expectedName))
            {
                if (trimmedName.Length != expectedName.Length)
                {
                    return false;
                }

                for (var i = 0; i < trimmedName.Length; i++)
                {
                    var c = trimmedName[i];
                    if ((uint)(c - 'a') <= ('z' - 'a'))
                    {
                        c = (char)(c - 32);
                    }

                    if (c != expectedName[i])
                    {
                        return false;
                    }
                }

                return true;
            }
        }

        return string.Equals(candidate.MatchKey, matchKey, StringComparison.Ordinal);
    }

    public void Set(string sku, string deviceId, IReadOnlyList<GoveeDeviceScene> scenes, DateTimeOffset? fetchedUtc = null)
    {
        var normalizedSku = (sku ?? string.Empty).Trim().ToUpperInvariant();
        var normalizedId = (deviceId ?? string.Empty).Trim();
        var key = MakeDeviceKey(normalizedSku, normalizedId);
        var entry = new GoveeDeviceSceneCatalog
        {
            Sku = normalizedSku,
            DeviceId = normalizedId,
            FetchedUtc = fetchedUtc ?? DateTimeOffset.UtcNow,
            Scenes = [.. scenes.Select(static s => s.Clone())],
        };

        GoveeSceneCacheDocument? snapshot;
        lock (_gate)
        {
            _entries[key] = entry;
            snapshot = _cachePath is null ? null : BuildDocumentLocked();
        }

        if (snapshot is not null)
        {
            SaveDocument(snapshot);
        }
    }

    public void Clear()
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

    private GoveeSceneCacheDocument BuildDocumentLocked() => new()
    {
        SchemaVersion = 1,
        Devices = _entries.Values.Select(static e => e.Clone()).ToList(),
    };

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
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
