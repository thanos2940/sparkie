using System.Text.Json;
using System.Text.RegularExpressions;
using Sparkie.Core.Config;
using Sparkie.Core.Layout;

namespace Sparkie.Core.Devices;

/// <summary>Starting-point defaults for models with community-reported details. Always verify with the segment test.</summary>
public sealed record ModelInfo(
    string Sku,
    string Name,
    int? Segments,
    LanStreamMode? LanMode,
    BleStreamMode? BleMode,
    string Notes,
    int RazerStartDelayMs = 100,
    DeviceShapeKind Shape = DeviceShapeKind.Auto,
    int? BleSegments = null,
    int? BleMaxFps = null,
    int? BlePacketsPerSecond = null);

public static partial class ModelCatalog
{
    private const string EmbeddedResourceName = "Sparkie.Core.Devices.models.json";

    private static readonly SparkieJsonContext CatalogJsonContext = new(new JsonSerializerOptions(ConfigStore.JsonOptions)
    {
        PropertyNameCaseInsensitive = true,
        TypeInfoResolver = null,
    });

    private static readonly Lazy<Dictionary<string, ModelInfo>> LoadedModels = new(
        () => LoadCatalog(DefaultOverridePath),
        LazyThreadSafetyMode.ExecutionAndPublication);

    private static Dictionary<string, ModelInfo> Models => LoadedModels.Value;

    internal static string DefaultOverridePath => Path.Combine(ConfigStore.DefaultDirectory, "models.json");

    public static IReadOnlyCollection<ModelInfo> All => Models.Values;

    public static ModelInfo? Find(string? sku) => sku is not null && Models.TryGetValue(sku.Trim(), out var info) ? info : null;

    internal static Dictionary<string, ModelInfo> LoadCatalog(string? overridePath)
    {
        var catalog = new Dictionary<string, ModelInfo>(StringComparer.OrdinalIgnoreCase);

        using (var stream = typeof(ModelCatalog).Assembly.GetManifestResourceStream(EmbeddedResourceName)
            ?? throw new InvalidOperationException($"Embedded model catalog resource '{EmbeddedResourceName}' was not found."))
        {
            var embeddedEntries = JsonSerializer.Deserialize(stream, CatalogJsonContext.ListModelEntryDto) ?? [];
            MergeEntries(catalog, embeddedEntries);
        }

        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath))
        {
            try
            {
                var overrideJson = File.ReadAllText(overridePath);
                var overrideEntries = JsonSerializer.Deserialize(overrideJson, CatalogJsonContext.ListModelEntryDto);
                if (overrideEntries is not null)
                {
                    MergeEntries(catalog, overrideEntries);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
            {
                // Silently fall back to the embedded catalog if the user override is missing, unreadable, or invalid.
            }
        }

        return catalog;
    }

    private static void MergeEntries(Dictionary<string, ModelInfo> catalog, IEnumerable<ModelEntryDto?> entries)
    {
        foreach (var entry in entries)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.Sku))
            {
                continue;
            }

            if (entry.Segments is <= 0 || entry.BleSegments is <= 0 || entry.BleMaxFps is <= 0 || entry.BlePacketsPerSecond is <= 0)
            {
                continue;
            }

            if (entry.LanMode is LanStreamMode lanMode && !Enum.IsDefined(lanMode))
            {
                continue;
            }

            if (entry.BleMode is BleStreamMode bleMode && !Enum.IsDefined(bleMode))
            {
                continue;
            }

            if (entry.Shape is DeviceShapeKind shape && !Enum.IsDefined(shape))
            {
                continue;
            }

            var sku = entry.Sku.Trim();
            if (catalog.TryGetValue(sku, out var existing))
            {
                catalog[sku] = new ModelInfo(
                    Sku: existing.Sku,
                    Name: !string.IsNullOrWhiteSpace(entry.Name) ? entry.Name.Trim() : existing.Name,
                    Segments: entry.Segments ?? existing.Segments,
                    LanMode: entry.LanMode ?? existing.LanMode,
                    BleMode: entry.BleMode ?? existing.BleMode,
                    Notes: entry.Notes ?? existing.Notes,
                    RazerStartDelayMs: Math.Max(0, entry.RazerStartDelayMs ?? existing.RazerStartDelayMs),
                    Shape: entry.Shape ?? existing.Shape,
                    BleSegments: entry.BleSegments ?? existing.BleSegments,
                    BleMaxFps: entry.BleMaxFps ?? existing.BleMaxFps,
                    BlePacketsPerSecond: entry.BlePacketsPerSecond ?? existing.BlePacketsPerSecond);
            }
            else
            {
                catalog[sku] = new ModelInfo(
                    Sku: sku,
                    Name: !string.IsNullOrWhiteSpace(entry.Name) ? entry.Name.Trim() : sku,
                    Segments: entry.Segments,
                    LanMode: entry.LanMode,
                    BleMode: entry.BleMode,
                    Notes: entry.Notes ?? string.Empty,
                    RazerStartDelayMs: Math.Max(0, entry.RazerStartDelayMs ?? 100),
                    Shape: entry.Shape ?? DeviceShapeKind.Auto,
                    BleSegments: entry.BleSegments,
                    BleMaxFps: entry.BleMaxFps,
                    BlePacketsPerSecond: entry.BlePacketsPerSecond);
            }
        }
    }

    internal sealed class ModelEntryDto
    {
        public string? Sku { get; set; }

        public string? Name { get; set; }

        public int? Segments { get; set; }

        public LanStreamMode? LanMode { get; set; }

        public BleStreamMode? BleMode { get; set; }

        public string? Notes { get; set; }

        public int? RazerStartDelayMs { get; set; }

        public DeviceShapeKind? Shape { get; set; }

        public int? BleSegments { get; set; }

        public int? BleMaxFps { get; set; }

        public int? BlePacketsPerSecond { get; set; }
    }

    /// <summary>Pulls a model number like "H6199" out of a Bluetooth name such as "ihoment_H6199_1A2B".</summary>
    public static string? ExtractSku(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var match = SkuPattern().Match(text);
        return match.Success ? match.Value.ToUpperInvariant() : null;
    }

    /// <summary>True for Bluetooth names Govee lights advertise (Govee_, ihoment_, GBK_, Minger_ prefixes).</summary>
    public static bool LooksLikeGoveeName(string? name) =>
        !string.IsNullOrEmpty(name) &&
        (name.StartsWith("Govee", StringComparison.OrdinalIgnoreCase) ||
         name.StartsWith("ihoment", StringComparison.OrdinalIgnoreCase) ||
         name.StartsWith("GBK_", StringComparison.OrdinalIgnoreCase) ||
         name.StartsWith("Minger", StringComparison.OrdinalIgnoreCase) ||
         name.StartsWith("GVH", StringComparison.OrdinalIgnoreCase));

    public static void ApplyDefaults(DeviceConfig device)
    {
        var info = Find(device.Sku);
        if (info is null)
        {
            return;
        }

        if (device.Transport == TransportKind.Ble && info.BleSegments is int bleSegments)
        {
            device.SegmentCount = bleSegments;
        }
        else if (info.Segments is int segments)
        {
            device.SegmentCount = segments;
        }

        if (info.LanMode is LanStreamMode lan)
        {
            device.LanMode = lan;
        }

        if (info.BleMode is BleStreamMode ble)
        {
            device.BleMode = ble;
        }

        device.RazerStartDelayMs = info.RazerStartDelayMs;

        if (device.Transport == TransportKind.Lan && device.LanMode == LanStreamMode.Razer && device.SegmentCount > 1)
        {
            device.RazerGradient = true;
            device.MaxFps = 60;
        }
        else if (device.Transport == TransportKind.Ble)
        {
            if (info.BleMaxFps is int bleMaxFps)
            {
                device.MaxFps = Math.Clamp(bleMaxFps, 1, 60);
            }

            if (info.BlePacketsPerSecond is int blePps)
            {
                device.BlePacketsPerSecond = Math.Clamp(blePps, 1, 200);
            }
        }
    }

    [GeneratedRegex(@"H[0-9][0-9A-Z]{3,4}(?![0-9A-Z])", RegexOptions.IgnoreCase)]
    private static partial Regex SkuPattern();
}
