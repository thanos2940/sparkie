using System.Text.Json.Serialization;
using Sparkie.Core.Cloud;
using Sparkie.Core.Color;

namespace Sparkie.Core.Lighting;

public enum LightingMode
{
    /// <summary>Follows the live screen (default).</summary>
    ScreenSync,

    /// <summary>Sets every enabled light to one steady colour and brightness.</summary>
    SolidColor,

    /// <summary>Renders a static multi-stop OKLab gradient across each light or room.</summary>
    Gradient,

    /// <summary>Runs an animated preset scene with smooth OKLab effects.</summary>
    Scene,

    /// <summary>Maps live hardware telemetry (CPU, GPU, VRAM, RAM) to light colours or a segment level gauge.</summary>
    HardwareMetric,

    /// <summary>Runs a native Govee firmware scene or saved DIY mode autonomously on the light via OpenAPI v2.</summary>
    DeviceScene,

    /// <summary>Renders custom user-painted static colours per visual segment with a base fallback colour.</summary>
    SegmentPaint,
}

/// <summary>Per-segment static paint configuration for <see cref="LightingMode.SegmentPaint"/>.</summary>
public sealed class SegmentPaintSettings
{
    public const int MaxSegmentIndex = Protocol.GoveeRazer.MaxColors - 1;

    /// <summary>Fallback colour used for any segment without an explicit override.</summary>
    public Rgb BaseColor { get; set; } = new(255, 168, 92);

    /// <summary>Sparse visual-segment colour overrides keyed by 0-based visual index.</summary>
    public Dictionary<int, Rgb> SegmentColors { get; set; } = [];

    /// <summary>Returns the painted colour for <paramref name="visualIndex"/> or <see cref="BaseColor"/> when unpainted.</summary>
    public Rgb ResolveColor(int visualIndex) =>
        SegmentColors is not null && SegmentColors.TryGetValue(visualIndex, out var color)
            ? color
            : BaseColor;

    public void Normalize()
    {
        if (SegmentColors is null)
        {
            SegmentColors = [];
            return;
        }

        if (SegmentColors.Count == 0)
        {
            return;
        }

        List<int>? toRemove = null;
        foreach (var (index, color) in SegmentColors)
        {
            if ((uint)index > (uint)MaxSegmentIndex || color == BaseColor)
            {
                toRemove ??= [];
                toRemove.Add(index);
            }
        }

        if (toRemove is not null)
        {
            for (var i = 0; i < toRemove.Count; i++)
            {
                SegmentColors.Remove(toRemove[i]);
            }
        }
    }

    public SegmentPaintSettings Clone() => new()
    {
        BaseColor = BaseColor,
        SegmentColors = SegmentColors is { Count: > 0 }
            ? new Dictionary<int, Rgb>(SegmentColors)
            : [],
    };

    public bool Matches(SegmentPaintSettings? other)
    {
        if (other is null)
        {
            return false;
        }

        if (BaseColor != other.BaseColor)
        {
            return false;
        }

        var leftCount = CountEffectiveOverrides(SegmentColors, BaseColor);
        var rightCount = CountEffectiveOverrides(other.SegmentColors, other.BaseColor);
        if (leftCount != rightCount)
        {
            return false;
        }

        if (leftCount == 0)
        {
            return true;
        }

        var rightMap = other.SegmentColors;
        if (SegmentColors is null || rightMap is null)
        {
            return false;
        }

        foreach (var (index, color) in SegmentColors)
        {
            if ((uint)index > (uint)MaxSegmentIndex || color == BaseColor)
            {
                continue;
            }

            if (!rightMap.TryGetValue(index, out var otherColor) || otherColor != color)
            {
                return false;
            }
        }

        return true;
    }

    private static int CountEffectiveOverrides(Dictionary<int, Rgb>? map, Rgb baseColor)
    {
        if (map is null || map.Count == 0)
        {
            return 0;
        }

        var count = 0;
        foreach (var (index, color) in map)
        {
            if ((uint)index <= (uint)MaxSegmentIndex && color != baseColor)
            {
                count++;
            }
        }

        return count;
    }
}

/// <summary>Active native Govee firmware scene or saved DIY mode metadata for <see cref="LightingMode.DeviceScene"/>.</summary>
public sealed class DeviceSceneSelection
{
    public int SceneId { get; set; }

    public int? ParamId { get; set; }

    public string Name { get; set; } = string.Empty;

    public GoveeDeviceSceneKind Kind { get; set; } = GoveeDeviceSceneKind.BuiltIn;

    public string Category { get; set; } = string.Empty;

    public string Instance { get; set; } = GoveeDeviceScene.BuiltInInstance;

    public string CapabilityType { get; set; } = GoveeDeviceScene.DynamicSceneCapabilityType;

    [JsonIgnore]
    public bool HasSelection => SceneId > 0 && !string.IsNullOrWhiteSpace(Name);

    [JsonIgnore]
    public string DisplayName => string.IsNullOrWhiteSpace(Name)
        ? (Kind == GoveeDeviceSceneKind.Diy ? "DIY mode" : "Device scene")
        : Name;

    public static DeviceSceneSelection FromScene(GoveeDeviceScene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        return new DeviceSceneSelection
        {
            SceneId = scene.Id,
            ParamId = scene.ParamId,
            Name = scene.Name,
            Kind = scene.Kind,
            Category = scene.Category,
            Instance = scene.Instance,
            CapabilityType = scene.CapabilityType,
        };
    }

    /// <summary>The scene to start on a light, as it was picked.</summary>
    public GoveeDeviceScene ToScene() => new()
    {
        Id = SceneId,
        ParamId = ParamId,
        Name = Name,
        Kind = Kind,
        Category = Category,
        Instance = Instance,
        CapabilityType = CapabilityType,
    };

    public void Normalize()
    {
        if (!Enum.IsDefined(Kind))
        {
            Kind = GoveeDeviceSceneKind.BuiltIn;
        }

        Name = (Name ?? string.Empty).Trim();
        Category = (Category ?? string.Empty).Trim();
        Instance = string.IsNullOrWhiteSpace(Instance)
            ? (Kind == GoveeDeviceSceneKind.Diy ? GoveeDeviceScene.DiyInstance : GoveeDeviceScene.BuiltInInstance)
            : Instance.Trim();
        CapabilityType = string.IsNullOrWhiteSpace(CapabilityType)
            ? GoveeDeviceScene.DynamicSceneCapabilityType
            : CapabilityType.Trim();
    }

    public DeviceSceneSelection Clone() => (DeviceSceneSelection)MemberwiseClone();

    public bool Matches(DeviceSceneSelection? other)
    {
        if (other is null)
        {
            return false;
        }

        return SceneId == other.SceneId &&
            ParamId == other.ParamId &&
            Kind == other.Kind &&
            string.Equals(Name, other.Name, StringComparison.OrdinalIgnoreCase);
    }
}

public enum HardwareMetricKind
{
    GpuTemperature,
    GpuLoad,
    CpuLoad,
    VramUsage,
    RamUsage,
}

public enum HardwareDisplayStyle
{
    /// <summary>Every segment shows the current metric's interpolated ramp colour.</summary>
    WholeLight,

    /// <summary>Multi-segment strips fill proportionally like a level gauge along the colour ramp.</summary>
    LevelGauge,
}

/// <summary>Configuration for <see cref="LightingMode.HardwareMetric"/>.</summary>
public sealed class HardwareMetricSettings
{
    public const double MinThresholdGap = 5.0;

    public HardwareMetricKind Metric { get; set; } = HardwareMetricKind.GpuTemperature;

    public HardwareDisplayStyle DisplayStyle { get; set; } = HardwareDisplayStyle.LevelGauge;

    /// <summary>Reading at or below which the ramp maps to 0.0 (e.g. 40 °C or 10%).</summary>
    public double LowThreshold { get; set; } = 40.0;

    /// <summary>Reading at or above which the ramp maps to 1.0 (e.g. 85 °C or 90%).</summary>
    public double HighThreshold { get; set; } = 85.0;

    /// <summary>Ordered colour ramp stops (2..8) sampled in OKLab space.</summary>
    public List<GradientStop> ColorRamp { get; set; } = CreateDefaultColorRamp();

    /// <summary>When true, gently pulses brightness when the live reading reaches or exceeds <see cref="HighThreshold"/>.</summary>
    public bool CriticalPulse { get; set; } = true;

    public static List<GradientStop> CreateDefaultColorRamp() =>
    [
        new(0.0, new Rgb(26, 189, 255)),
        new(0.35, new Rgb(16, 185, 129)),
        new(0.70, new Rgb(245, 158, 11)),
        new(1.0, new Rgb(239, 68, 68)),
    ];

    public static (double MinBound, double MaxBound, double DefaultLow, double DefaultHigh, string Unit) GetMetricRange(HardwareMetricKind metric) =>
        metric switch
        {
            HardwareMetricKind.GpuTemperature => (20.0, 110.0, 40.0, 85.0, "°C"),
            _ => (0.0, 100.0, 10.0, 90.0, "%"),
        };

    public static string GetDisplayName(HardwareMetricKind metric) =>
        metric switch
        {
            HardwareMetricKind.GpuTemperature => "GPU Temperature",
            HardwareMetricKind.GpuLoad => "GPU Load",
            HardwareMetricKind.CpuLoad => "CPU Load",
            HardwareMetricKind.VramUsage => "VRAM Usage",
            HardwareMetricKind.RamUsage => "RAM Usage",
            _ => "CPU Load",
        };

    public static string GetShortName(HardwareMetricKind metric) =>
        metric switch
        {
            HardwareMetricKind.GpuTemperature => "GPU Temp",
            HardwareMetricKind.GpuLoad => "GPU Load",
            HardwareMetricKind.CpuLoad => "CPU Load",
            HardwareMetricKind.VramUsage => "VRAM Usage",
            HardwareMetricKind.RamUsage => "RAM Usage",
            _ => "CPU Load",
        };

    public static string FormatValue(HardwareMetricKind metric, double value)
    {
        var (_, _, _, _, unit) = GetMetricRange(metric);
        return $"{Math.Round(value):0}{unit}";
    }

    public void Normalize()
    {
        if (!Enum.IsDefined(Metric))
        {
            Metric = HardwareMetricKind.GpuTemperature;
        }

        if (!Enum.IsDefined(DisplayStyle))
        {
            DisplayStyle = HardwareDisplayStyle.LevelGauge;
        }

        var (minBound, maxBound, defaultLow, defaultHigh, _) = GetMetricRange(Metric);
        LowThreshold = double.IsFinite(LowThreshold) ? Math.Clamp(LowThreshold, minBound, maxBound - MinThresholdGap) : defaultLow;
        HighThreshold = double.IsFinite(HighThreshold) ? Math.Clamp(HighThreshold, minBound + MinThresholdGap, maxBound) : defaultHigh;
        if (HighThreshold - LowThreshold < MinThresholdGap)
        {
            HighThreshold = Math.Min(maxBound, LowThreshold + MinThresholdGap);
            LowThreshold = Math.Max(minBound, HighThreshold - MinThresholdGap);
        }

        ColorRamp = ColorRamp is { Count: > 0 }
            ? LightingSettings.NormalizeGradientStops(ColorRamp)
            : CreateDefaultColorRamp();
    }

    public HardwareMetricSettings Clone() => new()
    {
        Metric = Metric,
        DisplayStyle = DisplayStyle,
        LowThreshold = LowThreshold,
        HighThreshold = HighThreshold,
        ColorRamp = ColorRamp is { Count: > 0 } ? [.. ColorRamp] : CreateDefaultColorRamp(),
        CriticalPulse = CriticalPulse,
    };

    public bool Matches(HardwareMetricSettings? other)
    {
        if (other is null)
        {
            return false;
        }

        if (Metric != other.Metric ||
            DisplayStyle != other.DisplayStyle ||
            CriticalPulse != other.CriticalPulse ||
            Math.Abs(LowThreshold - other.LowThreshold) > 1e-6 ||
            Math.Abs(HighThreshold - other.HighThreshold) > 1e-6)
        {
            return false;
        }

        var left = LightingSettings.NormalizeGradientStops(ColorRamp);
        var right = LightingSettings.NormalizeGradientStops(other.ColorRamp);
        if (left.Count != right.Count)
        {
            return false;
        }

        for (var i = 0; i < left.Count; i++)
        {
            if (left[i].Color != right[i].Color || Math.Abs(left[i].Position - right[i].Position) > 1e-6)
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>A positioned colour stop along a static ambient gradient (position in 0..1).</summary>
public readonly record struct GradientStop(double Position, Rgb Color);

/// <summary>Generic ambient lighting settings (solid colour, white temperature, static gradients, brightness, and animated scenes).</summary>
public sealed class LightingSettings
{
    public const double MinBrightness = 0.05;
    public const double MaxBrightness = 1.0;
    public const double MinSceneSpeed = 0.25;
    public const double MaxSceneSpeed = 2.5;
    public const int MinKelvin = 2000;
    public const int MaxKelvin = 9000;
    public const int MinGradientStops = 2;
    public const int MaxGradientStops = 8;

    public LightingMode Mode { get; set; } = LightingMode.ScreenSync;

    public Rgb SolidColor { get; set; } = new(255, 168, 92);

    /// <summary>Optional white colour temperature in Kelvin (2000..9000) when SolidColor represents a white temperature; null for RGB colours.</summary>
    public int? SolidKelvin { get; set; }

    /// <summary>Master brightness for generic lighting, 0.05..1.0.</summary>
    public double Brightness { get; set; } = 0.85;

    /// <summary>Ordered colour stops (2..8) for <see cref="LightingMode.Gradient"/>.</summary>
    public List<GradientStop> GradientStops { get; set; } = CreateDefaultGradientStops();

    /// <summary>When true, static gradients project across each light's 2D room layout instead of stretching along each device.</summary>
    public bool GradientSpatial { get; set; } = true;

    /// <summary>Spatial gradient direction in degrees (0..360, where 0 is left-to-right).</summary>
    public double GradientAngleDegrees { get; set; }

    public string SceneId { get; set; } = "aurora";

    /// <summary>Animation speed multiplier for scenes, 0.25..2.5.</summary>
    public double SceneSpeed { get; set; } = 1.0;

    /// <summary>When true, animated scenes project across each light's 2D screen-region layout.</summary>
    public bool SpatialScenes { get; set; } = true;

    /// <summary>Wave flow direction in degrees (0..360, where 0 is left-to-right).</summary>
    public double SceneDirectionDegrees { get; set; }

    /// <summary>Settings for <see cref="LightingMode.HardwareMetric"/>.</summary>
    public HardwareMetricSettings HardwareMetric { get; set; } = new();

    /// <summary>Active native Govee firmware scene or saved DIY mode metadata for <see cref="LightingMode.DeviceScene"/>.</summary>
    public DeviceSceneSelection? DeviceScene { get; set; }

    /// <summary>Per-segment static paint configuration for <see cref="LightingMode.SegmentPaint"/>.</summary>
    public SegmentPaintSettings? SegmentPaint { get; set; }

    /// <summary>Returns <see cref="SegmentPaint"/>, initializing it from <see cref="SolidColor"/> if missing.</summary>
    public SegmentPaintSettings GetOrCreateSegmentPaint() =>
        SegmentPaint ??= new SegmentPaintSettings { BaseColor = SolidColor };

    public static List<GradientStop> CreateDefaultGradientStops() =>
    [
        new(0.0, new Rgb(255, 107, 74)),
        new(1.0, new Rgb(49, 46, 129)),
    ];

    /// <summary>
    /// Returns a normalized copy of <paramref name="stops"/> clamped to 2..8 stops with finite positions in [0, 1] sorted ascending.
    /// </summary>
    public static List<GradientStop> NormalizeGradientStops(List<GradientStop>? stops)
    {
        if (stops is null || stops.Count == 0)
        {
            return CreateDefaultGradientStops();
        }

        if (stops.Count == 1)
        {
            var only = stops[0].Color;
            return [new(0.0, only), new(1.0, only)];
        }

        var count = Math.Min(stops.Count, MaxGradientStops);
        var normalized = new List<GradientStop>(count);
        for (var i = 0; i < count; i++)
        {
            var stop = stops[i];
            var fallbackPos = count > 1 ? (double)i / (count - 1) : 0.0;
            var pos = double.IsFinite(stop.Position) ? Math.Clamp(stop.Position, 0.0, 1.0) : fallbackPos;
            normalized.Add(new GradientStop(pos, stop.Color));
        }

        normalized.Sort(static (a, b) => a.Position.CompareTo(b.Position));
        return normalized;
    }

    public LightingSettings Clone()
    {
        var copy = (LightingSettings)MemberwiseClone();
        copy.GradientStops = GradientStops is { Count: > 0 }
            ? [.. GradientStops]
            : CreateDefaultGradientStops();
        copy.HardwareMetric = HardwareMetric is not null
            ? HardwareMetric.Clone()
            : new HardwareMetricSettings();
        copy.DeviceScene = DeviceScene?.Clone();
        copy.SegmentPaint = SegmentPaint?.Clone();
        return copy;
    }

    /// <summary>
    /// Returns true when <paramref name="other"/> has the same lighting mode and identical settings for that mode.
    /// </summary>
    public bool MatchesForActiveMode(LightingSettings other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (Mode != other.Mode)
        {
            return false;
        }

        return Mode switch
        {
            LightingMode.ScreenSync => true,
            LightingMode.SolidColor =>
                SolidColor == other.SolidColor &&
                SolidKelvin == other.SolidKelvin &&
                Math.Abs(Brightness - other.Brightness) <= 1e-6,
            LightingMode.Gradient =>
                Math.Abs(Brightness - other.Brightness) <= 1e-6 &&
                GradientSpatial == other.GradientSpatial &&
                (!GradientSpatial || Math.Abs(GradientAngleDegrees - other.GradientAngleDegrees) <= 1e-6) &&
                GradientStopsMatch(GradientStops, other.GradientStops),
            LightingMode.Scene =>
                string.Equals(LightingScenes.Find(SceneId).Id, LightingScenes.Find(other.SceneId).Id, StringComparison.Ordinal) &&
                Math.Abs(Brightness - other.Brightness) <= 1e-6 &&
                Math.Abs(SceneSpeed - other.SceneSpeed) <= 1e-6 &&
                SpatialScenes == other.SpatialScenes &&
                (!SpatialScenes || Math.Abs(SceneDirectionDegrees - other.SceneDirectionDegrees) <= 1e-6),
            LightingMode.HardwareMetric =>
                Math.Abs(Brightness - other.Brightness) <= 1e-6 &&
                (HardwareMetric ?? new HardwareMetricSettings()).Matches(other.HardwareMetric ?? new HardwareMetricSettings()),
            LightingMode.DeviceScene =>
                DeviceScene is null ? other.DeviceScene is null : DeviceScene.Matches(other.DeviceScene),
            LightingMode.SegmentPaint =>
                Math.Abs(Brightness - other.Brightness) <= 1e-6 &&
                (SegmentPaint ?? new SegmentPaintSettings { BaseColor = SolidColor })
                    .Matches(other.SegmentPaint ?? new SegmentPaintSettings { BaseColor = other.SolidColor }),
            _ => true,
        };
    }

    /// <summary>
    /// Returns true when <paramref name="a"/> and <paramref name="b"/> normalize to identical gradient stop colours and positions.
    /// </summary>
    public static bool GradientStopsMatch(List<GradientStop>? a, List<GradientStop>? b)
    {
        var left = NormalizeGradientStops(a);
        var right = NormalizeGradientStops(b);
        if (left.Count != right.Count)
        {
            return false;
        }

        for (var i = 0; i < left.Count; i++)
        {
            if (left[i].Color != right[i].Color || Math.Abs(left[i].Position - right[i].Position) > 1e-6)
            {
                return false;
            }
        }

        return true;
    }
}
