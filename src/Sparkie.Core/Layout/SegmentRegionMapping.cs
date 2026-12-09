namespace Sparkie.Core.Layout;

public enum RegionSpreadAxis
{
    Auto,
    Horizontal,
    Vertical,
    Shared,
}

public sealed class SegmentRegionMapping
{
    /// <summary>0-based visual segment index (0..SegmentCount-1).</summary>
    public int SegmentIndex { get; set; }

    /// <summary>Normalized [0..1] screen region sampled for this visual segment.</summary>
    public RectN Area { get; set; } = RectN.Full;

    public SegmentRegionMapping Clone() => (SegmentRegionMapping)MemberwiseClone();
}
