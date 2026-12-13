using System.Text.RegularExpressions;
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
    int? BleSegments = null);

public static partial class ModelCatalog
{
    private static readonly Dictionary<string, ModelInfo> Models = new(StringComparer.OrdinalIgnoreCase)
    {
        ["H6046"] = new("H6046", "RGBIC Gaming Light Bars", 20, LanStreamMode.Razer, BleStreamMode.Segments,
            "Two 10-segment bars. OpenRGB reports segments 0-9 on the right bar and 10-19 on the left.",
            Shape: DeviceShapeKind.DualLightBars),
        ["H6047"] = new("H6047", "RGBIC Gaming Light Bars with Smart Controller", 20, LanStreamMode.Razer, BleStreamMode.Segments,
            "Assumed to match the H6046; verify with the segment test.",
            Shape: DeviceShapeKind.DualLightBars),
        ["H6056"] = new("H6056", "Flow Plus Light Bars", null, LanStreamMode.Razer, BleStreamMode.Segments,
            "LAN control supported. Two bars; count the segments with the segment test, then add one run per bar.",
            Shape: DeviceShapeKind.DualLightBars),
        ["H6054"] = new("H6054", "Flow Pro Light Bars", 12, LanStreamMode.Razer, BleStreamMode.Segments,
            "DreamView device. Two 6-segment light bars. If the Govee app offers no LAN Control toggle, use Bluetooth.",
            Shape: DeviceShapeKind.DualLightBars),
        ["H619A"] = new("H619A", "RGBIC LED Strip", 20, LanStreamMode.Razer, BleStreamMode.Segments, "20 razer segments (OpenRGB).",
            Shape: DeviceShapeKind.LedStrip),
        ["H612F"] = new("H612F", "Strip Light S", 12, LanStreamMode.Razer, BleStreamMode.Segments, "12 razer segments (OpenRGB).",
            Shape: DeviceShapeKind.LedStrip),
        ["H70B1"] = new("H70B1", "Curtain Lights", 20, LanStreamMode.Razer, null, "20 razer segments (OpenRGB).",
            Shape: DeviceShapeKind.CurtainGrid),
        ["H607C"] = new("H607C", "Floor Lamp 2", 174, LanStreamMode.Razer, null, "174 razer segments (OpenRGB).",
            Shape: DeviceShapeKind.FloorLamp),
        ["H6069"] = new("H6069", "Mini Panel Lights", 20, LanStreamMode.Razer, null, "20 razer segments for the 20-panel kit (OpenRGB).",
            Shape: DeviceShapeKind.PanelCluster),
        ["H6022"] = new("H6022", "Table Lamp 2", 132, LanStreamMode.Razer, BleStreamMode.Segments,
            "Table Lamp 2: 132 razer segments on LAN (OpenRGB), 15 segments on Bluetooth.",
            Shape: DeviceShapeKind.TableLamp, BleSegments: 15),
        ["H6159"] = new("H6159", "RGB Strip (single zone)", 1, LanStreamMode.Razer, BleStreamMode.SingleColor,
            "Single colour; needs ~700 ms after enabling razer mode (OpenRGB).", 700,
            Shape: DeviceShapeKind.SingleZoneBar),
        ["H6199"] = new("H6199", "DreamView T1 TV Backlight", 15, LanStreamMode.Razer, BleStreamMode.Segments,
            "Bluetooth uses the segment colour command (Beshelmek/govee_ble_lights).",
            Shape: DeviceShapeKind.TvPerimeter),
        ["H617C"] = new("H617C", "RGBIC LED Strip (10m)", 15, null, BleStreamMode.Segments,
            "Bluetooth-only 15-segment RGBIC strip.",
            Shape: DeviceShapeKind.LedStrip),
        ["H6053"] = new("H6053", "RGBIC strip", 15, null, BleStreamMode.Segments, "Segmented Bluetooth model (Beshelmek).",
            Shape: DeviceShapeKind.LedStrip),
        ["H6072"] = new("H6072", "RGBICWW Floor Lamp", 15, LanStreamMode.Razer, BleStreamMode.Segments, "Segmented Bluetooth model (Beshelmek).",
            Shape: DeviceShapeKind.FloorLamp),
        ["H6102"] = new("H6102", "RGBIC strip", 15, null, BleStreamMode.Segments, "Segmented Bluetooth model (Beshelmek).",
            Shape: DeviceShapeKind.LedStrip),
        ["H1270"] = new("H1270", "RGBIC light", 15, null, BleStreamMode.Segments, "Encrypted Bluetooth; segment colour command (lasswellt).",
            Shape: DeviceShapeKind.LedStrip),
        ["H6127"] = new("H6127", "RGB strip", 1, null, BleStreamMode.SingleColor, "Single colour sub-mode 0x02 (egold555).",
            Shape: DeviceShapeKind.SingleZoneBar),
        ["H615B"] = new("H615B", "RGB strip", 1, LanStreamMode.ColorWc, BleStreamMode.SingleColorAlt, "Colour command 0x0D (community).",
            Shape: DeviceShapeKind.SingleZoneBar),
        ["H6008"] = new("H6008", "Smart LED Bulb", 1, null, BleStreamMode.SingleColorAlt,
            "Single colour; Bluetooth colour command 0x0D (LightSync). Try the older command if it doesn't change colour.",
            Shape: DeviceShapeKind.Bulb),
    };

    public static IReadOnlyCollection<ModelInfo> All => Models.Values;

    public static ModelInfo? Find(string? sku) => sku is not null && Models.TryGetValue(sku.Trim(), out var info) ? info : null;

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
    }

    [GeneratedRegex(@"H[0-9][0-9A-Z]{3,4}(?![0-9A-Z])", RegexOptions.IgnoreCase)]
    private static partial Regex SkuPattern();
}
