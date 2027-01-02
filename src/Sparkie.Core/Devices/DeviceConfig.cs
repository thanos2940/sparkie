using System.Text.Json.Serialization;
using Sparkie.Core.Color;
using Sparkie.Core.Layout;
using Sparkie.Core.Lighting;

namespace Sparkie.Core.Devices;

public enum TransportKind
{
    /// <summary>Wi-Fi via Govee's local LAN API (UDP). Needs "LAN Control" enabled in the Govee Home app.</summary>
    Lan,

    /// <summary>Bluetooth LE. Works for Bluetooth-only lights and for Wi-Fi lights without LAN support.</summary>
    Ble,
}

public enum LanStreamMode
{
    /// <summary>Per-segment streaming (the DreamView / Razer protocol). Best option when the light supports it.</summary>
    Razer,

    /// <summary>Official whole-light colour command. Works on every LAN light, one colour only, ~10 updates/s.</summary>
    ColorWc,

    /// <summary>Segment colour frames tunnelled as BLE packets over Wi-Fi ("ptReal"). Experimental.</summary>
    PtRealSegments,
}

public enum BleStreamMode
{
    /// <summary>Per-segment colours (33 05 15 01 ... mask). RGBIC strips and bars.</summary>
    Segments,

    /// <summary>One colour for the whole light with the older command (33 05 02 R G B), e.g. H6127.</summary>
    SingleColor,

    /// <summary>One colour with the command most current bulbs and strips use (33 05 0D R G B), e.g. H6008.</summary>
    SingleColorAlt,

    /// <summary>Razer/DreamView streaming packets written over Bluetooth. Untested guess; try it if segments are slow.</summary>
    RazerExperimental,
}

public enum BleEncryptionMode
{
    /// <summary>Read the version characteristic and use encryption when the light asks for it.</summary>
    Auto,
    Off,
    On,
}

public sealed class DeviceConfig
{
    /// <summary>Longest <see cref="SyncDelayMs"/>.</summary>
    public const int MaxSyncDelayMs = 500;

    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Name { get; set; } = "Govee light";

    /// <summary>Govee model number, e.g. H6056.</summary>
    public string Sku { get; set; } = string.Empty;

    /// <summary>Optional room or zone name used to group lights across views (empty when ungrouped).</summary>
    public string Room { get; set; } = string.Empty;

    /// <summary>Manual display order in lists and within a room (lower values appear first).</summary>
    public int SortOrder { get; set; }

    public bool Enabled { get; set; } = true;

    public TransportKind Transport { get; set; } = TransportKind.Lan;

    /// <summary>IP address (LAN) or Bluetooth MAC address "AA:BB:CC:DD:EE:FF" (BLE) for the active transport.</summary>
    public string Address { get; set; } = string.Empty;

    /// <summary>Saved Wi-Fi IP address for this light.</summary>
    public string LanAddress { get; set; } = string.Empty;

    /// <summary>Saved Bluetooth MAC address ("AA:BB:CC:DD:EE:FF") for this light.</summary>
    public string BleAddress { get; set; } = string.Empty;

    /// <summary>
    /// Govee device id of a Wi-Fi light, from its discovery reply. Lets Sparkie find the light again when the
    /// router gives it a new IP address. Filled in automatically.
    /// </summary>
    public string LanDeviceId { get; set; } = string.Empty;

    /// <summary>Whether Govee's cloud can start this light's own scenes: it must be on Wi-Fi, with a known model and device ID.</summary>
    [JsonIgnore]
    public bool CanPlayDeviceScenes =>
        Transport == TransportKind.Lan && !string.IsNullOrWhiteSpace(LanDeviceId) && !string.IsNullOrWhiteSpace(Sku);

    /// <summary>Number of independently coloured segments the light exposes (colours per frame).</summary>
    public int SegmentCount { get; set; } = 1;

    public LanStreamMode LanMode { get; set; } = LanStreamMode.Razer;

    /// <summary>Ask the light to blend between segment colours (razer mode only).</summary>
    public bool RazerGradient { get; set; }

    /// <summary>Delay between enabling razer mode and the first frame. Some models (H6159) need ~700 ms.</summary>
    public int RazerStartDelayMs { get; set; } = 100;

    public BleStreamMode BleMode { get; set; } = BleStreamMode.Segments;

    public BleEncryptionMode BleEncryption { get; set; } = BleEncryptionMode.Auto;

    /// <summary>Upper bound on Bluetooth writes per second; lower it if a light stutters or disconnects.</summary>
    public int BlePacketsPerSecond { get; set; } = 40;

    /// <summary>Maximum frames per second sent to this light.</summary>
    public int MaxFps { get; set; } = 30;

    /// <summary>
    /// How long colours are held back before they go to this light, in ms (0..<see cref="MaxSyncDelayMs"/>; 0 = sent
    /// at once). Lets a fast light change together with slower ones.
    /// </summary>
    public int SyncDelayMs { get; set; }

    public bool TurnOnWhenSyncStarts { get; set; } = true;

    /// <summary>Per-light brightness multiplier, 0..1.</summary>
    public double Brightness { get; set; } = 1.0;

    public double RedGain { get; set; } = 1.0;

    public double GreenGain { get; set; } = 1.0;

    public double BlueGain { get; set; } = 1.0;

    /// <summary>Per-light white-point colour temperature in Kelvin (2000..10000; 6500 = D65 neutral).</summary>
    public int ColorTemperatureK { get; set; } = ColorTemperature.NeutralKelvin;

    /// <summary>Per-light output gamma multiplier applied on top of global ColorSettings.Gamma (0.5..3.0; 1.0 = neutral).</summary>
    public float Gamma { get; set; } = 1.0f;

    /// <summary>Per-light relative brightness boost combined with global ColorSettings.RelativeBrightness (0.0..1.0; 0.0 = neutral).</summary>
    public float RelativeBrightness { get; set; }

    public List<SegmentRun> Runs { get; set; } = [];

    /// <summary>Segments that act as one: each group shows a single colour from all of its segments' areas.</summary>
    public List<SegmentGroup> Groups { get; set; } = [];

    /// <summary>Physical orientation, flip, and per-segment visual-to-hardware index mapping.</summary>
    public SegmentCalibration Calibration { get; set; } = new();

    /// <summary>Per-segment screen sampling overrides keyed by visual segment index.</summary>
    public List<SegmentRegionMapping> SegmentRegions { get; set; } = [];

    /// <summary>Visual segment indices forced off (black) in Screen Sync and Ambient modes.</summary>
    public List<int> ExcludedSegments { get; set; } = [];

    /// <summary>
    /// Where each segment physically sits when the user arranged them by hand (null: the model's natural shape).
    /// </summary>
    public CustomSegmentLayout? CustomLayout { get; set; }

    /// <summary>
    /// Optional 2D room-canvas horizontal center in monitor-normalized coordinates (0.5 = monitor center; null = legacy auto-slotting).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? CanvasX { get; set; }

    /// <summary>
    /// Optional 2D room-canvas vertical center in monitor-normalized coordinates (0.5 = monitor center; null = legacy auto-slotting).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? CanvasY { get; set; }

    /// <summary>Optional uniform scale factor for this light on the unified room canvas (1.0 = default footprint).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? CanvasScale { get; set; }

    /// <summary>Optional clockwise rotation in degrees for this light on the unified room canvas.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? CanvasRotationDeg { get; set; }

    /// <summary>Optional horizontal mirror flag for this light on the unified room canvas.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? CanvasFlipX { get; set; }

    /// <summary>Optional vertical mirror flag for this light on the unified room canvas.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? CanvasFlipY { get; set; }

    [JsonIgnore]
    public bool HasRoomTransform =>
        CanvasX.HasValue || CanvasY.HasValue || CanvasScale.HasValue || CanvasRotationDeg.HasValue ||
        CanvasFlipX == true || CanvasFlipY == true;

    /// <summary>
    /// Optional per-light lighting mode override (null: follows the global <see cref="Config.AppConfig.Lighting"/>).
    /// </summary>
    public LightingSettings? LightingOverride { get; set; }

    public DeviceColorAdjust ColorAdjust => new(Brightness, RedGain, GreenGain, BlueGain, ColorTemperatureK, Gamma, RelativeBrightness);

    public DeviceConfig Clone()
    {
        var copy = (DeviceConfig)MemberwiseClone();
        copy.Runs = Runs.Select(r => r.Clone()).ToList();
        copy.Groups = Groups.Select(g => g.Clone()).ToList();
        copy.Calibration = Calibration?.Clone() ?? new SegmentCalibration();
        copy.SegmentRegions = SegmentRegions?.Select(r => r.Clone()).ToList() ?? [];
        copy.ExcludedSegments = ExcludedSegments is not null ? [.. ExcludedSegments] : [];
        copy.CustomLayout = CustomLayout?.Clone();
        copy.CanvasX = CanvasX;
        copy.CanvasY = CanvasY;
        copy.CanvasScale = CanvasScale;
        copy.CanvasRotationDeg = CanvasRotationDeg;
        copy.CanvasFlipX = CanvasFlipX;
        copy.CanvasFlipY = CanvasFlipY;
        copy.LightingOverride = LightingOverride?.Clone();
        return copy;
    }

    /// <summary>Returns the saved address for <paramref name="transport"/>.</summary>
    public string GetTransportAddress(TransportKind transport) =>
        transport == TransportKind.Lan ? LanAddress : BleAddress;

    /// <summary>Updates the saved address for <paramref name="transport"/> and keeps <see cref="Address"/> in sync when active.</summary>
    public void SetTransportAddress(TransportKind transport, string? value)
    {
        var trimmed = (value ?? string.Empty).Trim();
        if (transport == TransportKind.Lan)
        {
            LanAddress = trimmed;
        }
        else
        {
            BleAddress = trimmed;
        }

        if (Transport == transport)
        {
            Address = trimmed;
        }
    }

    /// <summary>
    /// Normalizes <see cref="Address"/>, <see cref="LanAddress"/>, and <see cref="BleAddress"/>, seeding the active
    /// transport slot from <see cref="Address"/> on legacy configs and keeping <see cref="Address"/> synchronized.
    /// </summary>
    public void NormalizeAddresses()
    {
        Address = (Address ?? string.Empty).Trim();
        LanAddress = (LanAddress ?? string.Empty).Trim();
        BleAddress = (BleAddress ?? string.Empty).Trim();

        if (Transport == TransportKind.Lan)
        {
            if (string.IsNullOrEmpty(LanAddress) && !string.IsNullOrEmpty(Address))
            {
                LanAddress = Address;
            }
            else if (!string.IsNullOrEmpty(LanAddress))
            {
                Address = LanAddress;
            }
        }
        else
        {
            if (string.IsNullOrEmpty(BleAddress) && !string.IsNullOrEmpty(Address))
            {
                BleAddress = Address;
            }
            else if (!string.IsNullOrEmpty(BleAddress))
            {
                Address = BleAddress;
            }
        }
    }

    /// <summary>
    /// Updates <see cref="SegmentCount"/> (clamped to 1..<see cref="Protocol.GoveeRazer.MaxColors"/>) and keeps a single
    /// full-coverage run starting at segment 0 sized to match.
    /// </summary>
    public void SetSegmentCount(int count)
    {
        var previous = SegmentCount;
        var next = Math.Clamp(count, 1, Protocol.GoveeRazer.MaxColors);
        SegmentCount = next;
        if (Runs is [{ Start: 0 } run] && run.Count == previous)
        {
            run.Count = next;
        }
    }

    /// <summary>Number of colour channels actually sent, after protocol limits.</summary>
    public int EffectiveSegmentCount => Transport switch
    {
        TransportKind.Lan when LanMode == LanStreamMode.ColorWc => 1,
        TransportKind.Ble when BleMode is BleStreamMode.SingleColor or BleStreamMode.SingleColorAlt => 1,
        _ => Math.Clamp(SegmentCount, 1, SegmentChannelLimit),
    };

    /// <summary>
    /// Most segments the chosen protocol can colour separately: 1 for single-colour modes, the segment mask width for
    /// Bluetooth segments and ptReal, and the razer frame's colour count otherwise.
    /// </summary>
    public int SegmentChannelLimit => Transport switch
    {
        TransportKind.Lan when LanMode == LanStreamMode.ColorWc => 1,
        TransportKind.Ble when BleMode is BleStreamMode.SingleColor or BleStreamMode.SingleColorAlt => 1,
        _ => MaxSegmentsFor(),
    };

    private int MaxSegmentsFor() => Transport switch
    {
        TransportKind.Ble when BleMode == BleStreamMode.Segments => Protocol.GoveeBle.MaxMaskSegments,
        TransportKind.Lan when LanMode == LanStreamMode.PtRealSegments => Protocol.GoveeBle.MaxMaskSegments,
        _ => Protocol.GoveeRazer.MaxColors,
    };
}
