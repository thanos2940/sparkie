using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using Avalonia.Platform;
using Avalonia.Rendering;
using Sparkie.Core.Capture;
using Sparkie.Core.Color;
using Sparkie.Core.Layout;
using Sparkie.Core.Lighting;
using CoreGradientStop = Sparkie.Core.Lighting.GradientStop;

namespace Sparkie.App.Controls;

/// <summary>Snapshot of a light's configured ambient/sync mode for rendering its actual state in previews.</summary>
public readonly record struct PreviewLightingState(
    LightingMode Mode,
    Rgb SolidColor,
    string SceneId,
    float Brightness,
    bool SpatialScenes,
    float DirectionDegrees,
    ImmutableArray<CoreGradientStop> GradientStops = default,
    bool GradientSpatial = true,
    float GradientAngleDegrees = 0f,
    Rgb HardwarePreviewColor = default,
    Rgb SegmentPaintBaseColor = default,
    ImmutableArray<Rgb> SegmentPaintColors = default)
{
    public bool Equals(PreviewLightingState other) =>
        Mode == other.Mode
        && SolidColor == other.SolidColor
        && string.Equals(SceneId, other.SceneId, StringComparison.Ordinal)
        && Brightness.Equals(other.Brightness)
        && SpatialScenes == other.SpatialScenes
        && DirectionDegrees.Equals(other.DirectionDegrees)
        && GradientSpatial == other.GradientSpatial
        && GradientAngleDegrees.Equals(other.GradientAngleDegrees)
        && HardwarePreviewColor == other.HardwarePreviewColor
        && SegmentPaintBaseColor == other.SegmentPaintBaseColor
        && GradientStopsEqual(GradientStops, other.GradientStops)
        && RgbArrayEqual(SegmentPaintColors, other.SegmentPaintColors);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Mode);
        hash.Add(SolidColor);
        hash.Add(SceneId, StringComparer.Ordinal);
        hash.Add(Brightness);
        hash.Add(SpatialScenes);
        hash.Add(DirectionDegrees);
        hash.Add(GradientSpatial);
        hash.Add(GradientAngleDegrees);
        hash.Add(HardwarePreviewColor);
        hash.Add(SegmentPaintBaseColor);

        if (GradientStops.IsDefaultOrEmpty)
        {
            hash.Add(0);
        }
        else
        {
            hash.Add(GradientStops.Length);
            for (var i = 0; i < GradientStops.Length; i++)
            {
                hash.Add(GradientStops[i]);
            }
        }

        if (SegmentPaintColors.IsDefaultOrEmpty)
        {
            hash.Add(0);
        }
        else
        {
            hash.Add(SegmentPaintColors.Length);
            for (var i = 0; i < SegmentPaintColors.Length; i++)
            {
                hash.Add(SegmentPaintColors[i]);
            }
        }

        return hash.ToHashCode();
    }

    private static bool RgbArrayEqual(ImmutableArray<Rgb> left, ImmutableArray<Rgb> right)
    {
        if (left.IsDefaultOrEmpty)
        {
            return right.IsDefaultOrEmpty;
        }

        if (right.IsDefaultOrEmpty || left.Length != right.Length)
        {
            return false;
        }

        for (var i = 0; i < left.Length; i++)
        {
            if (left[i] != right[i])
            {
                return false;
            }
        }

        return true;
    }

    private static bool GradientStopsEqual(ImmutableArray<CoreGradientStop> left, ImmutableArray<CoreGradientStop> right)
    {
        if (left.IsDefaultOrEmpty)
        {
            return right.IsDefaultOrEmpty;
        }

        if (right.IsDefaultOrEmpty || left.Length != right.Length)
        {
            return false;
        }

        for (var i = 0; i < left.Length; i++)
        {
            if (left[i] != right[i])
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// One light's zones on the screen and, while syncing, the colours being sent to them. <paramref name="Leaders"/>
/// gives, for each segment, the first segment of the group it acts as one with (see <see cref="SegmentGroups.Leaders"/>).
/// </summary>
public sealed record PreviewLayer(
    string Id,
    string Name,
    IReadOnlyList<RectN?> Zones,
    IReadOnlyList<Rgb>? Colors,
    bool Enabled,
    IReadOnlyList<int>? Leaders = null,
    RoomTransform? RoomTransform = null,
    DevicePhysicalLayout? PhysicalLayout = null,
    PreviewLightingState? LightingState = null,
    IReadOnlyList<int>? ExcludedSegments = null,
    IReadOnlyList<RectN?>? PlacementZones = null);

/// <summary>
/// Draws a monitor: the latest captured frame (if any) with every light's sampling zones on top. Over a live frame
/// the zones are see-through so the picture stays visible. With <see cref="ShowGlow"/>, the colours being sent
/// spill around the monitor like the lights behind it. With <see cref="HighlightId"/> set, that light is drawn
/// with segment numbers and the others are dimmed.
/// </summary>
[SuppressMessage(
    "Reliability",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "Avalonia Control lifecycle disposes _bitmap and _glowBitmap in OnDetachedFromVisualTree.")]
public sealed partial class ScreenPreview : Control, ICustomHitTest
{
    public static readonly StyledProperty<ScreenFrame?> FrameProperty =
        AvaloniaProperty.Register<ScreenPreview, ScreenFrame?>(nameof(Frame));

    public static readonly StyledProperty<RectN> ContentAreaProperty =
        AvaloniaProperty.Register<ScreenPreview, RectN>(nameof(ContentArea), RectN.Full);

    public static readonly StyledProperty<IReadOnlyList<PreviewLayer>?> LayersProperty =
        AvaloniaProperty.Register<ScreenPreview, IReadOnlyList<PreviewLayer>?>(nameof(Layers));

    public static readonly StyledProperty<string?> HighlightIdProperty =
        AvaloniaProperty.Register<ScreenPreview, string?>(nameof(HighlightId));

    public static readonly StyledProperty<double> AspectRatioProperty =
        AvaloniaProperty.Register<ScreenPreview, double>(nameof(AspectRatio), 16.0 / 9.0);

    public static readonly StyledProperty<bool> ShowLabelsProperty =
        AvaloniaProperty.Register<ScreenPreview, bool>(nameof(ShowLabels));

    public static readonly StyledProperty<bool> ShowZonesProperty =
        AvaloniaProperty.Register<ScreenPreview, bool>(nameof(ShowZones), true);

    public static readonly StyledProperty<bool> ShowGlowProperty =
        AvaloniaProperty.Register<ScreenPreview, bool>(nameof(ShowGlow));

    public static readonly StyledProperty<bool> ShowAverageGlowProperty =
        AvaloniaProperty.Register<ScreenPreview, bool>(nameof(ShowAverageGlow));

    public static readonly StyledProperty<Rgb?> AverageGlowColorProperty =
        AvaloniaProperty.Register<ScreenPreview, Rgb?>(nameof(AverageGlowColor));

    public static readonly StyledProperty<bool> AllowRegionSelectionProperty =
        AvaloniaProperty.Register<ScreenPreview, bool>(nameof(AllowRegionSelection));

    public static readonly StyledProperty<bool> SelectGroupsTogetherProperty =
        AvaloniaProperty.Register<ScreenPreview, bool>(nameof(SelectGroupsTogether));

    public static readonly StyledProperty<IReadOnlyList<int>?> SelectedSegmentsProperty =
        AvaloniaProperty.Register<ScreenPreview, IReadOnlyList<int>?>(nameof(SelectedSegments), defaultBindingMode: BindingMode.TwoWay);

    /// <summary>Executed with a <see cref="ZoneEdit"/> when the selection's areas were moved or resized with their handles.</summary>
    public static readonly StyledProperty<ICommand?> ZonesEditedCommandProperty =
        AvaloniaProperty.Register<ScreenPreview, ICommand?>(nameof(ZonesEditedCommand));

    /// <summary>Executed with a <see cref="PreviewPick"/> when another light's segment is clicked around the screen.</summary>
    public static readonly StyledProperty<ICommand?> LightPickedCommandProperty =
        AvaloniaProperty.Register<ScreenPreview, ICommand?>(nameof(LightPickedCommand));

    /// <summary>Executed with the segment index when one of the highlighted light's segments is double-clicked.</summary>
    public static readonly StyledProperty<ICommand?> SegmentSettingsRequestedCommandProperty =
        AvaloniaProperty.Register<ScreenPreview, ICommand?>(nameof(SegmentSettingsRequestedCommand));

    public static readonly StyledProperty<ICommand?> RegionCommittedCommandProperty =
        AvaloniaProperty.Register<ScreenPreview, ICommand?>(nameof(RegionCommittedCommand));

    public static readonly StyledProperty<bool> ShowLightsAroundProperty =
        AvaloniaProperty.Register<ScreenPreview, bool>(nameof(ShowLightsAround));

    public static readonly StyledProperty<int?> HighlightSegmentProperty =
        AvaloniaProperty.Register<ScreenPreview, int?>(nameof(HighlightSegment));

    public static readonly StyledProperty<bool> ShowSelectionBoundsProperty =
        AvaloniaProperty.Register<ScreenPreview, bool>(nameof(ShowSelectionBounds));

    public static readonly StyledProperty<bool> IsRoomPlacementModeProperty =
        AvaloniaProperty.Register<ScreenPreview, bool>(nameof(IsRoomPlacementMode));

    /// <summary>Executed with a <see cref="RoomTransformEdit"/> when a light is moved, scaled, or rotated in Room Placement mode.</summary>
    public static readonly StyledProperty<ICommand?> RoomTransformCommittedCommandProperty =
        AvaloniaProperty.Register<ScreenPreview, ICommand?>(nameof(RoomTransformCommittedCommand));

    /// <summary>Live 2D room-space transform while the user is dragging, scaling, or rotating a light; null at rest.</summary>
    public static readonly StyledProperty<RoomTransformEdit?> LiveRoomTransformProperty =
        AvaloniaProperty.Register<ScreenPreview, RoomTransformEdit?>(
            nameof(LiveRoomTransform),
            defaultBindingMode: BindingMode.TwoWay);

    /// <summary>Room left around the monitor for the glow.</summary>
    private const double GlowMargin = 40;

    /// <summary>Fixed low-resolution texture dimensions for single-pass edge glow rendering.</summary>
    private const int GlowBufferWidth = 96;
    private const int GlowBufferHeight = 60;
    private const double GlowBlur = GlowMargin + 6;
    private const double GlowSpread = 8;
    private const byte GlowAlpha = 235;
    private const int GlowBlurPasses = 3;

    /// <summary>Room left around the monitor for its bezel.</summary>
    private const double BezelMargin = 4;

    /// <summary>Thickness of a light's segment block drawn around the monitor.</summary>
    private const double LightThickness = 8;

    /// <summary>Gap between the bezel and the first lane of lights.</summary>
    private const double LightGap = 6;

    /// <summary>Gap between lanes when several lights sit along the same edge.</summary>
    private const double LaneGap = 3;

    /// <summary>A light that isn't along an edge (a lamp) is drawn as at most this many squares under the monitor.</summary>
    private const int MaxDetachedSquares = 24;

    private const int DetachedEdge = 4;

    private const double MinDragPixels = 4.0;
    private const double MinDragNormalized = 0.02;

    /// <summary>Size of a resize handle, anchored on each corner of the selection's box and clamped inside the screen.</summary>
    internal const double HandleSize = 10;

    /// <summary>Half-size of a resize handle's hit box (22x22 px on normal selections).</summary>
    internal const double HandleHitRadius = 11;

    /// <summary>Padding from <c>contentRect</c> edges so a resize handle and its stroke stay strictly inside the screen.</summary>
    private const double HandleClampPad = (HandleSize * 0.5) + 1.0;

    /// <summary>Radius of the move grip anchored on the inward-facing border of the selection's box.</summary>
    internal const double GripRadius = 8;

    /// <summary>Half-size of the move grip's hit area (22x22 px).</summary>
    internal const double GripHitRadius = 11;

    /// <summary>Padding from <c>contentRect</c> edges so the move grip and its stroke stay strictly inside the screen.</summary>
    private const double GripClampPad = GripRadius + 1.0;

    private static readonly IBrush BezelBrush = new ImmutableSolidColorBrush(Color.FromRgb(0x0B, 0x0C, 0x10));
    private static readonly IBrush EmptyScreenBrush = new ImmutableLinearGradientBrush(
        [new ImmutableGradientStop(0, Color.FromRgb(0x1E, 0x22, 0x2B)), new ImmutableGradientStop(1, Color.FromRgb(0x14, 0x16, 0x1C))],
        startPoint: new RelativePoint(0, 0, RelativeUnit.Relative),
        endPoint: new RelativePoint(1, 1, RelativeUnit.Relative));

    private static readonly IBrush ShadeBrush = new ImmutableSolidColorBrush(Colors.Black, 0.18);
    private static readonly IPen ZonePen = new ImmutablePen(new ImmutableSolidColorBrush(Colors.Black, 0.55), 1);
    private static readonly IPen LiveZonePen = new ImmutablePen(new ImmutableSolidColorBrush(Colors.White, 0.28), 1);
    private static readonly IPen FirstZonePen = new ImmutablePen(Brushes.White, 2);
    private static readonly IPen SelectedZonePen = new ImmutablePen(new ImmutableSolidColorBrush(PreviewDrawing.AccentColor), 2.5);
    private static readonly IBrush SelectedZoneFill = new ImmutableSolidColorBrush(PreviewDrawing.AccentColor, 0.14);
    private static readonly IBrush DragRegionFill = new ImmutableSolidColorBrush(PreviewDrawing.AccentColor, 0.20);
    private static readonly IPen DragRegionPen = new ImmutablePen(new ImmutableSolidColorBrush(PreviewDrawing.AccentColor), 2, new ImmutableDashStyle([5, 3], 0));
    private static readonly IPen ContentPen = new ImmutablePen(new ImmutableSolidColorBrush(Colors.White, 0.35), 1, new ImmutableDashStyle([4, 4], 0));
    private static readonly IBrush LabelBrush = Brushes.White;
    private static readonly Rgb IdleAverageGlow = new(0x6B, 0x5A, 0x44);
    private static readonly IBrush LabelShadowBrush = new ImmutableSolidColorBrush(Colors.Black, 0.7);
    private static readonly Typeface LabelTypeface = new(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold);
    private static readonly Rgb WalkDark = new(0x2A, 0x2E, 0x37);
    private static readonly Rgb WalkFirst = new(255, 0, 0);
    private static readonly IPen FirstBlockPen = new ImmutablePen(Brushes.White, 2);
    private static readonly IPen WalkBlockPen = new ImmutablePen(Brushes.White, 3);
    private static readonly IPen WalkZonePen = new ImmutablePen(Brushes.White, 2.5);
    private static readonly IPen SelectedBlockPen = new ImmutablePen(new ImmutableSolidColorBrush(PreviewDrawing.AccentColor), 2);
    private static readonly IPen SelectionBoundsPen = new ImmutablePen(new ImmutableSolidColorBrush(PreviewDrawing.AccentColor), 1.5, new ImmutableDashStyle([4, 3], 0));
    private static readonly IBrush HandleBrush = Brushes.White;
    private static readonly IPen HandlePen = new ImmutablePen(new ImmutableSolidColorBrush(PreviewDrawing.AccentColor), 1.5);
    private static readonly IPen GripArrowPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(0x1B, 0x12, 0x08)), 1.4);
    private static readonly IBrush EditPreviewFill = new ImmutableSolidColorBrush(PreviewDrawing.AccentColor, 0.28);
    private static readonly IBrush BadgeBrush = Brushes.White;
    private static readonly IBrush BadgeTextBrush = new ImmutableSolidColorBrush(Color.FromRgb(0x1B, 0x12, 0x08));

    private WriteableBitmap? _bitmap;
    private WriteableBitmap? _glowBitmap;
    private int[]? _glowAccum;
    private float[]? _glowBlurA;
    private float[]? _glowBlurB;
    private byte[]? _glowPixels;
    private readonly List<(RectN Zone, Rgb Color)> _glowCacheEntries = [];
    private Rect _glowCacheScreen;
    private Rect _glowCacheContent;
    private bool _glowCacheShowGlow;
    private bool _glowCacheShowAverageGlow;
    private Rgb _glowCacheAverageColor;
    private bool _glowCacheValid;
    private bool _glowCacheHasImage;
    private ScreenFrame? _bitmapFrame;
    private long _bitmapUploadCount;
    private readonly List<Rect> _groupBuffer = [];
    private readonly List<(string Text, Rect Rect)> _labelBuffer = [];
    private readonly BrushCache _brushes = new();
    private readonly List<LayerLanes> _lanes = [];
    private bool[] _selectedMask = [];
    private bool[] _excludedMask = [];
    // Which edge each zone of a light sits along, worked out once per zone list (a light's zones only change when its
    // layout does, and the stage redraws them with every preview frame).
    private static readonly ConditionalWeakTable<IReadOnlyList<RectN?>, int[]> ZoneEdges = new();

    private FormattedText? _firstBadgeText;
    private readonly TextLayoutCache _text = new(LabelTypeface);
    private DragMode _mode;
    private int _resizeCorner;
    private RectN _editFrom;
    private RectN _editTo;
    private (string LayerId, int Segment)? _pressHit;

    /// <summary>The segment the last plain click selected; a second press on it is a double-click (not after a drag).</summary>
    private (string LayerId, int Segment)? _lastClickHit;
    private bool _pressOnScreen;
    private KeyModifiers _pressModifiers;
    private int? _anchorSegment;
    private readonly List<(string LayerId, int Segment, Rect Block)> _blockHits = [];
    private Cursor? _moveCursor;
    private Cursor? _handCursor;
    private Cursor? _crossCursor;
    private Cursor? _resizeNwseCursor;
    private Cursor? _resizeNeswCursor;
    private Point _dragStartPoint;
    private Point _dragCurrentPoint;
    private Point _dragStartNorm;
    private Point _dragCurrentNorm;

    internal bool HasGlowBitmapForTesting => _glowBitmap is not null;

    internal int LastGlowDrawCallCountForTesting { get; private set; }

    internal long GlowRecomputeCountForTesting { get; private set; }

    internal long AverageGlowRecomputeCountForTesting { get; private set; }

    /// <summary>What a press on the preview turned into.</summary>
    private enum DragMode
    {
        None,

        /// <summary>Pressed, not moved yet: a click (selects) unless it turns into a drag.</summary>
        Pending,

        /// <summary>Drawing a new area for the selected segments.</summary>
        Draw,

        /// <summary>Moving the selected segments' areas with the grip.</summary>
        Move,

        /// <summary>Resizing the selected segments' areas with a corner handle.</summary>
        Resize,

        /// <summary>Dragging a light's 2D room-space position around the monitor.</summary>
        RoomMove,

        /// <summary>Scaling a light's 2D room-space footprint with a corner handle.</summary>
        RoomScale,

        /// <summary>Rotating a light's 2D room-space footprint with the top rotation handle.</summary>
        RoomRotate,
    }

    private bool IsDrawingRegion => _mode == DragMode.Draw;

    private bool HasSelectedSegments => SelectedSegments is { Count: > 0 };

    /// <summary>The lane each edge of a light is drawn in around the monitor (-1 when the light doesn't use that edge).</summary>
    private readonly record struct LayerLanes(int Left, int Right, int Top, int Bottom, int Detached, int DetachedCount)
    {
        public int Lane(int edge) => edge switch
        {
            0 => Left,
            1 => Right,
            2 => Top,
            3 => Bottom,
            _ => Detached,
        };
    }

    static ScreenPreview()
    {
        AffectsRender<ScreenPreview>(
            FrameProperty,
            ContentAreaProperty,
            LayersProperty,
            HighlightIdProperty,
            ShowLabelsProperty,
            ShowZonesProperty,
            ShowGlowProperty,
            ShowAverageGlowProperty,
            AverageGlowColorProperty,
            AllowRegionSelectionProperty,
            SelectedSegmentsProperty,
            ShowLightsAroundProperty,
            HighlightSegmentProperty,
            ShowSelectionBoundsProperty,
            IsRoomPlacementModeProperty);
        AffectsMeasure<ScreenPreview>(AspectRatioProperty, ShowGlowProperty, ShowLightsAroundProperty, IsRoomPlacementModeProperty);
    }

    public ICommand? ZonesEditedCommand
    {
        get => GetValue(ZonesEditedCommandProperty);
        set => SetValue(ZonesEditedCommandProperty, value);
    }

    public ICommand? LightPickedCommand
    {
        get => GetValue(LightPickedCommandProperty);
        set => SetValue(LightPickedCommandProperty, value);
    }

    public ICommand? SegmentSettingsRequestedCommand
    {
        get => GetValue(SegmentSettingsRequestedCommandProperty);
        set => SetValue(SegmentSettingsRequestedCommandProperty, value);
    }

    public ScreenFrame? Frame
    {
        get => GetValue(FrameProperty);
        set => SetValue(FrameProperty, value);
    }

    public RectN ContentArea
    {
        get => GetValue(ContentAreaProperty);
        set => SetValue(ContentAreaProperty, value);
    }

    public IReadOnlyList<PreviewLayer>? Layers
    {
        get => GetValue(LayersProperty);
        set => SetValue(LayersProperty, value);
    }

    public string? HighlightId
    {
        get => GetValue(HighlightIdProperty);
        set => SetValue(HighlightIdProperty, value);
    }

    public double AspectRatio
    {
        get => GetValue(AspectRatioProperty);
        set => SetValue(AspectRatioProperty, value);
    }

    public bool ShowLabels
    {
        get => GetValue(ShowLabelsProperty);
        set => SetValue(ShowLabelsProperty, value);
    }

    /// <summary>Draw the lights' zones (off shows the captured picture alone).</summary>
    public bool ShowZones
    {
        get => GetValue(ShowZonesProperty);
        set => SetValue(ShowZonesProperty, value);
    }

    /// <summary>Let the colours being sent glow around the monitor, as the lights do around the real one.</summary>
    public bool ShowGlow
    {
        get => GetValue(ShowGlowProperty);
        set => SetValue(ShowGlowProperty, value);
    }

    /// <summary>
    /// With <see cref="ShowGlow"/>, draws one even glow all round the monitor in <see cref="AverageGlowColor"/>
    /// instead of per-zone glows: what the lights show when every light follows the screen's average colour.
    /// </summary>
    public bool ShowAverageGlow
    {
        get => GetValue(ShowAverageGlowProperty);
        set => SetValue(ShowAverageGlowProperty, value);
    }

    /// <summary>The screen's average colour for <see cref="ShowAverageGlow"/>; null (idle) draws a dim neutral glow.</summary>
    public Rgb? AverageGlowColor
    {
        get => GetValue(AverageGlowColorProperty);
        set => SetValue(AverageGlowColorProperty, value);
    }

    /// <summary>When true, dragging across the screen draws and commits a normalized sampling <see cref="RectN"/>.</summary>
    public bool AllowRegionSelection
    {
        get => GetValue(AllowRegionSelectionProperty);
        set => SetValue(AllowRegionSelectionProperty, value);
    }

    /// <summary>When true, a plain click on a merged segment selects its whole group.</summary>
    public bool SelectGroupsTogether
    {
        get => GetValue(SelectGroupsTogetherProperty);
        set => SetValue(SelectGroupsTogetherProperty, value);
    }

    /// <summary>Visual segment indices highlighted on the currently highlighted layer.</summary>
    public IReadOnlyList<int>? SelectedSegments
    {
        get => GetValue(SelectedSegmentsProperty);
        set => SetValue(SelectedSegmentsProperty, value);
    }

    public ICommand? RegionCommittedCommand
    {
        get => GetValue(RegionCommittedCommandProperty);
        set => SetValue(RegionCommittedCommandProperty, value);
    }

    /// <summary>
    /// Draws every light around the monitor as blocks of colour, one per segment, along the edge its zones sit on
    /// (lamps and whole-screen lights as a row of squares underneath). With <see cref="HighlightId"/>, the other
    /// lights are dimmed and segment 1 of the highlighted light gets a white outline and a "1".
    /// </summary>
    public bool ShowLightsAround
    {
        get => GetValue(ShowLightsAroundProperty);
        set => SetValue(ShowLightsAroundProperty, value);
    }

    /// <summary>
    /// The highlighted light's visual segment lit by the orientation walk: its block is drawn lit (red for segment
    /// 1, white otherwise) and the rest dark, and its zone is outlined on the screen.
    /// </summary>
    public int? HighlightSegment
    {
        get => GetValue(HighlightSegmentProperty);
        set => SetValue(HighlightSegmentProperty, value);
    }

    /// <summary>Draws a dashed box around the area the highlighted light's selected segments sample.</summary>
    public bool ShowSelectionBounds
    {
        get => GetValue(ShowSelectionBoundsProperty);
        set => SetValue(ShowSelectionBoundsProperty, value);
    }

    /// <summary>Enables interactive 2D room-space placement (drag, scale, rotate, click-to-select) for all visible lights.</summary>
    public bool IsRoomPlacementMode
    {
        get => GetValue(IsRoomPlacementModeProperty);
        set => SetValue(IsRoomPlacementModeProperty, value);
    }

    public ICommand? RoomTransformCommittedCommand
    {
        get => GetValue(RoomTransformCommittedCommandProperty);
        set => SetValue(RoomTransformCommittedCommandProperty, value);
    }

    public RoomTransformEdit? LiveRoomTransform
    {
        get => GetValue(LiveRoomTransformProperty);
        set => SetValue(LiveRoomTransformProperty, value);
    }

    /// <summary>Room left around the monitor: generous room margin in Room Placement mode, glow/lights margin otherwise, else just the bezel.</summary>
    private double OuterMargin =>
        ShowLightsAround && IsRoomPlacementMode
            ? RoomPlacementMargin
            : ShowGlow || ShowLightsAround ? GlowMargin : BezelMargin;

    public bool HitTest(Point point) => (AllowRegionSelection || IsRoomPlacementMode) && IsHitTestVisible && new Rect(Bounds.Size).Contains(point);

    /// <summary>
    /// Where segment <paramref name="segment"/> of light <paramref name="layerId"/> was last drawn around the screen
    /// (with <see cref="ShowLightsAround"/>), in control coordinates; null if it wasn't drawn.
    /// </summary>
    public Rect? GetLightBlockRect(string layerId, int segment)
    {
        foreach (var (id, index, block) in _blockHits)
        {
            if (index == segment && id == layerId)
            {
                return block;
            }
        }

        return null;
    }

    /// <summary>Gets the rendered screen and content rectangles in control coordinates.</summary>
    public bool TryGetScreenRect(out Rect screen, out Rect content)
    {
        var ratio = AspectRatio > 0.1 ? AspectRatio : 16.0 / 9.0;
        var size = Bounds.Size;
        var margin = OuterMargin;
        if (size.Width < (2 * margin) + 8 || size.Height < (2 * margin) + 8)
        {
            screen = default;
            content = default;
            return false;
        }

        var width = Math.Min(size.Width - (2 * margin), (size.Height - (2 * margin)) * ratio);
        var height = width / ratio;
        screen = new Rect((size.Width - width) / 2, (size.Height - height) / 2, width, height);
        content = Map(ContentArea, screen);
        return true;
    }

    /// <summary>
    /// With <see cref="AllowRegionSelection"/>: a click on one of the highlighted light's areas or blocks selects that
    /// segment (Ctrl adds or removes, Shift selects a range), a double-click opens its settings, and a click on another
    /// light's block switches to that light. Dragging draws a new area for the selection, except from the selection's
    /// grip (moves its areas) or corner handles (resizes them).
    /// </summary>
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!TryGetScreenRect(out var screen, out var content))
        {
            return;
        }

        if (IsRoomPlacementMode)
        {
            OnRoomPointerPressed(e, screen);
            return;
        }

        if (!AllowRegionSelection)
        {
            return;
        }

        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        var pos = point.Position;
        _pressModifiers = e.KeyModifiers;
        _dragStartPoint = pos;
        _dragCurrentPoint = pos;
        _dragStartNorm = NormalizePoint(pos, content);
        _dragCurrentNorm = _dragStartNorm;

        _pressHit = content.Contains(pos)
            ? HitZone(pos, content) ?? HitBlock(pos)
            : HitBlock(pos) ?? HitZone(pos, content);
        _pressOnScreen = screen.Contains(pos) || content.Contains(pos);

        // A second plain click on the segment just clicked opens its settings (even on the selection's grip).
        if (e.ClickCount >= 2 && e.KeyModifiers == KeyModifiers.None && _pressHit is { } doubleHit &&
            doubleHit.LayerId == HighlightId && _lastClickHit == doubleHit)
        {
            _lastClickHit = null;
            if (SelectedSegments?.Contains(doubleHit.Segment) != true)
            {
                SelectSegment(doubleHit.Segment, KeyModifiers.None);
            }

            _mode = DragMode.None;
            if (SegmentSettingsRequestedCommand?.CanExecute(doubleHit.Segment) == true)
            {
                SegmentSettingsRequestedCommand.Execute(doubleHit.Segment);
            }

            e.Handled = true;
            return;
        }

        if (ShowSelectionBounds && TrySelectionUnion(content, out var unionN, out var unionPx))
        {
            var corner = HitCorner(unionPx, content, pos);
            if (corner >= 0 || HitGrip(unionPx, content, pos))
            {
                _mode = corner >= 0 ? DragMode.Resize : DragMode.Move;
                _resizeCorner = corner;
                _editFrom = unionN;
                _editTo = unionN;
                e.Pointer.Capture(this);
                e.Handled = true;
                return;
            }
        }

        if (!_pressOnScreen && _pressHit is null)
        {
            return;
        }

        _mode = DragMode.Pending;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!TryGetScreenRect(out var screen, out var content))
        {
            return;
        }

        if (IsRoomPlacementMode)
        {
            OnRoomPointerMoved(e, screen);
            return;
        }

        if (!AllowRegionSelection)
        {
            return;
        }

        var pos = e.GetPosition(this);
        if (_mode == DragMode.None)
        {
            UpdateHoverCursor(pos, screen, content);
            return;
        }

        _dragCurrentPoint = pos;
        _dragCurrentNorm = NormalizePoint(pos, content);
        switch (_mode)
        {
            case DragMode.Pending:
                if (Distance(_dragStartPoint, pos) >= MinDragPixels && _pressOnScreen && HasSelectedSegments)
                {
                    _mode = DragMode.Draw;
                }

                break;
            case DragMode.Move:
            {
                var dx = content.Width > 0 ? (pos.X - _dragStartPoint.X) / content.Width : 0;
                var dy = content.Height > 0 ? (pos.Y - _dragStartPoint.Y) / content.Height : 0;
                dx = Math.Clamp(dx, -_editFrom.X, 1.0 - _editFrom.Right);
                dy = Math.Clamp(dy, -_editFrom.Y, 1.0 - _editFrom.Bottom);
                _editTo = new RectN(_editFrom.X + dx, _editFrom.Y + dy, _editFrom.W, _editFrom.H);
                break;
            }

            case DragMode.Resize:
            {
                // The grabbed corner follows the pointer's movement (not its position), so it doesn't jump by the
                // handle's offset from the corner.
                var dx = content.Width > 0 ? (pos.X - _dragStartPoint.X) / content.Width : 0;
                var dy = content.Height > 0 ? (pos.Y - _dragStartPoint.Y) / content.Height : 0;
                var cornerX = _resizeCorner is 0 or 3 ? _editFrom.X : _editFrom.Right;
                var cornerY = _resizeCorner is 0 or 1 ? _editFrom.Y : _editFrom.Bottom;
                _editTo = ResizedRect(_editFrom, _resizeCorner, new Point(cornerX + dx, cornerY + dy));
                break;
            }
        }

        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        var mode = _mode;
        if (mode == DragMode.None)
        {
            return;
        }

        if (mode is DragMode.RoomMove or DragMode.RoomScale or DragMode.RoomRotate)
        {
            OnRoomPointerReleased(e);
            return;
        }

        _mode = DragMode.None;
        var pos = e.GetPosition(this);
        if (ReferenceEquals(e.Pointer.Captured, this))
        {
            e.Pointer.Capture(null);
        }

        InvalidateVisual();
        e.Handled = true;
        if (!AllowRegionSelection || !TryGetScreenRect(out _, out var content))
        {
            return;
        }

        _lastClickHit = null;
        switch (mode)
        {
            case DragMode.Pending:
                if (Distance(_dragStartPoint, pos) < MinDragPixels && _pressHit is { } hit)
                {
                    _lastClickHit = hit;
                    if (hit.LayerId == HighlightId)
                    {
                        SelectSegment(hit.Segment, _pressModifiers);
                    }
                    else
                    {
                        var pick = new PreviewPick(hit.LayerId, hit.Segment);
                        if (LightPickedCommand?.CanExecute(pick) == true)
                        {
                            LightPickedCommand.Execute(pick);
                        }
                    }
                }

                break;
            case DragMode.Draw:
                CommitDrawnRegion(pos, content);
                break;
            case DragMode.Move or DragMode.Resize when Distance(_dragStartPoint, pos) < MinDragPixels:
                // Pressing the grip without moving is a plain click on what is under it.
                if (_pressHit is { } gripHit && gripHit.LayerId == HighlightId)
                {
                    _lastClickHit = gripHit;
                    SelectSegment(gripHit.Segment, _pressModifiers);
                }

                break;
            case DragMode.Move:
            case DragMode.Resize:
                if (SelectedSegments is { Count: > 0 } selected && !SameRect(_editFrom, _editTo))
                {
                    var edit = new ZoneEdit([.. selected], _editFrom, _editTo);
                    if (ZonesEditedCommand?.CanExecute(edit) == true)
                    {
                        ZonesEditedCommand.Execute(edit);
                    }
                }

                break;
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _mode = DragMode.None;
        _roomEditLayerId = null;
        _roomDragged = false;
        SetCurrentValue(LiveRoomTransformProperty, null);
        InvalidateVisual();
    }

    private void CommitDrawnRegion(Point pos, Rect content)
    {
        if (!AllowRegionSelection || !HasSelectedSegments)
        {
            return;
        }

        var endNorm = NormalizePoint(pos, content);
        var pxDist = Distance(_dragStartPoint, pos);
        var normX = Math.Min(_dragStartNorm.X, endNorm.X);
        var normY = Math.Min(_dragStartNorm.Y, endNorm.Y);
        var normW = Math.Abs(endNorm.X - _dragStartNorm.X);
        var normH = Math.Abs(endNorm.Y - _dragStartNorm.Y);

        if (pxDist < MinDragPixels && normW < MinDragNormalized && normH < MinDragNormalized)
        {
            return;
        }

        var committed = new RectN(
            normX,
            normY,
            Math.Max(MinDragNormalized, normW),
            Math.Max(MinDragNormalized, normH)).Clamped();

        if (RegionCommittedCommand?.CanExecute(committed) == true)
        {
            RegionCommittedCommand.Execute(committed);
        }
    }

    /// <summary>Click selection on the highlighted light, like the device drawing: plain, Ctrl (toggle) or Shift (range).</summary>
    private void SelectSegment(int segment, KeyModifiers modifiers)
    {
        var current = SelectedSegments ?? [];
        var next = new SortedSet<int>();
        if (modifiers.HasFlag(KeyModifiers.Shift))
        {
            if (modifiers.HasFlag(KeyModifiers.Control))
            {
                next.UnionWith(current);
            }

            var anchor = _anchorSegment ?? segment;
            for (var i = Math.Min(anchor, segment); i <= Math.Max(anchor, segment); i++)
            {
                next.Add(i);
            }
        }
        else if (modifiers.HasFlag(KeyModifiers.Control))
        {
            next.UnionWith(current);
            if (next.Remove(segment))
            {
                if (_anchorSegment == segment)
                {
                    _anchorSegment = next.Count > 0 ? next.Max : null;
                }
            }
            else
            {
                next.Add(segment);
                _anchorSegment = segment;
            }
        }
        else
        {
            if (SelectGroupsTogether && HighlightId is { } id && Layers is { } layers &&
                FindLayer(layers, id) is { Leaders: { } leaders } && (uint)segment < (uint)leaders.Count)
            {
                var leader = leaders[segment];
                for (var i = 0; i < leaders.Count; i++)
                {
                    if (leaders[i] == leader)
                    {
                        next.Add(i);
                    }
                }
            }
            else
            {
                next.Add(segment);
            }

            _anchorSegment = segment;
        }

        SetCurrentValue(SelectedSegmentsProperty, next.ToArray());
    }

    /// <summary>The highlighted light's smallest area under <paramref name="pos"/> (areas can overlap).</summary>
    private (string LayerId, int Segment)? HitZone(Point pos, Rect content)
    {
        if (HighlightId is not { } id || Layers is not { } layers || FindLayer(layers, id) is not { } layer)
        {
            return null;
        }

        (string, int)? best = null;
        var bestArea = double.MaxValue;
        for (var i = 0; i < layer.Zones.Count; i++)
        {
            if (layer.Zones[i] is RectN zone)
            {
                var rect = Map(zone, content);
                var area = rect.Width * rect.Height;
                if (rect.Contains(pos) && area < bestArea)
                {
                    best = (id, i);
                    bestArea = area;
                }
            }
        }

        return best;
    }

    /// <summary>The block drawn around the screen under <paramref name="pos"/> (the highlighted light's are drawn last, on top).</summary>
    private (string LayerId, int Segment)? HitBlock(Point pos)
    {
        if (!ShowLightsAround)
        {
            return null;
        }

        for (var i = _blockHits.Count - 1; i >= 0; i--)
        {
            var (layerId, segment, block) = _blockHits[i];
            if (block.Inflate(1.5).Contains(pos))
            {
                return (layerId, segment);
            }
        }

        return null;
    }

    /// <summary>The selected segments' areas together, in normalized and in control coordinates.</summary>
    private bool TrySelectionUnion(Rect content, out RectN normalized, out Rect pixels)
    {
        normalized = default;
        pixels = default;
        if (SelectedSegments is not { Count: > 0 } selected || HighlightId is not { } id || Layers is not { } layers ||
            FindLayer(layers, id) is not { } layer)
        {
            return false;
        }

        double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
        foreach (var index in selected)
        {
            if ((uint)index < (uint)layer.Zones.Count && layer.Zones[index] is RectN zone)
            {
                x0 = Math.Min(x0, zone.X);
                y0 = Math.Min(y0, zone.Y);
                x1 = Math.Max(x1, zone.Right);
                y1 = Math.Max(y1, zone.Bottom);
            }
        }

        if (x0 > x1 || y0 > y1)
        {
            return false;
        }

        normalized = new RectN(x0, y0, x1 - x0, y1 - y0);
        pixels = Map(normalized, content);
        return true;
    }

    /// <summary>Centres of the four resize handles (top-left, top-right, bottom-right, bottom-left), anchored on the box corners and clamped inside <paramref name="contentRect"/>.</summary>
    internal static Point[] HandleCentres(Rect union, Rect contentRect)
    {
        return
        [
            ClampInside(new Point(union.Left, union.Top), contentRect, HandleClampPad),
            ClampInside(new Point(union.Right, union.Top), contentRect, HandleClampPad),
            ClampInside(new Point(union.Right, union.Bottom), contentRect, HandleClampPad),
            ClampInside(new Point(union.Left, union.Bottom), contentRect, HandleClampPad),
        ];
    }

    internal static int HitCorner(Rect union, Rect contentRect, Point pos)
    {
        var centres = HandleCentres(union, contentRect);
        var dx = Math.Abs(centres[1].X - centres[0].X);
        var dy = Math.Abs(centres[3].Y - centres[0].Y);
        var rx = dx < HandleHitRadius * 2 ? Math.Max(1.0, (dx * 0.5) - 0.5) : HandleHitRadius;
        var ry = dy < HandleHitRadius * 2 ? Math.Max(1.0, (dy * 0.5) - 0.5) : HandleHitRadius;

        var best = -1;
        var bestDistSq = double.MaxValue;
        for (var i = 0; i < centres.Length; i++)
        {
            var offX = Math.Abs(pos.X - centres[i].X);
            var offY = Math.Abs(pos.Y - centres[i].Y);
            if (offX <= rx && offY <= ry)
            {
                var distSq = (offX * offX) + (offY * offY);
                if (distSq < bestDistSq)
                {
                    bestDistSq = distSq;
                    best = i;
                }
            }
        }

        return best;
    }

    /// <summary>Centre of the move grip, anchored on the inward-facing border of <paramref name="union"/> and clamped inside <paramref name="contentRect"/>.</summary>
    internal static Point MoveGripCentre(Rect union, Rect contentRect)
    {
        var width = Math.Max(1.0, contentRect.Width);
        var height = Math.Max(1.0, contentRect.Height);
        var distTop = Math.Max(0, union.Top - contentRect.Top) / height;
        var distBottom = Math.Max(0, contentRect.Bottom - union.Bottom) / height;
        var distLeft = Math.Max(0, union.Left - contentRect.Left) / width;
        var distRight = Math.Max(0, contentRect.Right - union.Right) / width;

        // Pick the side with the most room toward the screen interior (ties break Top -> Bottom -> Right -> Left).
        var best = distTop;
        var anchor = new Point(union.Center.X, union.Top);
        if (distBottom > best)
        {
            best = distBottom;
            anchor = new Point(union.Center.X, union.Bottom);
        }

        if (distRight > best)
        {
            best = distRight;
            anchor = new Point(union.Right, union.Center.Y);
        }

        if (distLeft > best)
        {
            anchor = new Point(union.Left, union.Center.Y);
        }

        return ClampInside(anchor, contentRect, GripClampPad);
    }

    internal static bool HitGrip(Rect union, Rect contentRect, Point pos)
    {
        var grip = MoveGripCentre(union, contentRect);
        return Math.Abs(pos.X - grip.X) <= GripHitRadius && Math.Abs(pos.Y - grip.Y) <= GripHitRadius;
    }

    private static Point ClampInside(Point point, Rect bounds, double pad)
    {
        var x = bounds.Width <= pad * 2
            ? bounds.Center.X
            : Math.Clamp(point.X, bounds.Left + pad, bounds.Right - pad);
        var y = bounds.Height <= pad * 2
            ? bounds.Center.Y
            : Math.Clamp(point.Y, bounds.Top + pad, bounds.Bottom - pad);
        return new Point(x, y);
    }

    /// <summary>The box with <paramref name="corner"/> dragged to <paramref name="pointer"/> and the opposite corner fixed.</summary>
    private static RectN ResizedRect(RectN from, int corner, Point pointer)
    {
        var fixedX = corner is 0 or 3 ? from.Right : from.X;
        var fixedY = corner is 0 or 1 ? from.Bottom : from.Y;
        var px = Math.Clamp(pointer.X, 0, 1);
        var py = Math.Clamp(pointer.Y, 0, 1);

        // The dragged corner never crosses the fixed one: the box keeps a minimum size instead of flipping.
        double x0, x1, y0, y1;
        if (corner is 0 or 3)
        {
            x1 = fixedX;
            x0 = Math.Min(px, fixedX - MinDragNormalized);
        }
        else
        {
            x0 = fixedX;
            x1 = Math.Max(px, fixedX + MinDragNormalized);
        }

        if (corner is 0 or 1)
        {
            y1 = fixedY;
            y0 = Math.Min(py, fixedY - MinDragNormalized);
        }
        else
        {
            y0 = fixedY;
            y1 = Math.Max(py, fixedY + MinDragNormalized);
        }

        x0 = Math.Max(0, x0);
        y0 = Math.Max(0, y0);
        x1 = Math.Min(1, x1);
        y1 = Math.Min(1, y1);
        return new RectN(x0, y0, Math.Max(MinDragNormalized, x1 - x0), Math.Max(MinDragNormalized, y1 - y0));
    }

    private void UpdateHoverCursor(Point pos, Rect screen, Rect content)
    {
        Cursor? cursor = null;
        if (ShowSelectionBounds && TrySelectionUnion(content, out _, out var unionPx))
        {
            var corner = HitCorner(unionPx, content, pos);
            if (corner >= 0)
            {
                cursor = corner is 0 or 2
                    ? _resizeNwseCursor ??= new Cursor(StandardCursorType.TopLeftCorner)
                    : _resizeNeswCursor ??= new Cursor(StandardCursorType.TopRightCorner);
            }
            else if (HitGrip(unionPx, content, pos))
            {
                cursor = _moveCursor ??= new Cursor(StandardCursorType.SizeAll);
            }
        }

        if (cursor is null && !content.Contains(pos) && HitBlock(pos) is not null)
        {
            cursor = _handCursor ??= new Cursor(StandardCursorType.Hand);
        }

        if (cursor is null)
        {
            if (!HasSelectedSegments)
            {
                if (HitZone(pos, content) is not null || HitBlock(pos) is not null)
                {
                    cursor = _handCursor ??= new Cursor(StandardCursorType.Hand);
                }
            }
            else if (screen.Contains(pos) || content.Contains(pos))
            {
                cursor = _crossCursor ??= new Cursor(StandardCursorType.Cross);
            }
            else if (HitBlock(pos) is not null)
            {
                cursor = _handCursor ??= new Cursor(StandardCursorType.Hand);
            }
        }

        if (!ReferenceEquals(Cursor, cursor))
        {
            Cursor = cursor;
        }
    }

    private static double Distance(Point a, Point b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }

    private static bool SameRect(RectN a, RectN b) =>
        Math.Abs(a.X - b.X) < 1e-6 && Math.Abs(a.Y - b.Y) < 1e-6 && Math.Abs(a.W - b.W) < 1e-6 && Math.Abs(a.H - b.H) < 1e-6;

    private static Point NormalizePoint(Point pos, Rect content)
    {
        if (content.Width <= 0 || content.Height <= 0)
        {
            return default;
        }

        var nx = Math.Clamp((pos.X - content.X) / content.Width, 0, 1);
        var ny = Math.Clamp((pos.Y - content.Y) / content.Height, 0, 1);
        return new Point(nx, ny);
    }

    /// <summary>Colour for segment <paramref name="index"/> of <paramref name="count"/> when no live colour is known: a rainbow from red at the first segment.</summary>
    public static Rgb PlaceholderColor(int index, int count) =>
        Rgb.FromHsv(count <= 1 ? 0.08 : index / (double)count * 0.8, 0.75, 0.95);

    protected override Size MeasureOverride(Size availableSize)
    {
        var ratio = AspectRatio > 0.1 ? AspectRatio : 16.0 / 9.0;
        var margin = 2 * OuterMargin;
        var width = double.IsInfinity(availableSize.Width) ? 640 : availableSize.Width;
        var height = (Math.Max(0, width - margin) / ratio) + margin;
        if (!double.IsInfinity(availableSize.Height) && height > availableSize.Height)
        {
            height = availableSize.Height;
            width = (Math.Max(0, height - margin) * ratio) + margin;
        }

        return new Size(width, height);
    }

    internal bool HasBitmap => _bitmap is not null;

    internal long BitmapUploadCount => _bitmapUploadCount;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == FrameProperty)
        {
            var next = change.GetNewValue<ScreenFrame?>();
            if (next is null)
            {
                _bitmapFrame = null;
            }
            else
            {
                UpdateBitmap(next);
            }
        }
        else if (change.Property == ShowGlowProperty || change.Property == ShowAverageGlowProperty)
        {
            InvalidateGlowCache();
        }
        else if (change.Property == IsRoomPlacementModeProperty && !change.GetNewValue<bool>())
        {
            if (_mode is DragMode.RoomMove or DragMode.RoomScale or DragMode.RoomRotate)
            {
                _mode = DragMode.None;
            }

            _roomEditLayerId = null;
            _roomEditLayout = null;
            _roomDragged = false;
            SetCurrentValue(LiveRoomTransformProperty, null);
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_bitmap is null && Frame is { } frame)
        {
            UpdateBitmap(frame);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _bitmap?.Dispose();
        _bitmap = null;
        _glowBitmap?.Dispose();
        _glowBitmap = null;
        InvalidateGlowCache();
        ClearRoomGeometryCache();
        _bitmapFrame = null;
    }

    public override void Render(DrawingContext context)
    {
        if (!TryGetScreenRect(out var screen, out var contentRect))
        {
            return;
        }

        var content = ContentArea;
        var layers = Layers;
        if (ShowGlow && ShowAverageGlow)
        {
            DrawAverageGlow(context, screen);
        }
        else if (ShowGlow && layers is not null)
        {
            DrawGlow(context, screen, contentRect, layers);
        }

        _blockHits.Clear();
        _roomHits.Clear();
        if (_roomGeometryCache.Count > 0 && (!ShowLightsAround || layers is not { Count: > 0 }))
        {
            ClearRoomGeometryCache();
        }

        if (ShowLightsAround && !IsRoomPlacementMode && layers is { Count: > 0 })
        {
            // Outside placement mode the lights hang behind the monitor, so they never cover the screen preview or its zones.
            DrawRoomPlacedLights(context, screen, layers);
        }

        context.DrawRectangle(BezelBrush, null, screen.Inflate(BezelMargin), 8, 8);

        using (context.PushClip(new RoundedRect(screen, 4)))
        {
            var live = _bitmap is not null && Frame is not null;
            if (live)
            {
                context.DrawImage(_bitmap!, new Rect(0, 0, _bitmap!.PixelSize.Width, _bitmap.PixelSize.Height), screen);
                if (ShowZones)
                {
                    context.FillRectangle(ShadeBrush, screen);
                }
            }
            else
            {
                context.FillRectangle(EmptyScreenBrush, screen);
            }

            if (content.W < 0.999 || content.H < 0.999)
            {
                context.DrawRectangle(ContentPen, contentRect);
            }

            if (layers is not null && ShowZones)
            {
                var roomMode = IsRoomPlacementMode;
                var showLabels = ShowLabels && !roomMode;
                using (context.PushOpacity(roomMode ? 0.28 : 1.0))
                {
                    var highlight = HighlightId;
                    if (highlight is null)
                    {
                        for (var i = 0; i < layers.Count; i++)
                        {
                            var layer = layers[i];
                            var opacity = layer.Enabled ? 1.0 : 0.45;
                            using (context.PushOpacity(opacity))
                            {
                                DrawLayer(context, layer, contentRect, showLabels, live, isHighlightedLayer: false);
                            }
                        }
                    }
                    else
                    {
                        PreviewLayer? highlighted = null;
                        for (var i = 0; i < layers.Count; i++)
                        {
                            var layer = layers[i];
                            if (layer.Id == highlight)
                            {
                                highlighted = layer;
                                continue;
                            }

                            using (context.PushOpacity(0.22))
                            {
                                DrawLayer(context, layer, contentRect, false, live, isHighlightedLayer: false);
                            }
                        }

                        if (highlighted is not null)
                        {
                            var opacity = highlighted.Enabled ? 1.0 : 0.45;
                            using (context.PushOpacity(opacity))
                            {
                                DrawLayer(context, highlighted, contentRect, showLabels, live, isHighlightedLayer: true);
                            }
                        }
                    }
                }
            }

            if (layers is not null && !IsRoomPlacementMode && HighlightId is { } highlightId && FindLayer(layers, highlightId) is { } target)
            {
                if (ShowSelectionBounds)
                {
                    DrawSelectionBounds(context, target, contentRect);
                }

                if (HighlightSegment is int walk && (uint)walk < (uint)target.Zones.Count && target.Zones[walk] is RectN walkZone)
                {
                    var box = Map(walkZone, contentRect).Deflate(1.25);
                    if (box.Width > 0 && box.Height > 0)
                    {
                        context.DrawRectangle(WalkZonePen, box, 2);
                    }
                }
            }

            if (_mode is DragMode.Move or DragMode.Resize && AllowRegionSelection)
            {
                DrawEditPreview(context, contentRect);
            }

            if (IsDrawingRegion && AllowRegionSelection && HasSelectedSegments)
            {
                var dx = _dragCurrentPoint.X - _dragStartPoint.X;
                var dy = _dragCurrentPoint.Y - _dragStartPoint.Y;
                if (Math.Sqrt((dx * dx) + (dy * dy)) >= MinDragPixels)
                {
                    var previewRect = new RectN(
                        Math.Min(_dragStartNorm.X, _dragCurrentNorm.X),
                        Math.Min(_dragStartNorm.Y, _dragCurrentNorm.Y),
                        Math.Max(MinDragNormalized, Math.Abs(_dragCurrentNorm.X - _dragStartNorm.X)),
                        Math.Max(MinDragNormalized, Math.Abs(_dragCurrentNorm.Y - _dragStartNorm.Y))).Clamped();
                    context.DrawRectangle(DragRegionFill, DragRegionPen, Map(previewRect, contentRect), 3, 3);
                }
            }
        }

        if (ShowLightsAround && layers is { Count: > 0 })
        {
            DrawLightsAround(context, screen, contentRect, layers);
            if (IsRoomPlacementMode)
            {
                DrawRoomPlacedLights(context, screen, layers);
                DrawRoomPlacedOverlays(context);
            }
        }

        if (!IsRoomPlacementMode && AllowRegionSelection && ShowSelectionBounds && _mode is not (DragMode.Move or DragMode.Resize) &&
            TrySelectionUnion(contentRect, out _, out var handlesFor))
        {
            DrawSelectionHandles(context, handlesFor, contentRect);
        }
    }

    /// <summary>Where the selected areas land while they are moved or resized: dashed boxes over the screen.</summary>
    private void DrawEditPreview(DrawingContext context, Rect content)
    {
        if (SelectedSegments is not { Count: > 0 } selected || HighlightId is not { } id || Layers is not { } layers ||
            FindLayer(layers, id) is not { } layer)
        {
            return;
        }

        var edit = new ZoneEdit([], _editFrom, _editTo);
        foreach (var index in selected)
        {
            if ((uint)index < (uint)layer.Zones.Count && layer.Zones[index] is RectN zone)
            {
                context.DrawRectangle(EditPreviewFill, DragRegionPen, Map(edit.Map(zone), content).Deflate(0.5), 2, 2);
            }
        }

        context.DrawRectangle(SelectionBoundsPen, Map(_editTo, content).Inflate(2), 3);
    }

    /// <summary>The move grip on the inward-facing border of the selection's box and a resize handle clamped to each corner.</summary>
    private static void DrawSelectionHandles(DrawingContext context, Rect union, Rect contentRect)
    {
        foreach (var centre in HandleCentres(union, contentRect))
        {
            var handle = new Rect(centre.X - (HandleSize * 0.5), centre.Y - (HandleSize * 0.5), HandleSize, HandleSize);
            context.DrawRectangle(HandleBrush, HandlePen, handle, 1.5, 1.5);
        }

        var c = MoveGripCentre(union, contentRect);
        context.DrawEllipse(HandleBrush, HandlePen, c, GripRadius, GripRadius);
        const double arm = 4.5;
        context.DrawLine(GripArrowPen, new Point(c.X - arm, c.Y), new Point(c.X + arm, c.Y));
        context.DrawLine(GripArrowPen, new Point(c.X, c.Y - arm), new Point(c.X, c.Y + arm));
    }

    private static PreviewLayer? FindLayer(IReadOnlyList<PreviewLayer> layers, string id)
    {
        for (var i = 0; i < layers.Count; i++)
        {
            if (layers[i].Id == id)
            {
                return layers[i];
            }
        }

        return null;
    }

    /// <summary>A dashed box around the union of the selected segments' zones: the area they sample together.</summary>
    private void DrawSelectionBounds(DrawingContext context, PreviewLayer layer, Rect content)
    {
        if (SelectedSegments is not { Count: > 0 } selected)
        {
            return;
        }

        Rect? union = null;
        for (var i = 0; i < selected.Count; i++)
        {
            var index = selected[i];
            if ((uint)index < (uint)layer.Zones.Count && layer.Zones[index] is RectN zone)
            {
                var rect = Map(zone, content);
                union = union is { } u ? u.Union(rect) : rect;
            }
        }

        if (union is { } bounds && bounds.Width >= 0 && bounds.Height >= 0)
        {
            context.DrawRectangle(SelectionBoundsPen, bounds.Inflate(2), 3);
        }
    }

    /// <summary>
    /// Which edge segment <paramref name="index"/>'s light sits along: 0 left, 1 right, 2 top, 3 bottom, or
    /// <see cref="DetachedEdge"/> for a light that isn't along an edge (a lamp following the whole screen or its
    /// centre). Neighbouring zones tell which way the run goes: slices stacked vertically (same X and width) sit on
    /// the left or right, slices side by side (same Y and height) on the top or bottom; full-height columns or
    /// full-width rows split the whole screen, and zones far from every edge are detached.
    /// </summary>
    private static int[] EdgesOf(IReadOnlyList<RectN?> zones) => ZoneEdges.GetValue(zones, static z =>
    {
        var edges = new int[z.Count];
        for (var i = 0; i < edges.Length; i++)
        {
            edges[i] = ClassifyZone(z, i);
        }

        return edges;
    });

    private static int ClassifyZone(IReadOnlyList<RectN?> zones, int index)
    {
        if (zones[index] is not RectN zone)
        {
            return DetachedEdge;
        }

        if (zone.W >= 0.6 && zone.H >= 0.6)
        {
            return DetachedEdge;
        }

        var vertical = zone.H >= zone.W;
        if (Neighbour(zones, index - 1) is RectN before && TryAxis(zone, before, out var axis))
        {
            vertical = axis;
        }
        else if (Neighbour(zones, index + 1) is RectN after && TryAxis(zone, after, out axis))
        {
            vertical = axis;
        }

        if (vertical)
        {
            var left = zone.X;
            var right = 1 - zone.Right;
            return zone.W >= 0.6 || !(Math.Min(left, right) <= 0.2) ? DetachedEdge : left <= right ? 0 : 1;
        }

        var top = zone.Y;
        var bottom = 1 - zone.Bottom;
        return zone.H >= 0.6 || !(Math.Min(top, bottom) <= 0.2) ? DetachedEdge : top <= bottom ? 2 : 3;

        static RectN? Neighbour(IReadOnlyList<RectN?> zones, int i) => (uint)i < (uint)zones.Count ? zones[i] : null;

        static bool TryAxis(RectN a, RectN b, out bool vertical)
        {
            const double eps = 1e-6;
            if (Math.Abs(a.X - b.X) < eps && Math.Abs(a.W - b.W) < eps && Math.Abs(a.Y - b.Y) >= eps)
            {
                vertical = true;
                return true;
            }

            if (Math.Abs(a.Y - b.Y) < eps && Math.Abs(a.H - b.H) < eps && Math.Abs(a.X - b.X) >= eps)
            {
                vertical = false;
                return true;
            }

            vertical = false;
            return false;
        }
    }

    /// <summary>
    /// Every light drawn around the monitor, one block per segment, in the colour sent to it (or its placeholder).
    /// Lights sharing an edge get their own lane, further out. The highlighted light is drawn last at full opacity.
    /// </summary>
    private void DrawLightsAround(DrawingContext context, Rect screen, Rect content, IReadOnlyList<PreviewLayer> layers)
    {
        using var clip = context.PushClip(new Rect(Bounds.Size));
        var maxLanes = Math.Max(1, (int)((GlowMargin - BezelMargin - LightGap - LightThickness) / (LightThickness + LaneGap)) + 1);
        Span<int> used = stackalloc int[4];
        _lanes.Clear();
        for (var li = 0; li < layers.Count; li++)
        {
            if (IsLayerRoomPlaced(layers[li]))
            {
                _lanes.Add(new LayerLanes(-1, -1, -1, -1, -1, 0));
                continue;
            }

            var zones = layers[li].PlacementZones ?? layers[li].Zones;
            var mask = 0;
            var detached = 0;
            for (var i = 0; i < zones.Count; i++)
            {
                if (zones[i] is RectN)
                {
                    var edge = EdgesOf(zones)[i];
                    if (edge == DetachedEdge)
                    {
                        detached++;
                    }
                    else
                    {
                        mask |= 1 << edge;
                    }
                }
            }

            var leftLane = (mask & 1) != 0 ? TakeLane(used, 0, maxLanes) : -1;
            var rightLane = (mask & 2) != 0 ? TakeLane(used, 1, maxLanes) : -1;
            var topLane = (mask & 4) != 0 ? TakeLane(used, 2, maxLanes) : -1;
            var bottomLane = (mask & 8) != 0 ? TakeLane(used, 3, maxLanes) : -1;
            var detachedLane = detached > 0 ? TakeLane(used, 3, maxLanes) : -1;
            _lanes.Add(new LayerLanes(leftLane, rightLane, topLane, bottomLane, detachedLane, detached));
        }

        var highlight = HighlightId;
        var highlightedIndex = -1;
        for (var li = 0; li < layers.Count; li++)
        {
            var layer = layers[li];
            if (highlight is not null && layer.Id == highlight)
            {
                highlightedIndex = li;
                continue;
            }

            if (IsLayerRoomPlaced(layer))
            {
                continue;
            }

            var baseOpacity = highlight is null ? 1.0 : (IsRoomPlacementMode ? 0.78 : 0.3);
            var opacity = baseOpacity * (layer.Enabled ? 1.0 : 0.45);
            using (context.PushOpacity(opacity))
            {
                DrawLightAround(context, layer, _lanes[li], screen, content, isHighlighted: false);
            }
        }

        if (highlightedIndex >= 0)
        {
            var highlightedLayer = layers[highlightedIndex];
            if (!IsLayerRoomPlaced(highlightedLayer))
            {
                DrawLightAround(context, highlightedLayer, _lanes[highlightedIndex], screen, content, isHighlighted: true);
            }
        }
    }

    /// <summary>The next lane along <paramref name="edge"/> (lights beyond the last lane share it).</summary>
    private static int TakeLane(Span<int> used, int edge, int maxLanes) => Math.Min(used[edge]++, maxLanes - 1);

    private void DrawLightAround(DrawingContext context, PreviewLayer layer, LayerLanes lanes, Rect screen, Rect content, bool isHighlighted)
    {
        var zones = layer.PlacementZones ?? layer.Zones;
        var colors = layer.Colors;
        var count = zones.Count;
        var walk = isHighlighted && HighlightSegment is int w && (uint)w < (uint)count ? HighlightSegment : null;
        var selected = isHighlighted ? MarkSelected(count) : null;
        var excluded = walk is null ? MarkExcluded(count, layer.ExcludedSegments) : null;
        var slots = Math.Min(lanes.DetachedCount, MaxDetachedSquares);
        var detachedIndex = 0;
        var lastSlot = -1;
        Rect? firstBlock = null;

        for (var i = 0; i < count; i++)
        {
            if (zones[i] is not RectN zone)
            {
                continue;
            }

            var edge = EdgesOf(zones)[i];
            Rect block;
            if (edge == DetachedEdge)
            {
                var slot = lanes.DetachedCount <= slots ? detachedIndex : (int)((long)detachedIndex * slots / lanes.DetachedCount);
                detachedIndex++;
                if (slot == lastSlot)
                {
                    // Squeezed into the same square as the previous segment.
                    continue;
                }

                lastSlot = slot;
                block = DetachedBlock(screen, lanes.Detached, slot, slots);
            }
            else
            {
                block = EdgeBlock(edge, lanes.Lane(edge), zone, screen, content);
            }

            if (!(block.Width > 0 && block.Height > 0))
            {
                continue;
            }

            if (excluded is not null && excluded[i])
            {
                context.DrawRectangle(PreviewDrawing.ExcludedFillBrush, PreviewDrawing.ExcludedOutlinePen, block, 2, 2);
                PreviewDrawing.DrawExcludedHatch(context, block, isCircle: false);
            }
            else
            {
                Rgb rgb;
                IPen? pen = null;
                if (walk is int lit)
                {
                    rgb = i == lit ? (i == 0 ? WalkFirst : Rgb.White) : WalkDark;
                    if (i == lit)
                    {
                        pen = WalkBlockPen;
                    }
                }
                else
                {
                    rgb = colors is not null && i < colors.Count ? colors[i] : PlaceholderColor(i, count);
                }

                context.DrawRectangle(_brushes.Get(rgb), pen, block, 2, 2);
            }

            _blockHits.Add((layer.Id, i, block));
            if (selected is not null && selected[i])
            {
                context.DrawRectangle(SelectedBlockPen, block.Inflate(1.5), 3);
            }

            if (i == 0)
            {
                firstBlock = block;
            }
        }

        if (isHighlighted && firstBlock is { } first)
        {
            context.DrawRectangle(FirstBlockPen, first.Inflate(1.5), 3);
            DrawFirstBadge(context, first);
        }
    }

    /// <summary>Marks the excluded visual segments in a reused buffer (null when none are excluded).</summary>
    private bool[]? MarkExcluded(int count, IReadOnlyList<int>? excluded)
    {
        if (excluded is not { Count: > 0 } || count == 0)
        {
            return null;
        }

        if (_excludedMask.Length < count)
        {
            _excludedMask = new bool[count];
        }
        else
        {
            Array.Clear(_excludedMask, 0, count);
        }

        for (var i = 0; i < excluded.Count; i++)
        {
            if ((uint)excluded[i] < (uint)count)
            {
                _excludedMask[excluded[i]] = true;
            }
        }

        return _excludedMask;
    }

    /// <summary>Marks the selected visual segments in a reused buffer (null when nothing is selected).</summary>
    private bool[]? MarkSelected(int count)
    {
        if (SelectedSegments is not { Count: > 0 } selected || count == 0)
        {
            return null;
        }

        if (_selectedMask.Length < count)
        {
            _selectedMask = new bool[count];
        }
        else
        {
            Array.Clear(_selectedMask, 0, count);
        }

        for (var i = 0; i < selected.Count; i++)
        {
            if ((uint)selected[i] < (uint)count)
            {
                _selectedMask[selected[i]] = true;
            }
        }

        return _selectedMask;
    }

    private static Rect EdgeBlock(int edge, int lane, RectN zone, Rect screen, Rect content)
    {
        var offset = BezelMargin + LightGap + (Math.Max(0, lane) * (LightThickness + LaneGap));
        if (edge is 0 or 1)
        {
            var y0 = Math.Max(screen.Top, content.Y + (zone.Y * content.Height));
            var y1 = Math.Min(screen.Bottom, content.Y + (zone.Bottom * content.Height));
            var inset = y1 - y0 > 3 ? 1 : 0;
            var x = edge == 0 ? screen.Left - offset - LightThickness : screen.Right + offset;
            return new Rect(x, y0 + inset, LightThickness, Math.Max(0, y1 - y0 - (2 * inset)));
        }

        var x0 = Math.Max(screen.Left, content.X + (zone.X * content.Width));
        var x1 = Math.Min(screen.Right, content.X + (zone.Right * content.Width));
        var insetX = x1 - x0 > 3 ? 1 : 0;
        var y = edge == 2 ? screen.Top - offset - LightThickness : screen.Bottom + offset;
        return new Rect(x0 + insetX, y, Math.Max(0, x1 - x0 - (2 * insetX)), LightThickness);
    }

    private static Rect DetachedBlock(Rect screen, int lane, int slot, int slots)
    {
        const double spacing = 2;
        var offset = BezelMargin + LightGap + (Math.Max(0, lane) * (LightThickness + LaneGap));
        var total = (slots * LightThickness) + (Math.Max(0, slots - 1) * spacing);
        var x0 = screen.Center.X - (total / 2);
        return new Rect(x0 + (slot * (LightThickness + spacing)), screen.Bottom + offset, LightThickness, LightThickness);
    }

    /// <summary>A small white "1" badge centred on segment 1's block.</summary>
    private void DrawFirstBadge(DrawingContext context, Rect block)
    {
        const double size = 13;
        _firstBadgeText ??= new FormattedText("1", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, LabelTypeface, 9.5, BadgeTextBrush);
        var centre = block.Center;
        context.DrawEllipse(BadgeBrush, null, centre, size / 2, size / 2);
        context.DrawText(_firstBadgeText, new Point(centre.X - (_firstBadgeText.Width / 2), centre.Y - (_firstBadgeText.Height / 2)));
    }

    private void InvalidateGlowCache()
    {
        _glowCacheValid = false;
        _glowCacheHasImage = false;
        _glowCacheAverageColor = default;
        _glowCacheEntries.Clear();
    }

    private bool IsGlowCacheMatch(Rect screen, Rect content, IReadOnlyList<PreviewLayer> layers)
    {
        if (!_glowCacheValid
            || (_glowCacheHasImage && _glowBitmap is null)
            || _glowCacheScreen != screen
            || _glowCacheContent != content
            || _glowCacheShowGlow != ShowGlow
            || _glowCacheShowAverageGlow != ShowAverageGlow)
        {
            return false;
        }

        var matched = 0;
        var cachedCount = _glowCacheEntries.Count;
        for (var li = 0; li < layers.Count; li++)
        {
            var layer = layers[li];
            if (!layer.Enabled || layer.Colors is not { Count: > 0 } colors)
            {
                continue;
            }

            var count = Math.Min(layer.Zones.Count, colors.Count);
            for (var i = 0; i < count; i++)
            {
                var rgb = colors[i];
                if (layer.Zones[i] is not RectN zone || rgb.Max < 6)
                {
                    continue;
                }

                if (matched >= cachedCount)
                {
                    return false;
                }

                var entry = _glowCacheEntries[matched++];
                if (entry.Zone != zone || entry.Color != rgb)
                {
                    return false;
                }
            }
        }

        return matched == cachedCount;
    }

    private void UpdateGlowCacheSnapshot(Rect screen, Rect content, IReadOnlyList<PreviewLayer> layers, bool hasImage)
    {
        _glowCacheScreen = screen;
        _glowCacheContent = content;
        _glowCacheShowGlow = ShowGlow;
        _glowCacheShowAverageGlow = ShowAverageGlow;
        _glowCacheAverageColor = default;
        _glowCacheHasImage = hasImage;
        _glowCacheValid = true;
        _glowCacheEntries.Clear();

        for (var li = 0; li < layers.Count; li++)
        {
            var layer = layers[li];
            if (!layer.Enabled || layer.Colors is not { Count: > 0 } colors)
            {
                continue;
            }

            var count = Math.Min(layer.Zones.Count, colors.Count);
            for (var i = 0; i < count; i++)
            {
                var rgb = colors[i];
                if (layer.Zones[i] is not RectN zone || rgb.Max < 6)
                {
                    continue;
                }

                _glowCacheEntries.Add((zone, rgb));
            }
        }
    }

    /// <summary>
    /// Light spilling around the monitor, as the lights behind it would cast it: each zone near an edge glows along
    /// that edge in the colour sent to it (a zone covering most of the screen glows all round). The bezel and screen
    /// are drawn on top, so only the light outside the monitor shows.
    /// </summary>
    private void DrawGlow(DrawingContext context, Rect screen, Rect content, IReadOnlyList<PreviewLayer> layers)
    {
        var glowBounds = screen.Inflate(GlowMargin);
        if (glowBounds.Width <= 0 || glowBounds.Height <= 0)
        {
            LastGlowDrawCallCountForTesting = 0;
            return;
        }

        if (IsGlowCacheMatch(screen, content, layers))
        {
            if (!_glowCacheHasImage)
            {
                LastGlowDrawCallCountForTesting = 0;
                return;
            }

            using var cachedClip = context.PushClip(new Rect(Bounds.Size));
            context.DrawImage(_glowBitmap!, new Rect(0, 0, GlowBufferWidth, GlowBufferHeight), glowBounds);
            LastGlowDrawCallCountForTesting = 1;
            return;
        }

        var reach = Math.Min(screen.Width, screen.Height) * 0.15;
        var scaleX = GlowBufferWidth / glowBounds.Width;
        var scaleY = GlowBufferHeight / glowBounds.Height;
        int[]? accum = null;
        var anySegment = false;

        for (var li = 0; li < layers.Count; li++)
        {
            var layer = layers[li];
            if (!layer.Enabled || layer.Colors is not { Count: > 0 } colors)
            {
                continue;
            }

            var count = Math.Min(layer.Zones.Count, colors.Count);
            for (var i = 0; i < count; i++)
            {
                var rgb = colors[i];
                if (layer.Zones[i] is not RectN zone || rgb.Max < 6)
                {
                    continue;
                }

                var rect = Map(zone, content).Intersect(screen);
                if (rect.Width <= 0 || rect.Height <= 0)
                {
                    continue;
                }

                Rect source;
                if (rect.Width >= screen.Width * 0.6 && rect.Height >= screen.Height * 0.6)
                {
                    source = screen;
                }
                else
                {
                    var toLeft = rect.Left - screen.Left;
                    var toRight = screen.Right - rect.Right;
                    var toTop = rect.Top - screen.Top;
                    var toBottom = screen.Bottom - rect.Bottom;
                    var nearest = Math.Min(Math.Min(toLeft, toRight), Math.Min(toTop, toBottom));
                    if (nearest > reach)
                    {
                        // A zone in the middle of the screen has no edge to light up.
                        continue;
                    }

                    if (nearest == toLeft)
                    {
                        source = new Rect(screen.Left, rect.Top, 2, rect.Height);
                    }
                    else if (nearest == toRight)
                    {
                        source = new Rect(screen.Right - 2, rect.Top, 2, rect.Height);
                    }
                    else if (nearest == toTop)
                    {
                        source = new Rect(rect.Left, screen.Top, rect.Width, 2);
                    }
                    else
                    {
                        source = new Rect(rect.Left, screen.Bottom - 2, rect.Width, 2);
                    }
                }

                var spread = source.Inflate(GlowSpread);
                var x0 = Math.Clamp((int)Math.Floor((spread.Left - glowBounds.Left) * scaleX), 0, GlowBufferWidth);
                var x1 = Math.Clamp((int)Math.Ceiling((spread.Right - glowBounds.Left) * scaleX), 0, GlowBufferWidth);
                var y0 = Math.Clamp((int)Math.Floor((spread.Top - glowBounds.Top) * scaleY), 0, GlowBufferHeight);
                var y1 = Math.Clamp((int)Math.Ceiling((spread.Bottom - glowBounds.Top) * scaleY), 0, GlowBufferHeight);
                if (x1 <= x0 || y1 <= y0)
                {
                    continue;
                }

                if (!anySegment)
                {
                    accum = _glowAccum ??= new int[GlowBufferWidth * GlowBufferHeight * 4];
                    Array.Clear(accum);
                    anySegment = true;
                }

                for (var y = y0; y < y1; y++)
                {
                    var idx = ((y * GlowBufferWidth) + x0) * 4;
                    for (var x = x0; x < x1; x++)
                    {
                        accum![idx] += rgb.B;
                        accum[idx + 1] += rgb.G;
                        accum[idx + 2] += rgb.R;
                        accum[idx + 3] += 1;
                        idx += 4;
                    }
                }
            }
        }

        if (!anySegment)
        {
            UpdateGlowCacheSnapshot(screen, content, layers, hasImage: false);
            LastGlowDrawCallCountForTesting = 0;
            return;
        }

        const int pixelCount = GlowBufferWidth * GlowBufferHeight;
        var blurA = _glowBlurA ??= new float[pixelCount * 4];
        var blurB = _glowBlurB ??= new float[pixelCount * 4];
        var pixels = _glowPixels ??= new byte[pixelCount * 4];

        const float alphaScale = GlowAlpha / 255f;
        for (var i = 0; i < pixelCount * 4; i += 4)
        {
            var count = accum![i + 3];
            if (count > 0)
            {
                var inv = alphaScale / count;
                blurA[i] = accum[i] * inv;
                blurA[i + 1] = accum[i + 1] * inv;
                blurA[i + 2] = accum[i + 2] * inv;
                blurA[i + 3] = GlowAlpha;
            }
            else
            {
                blurA[i] = 0f;
                blurA[i + 1] = 0f;
                blurA[i + 2] = 0f;
                blurA[i + 3] = 0f;
            }
        }

        // Scale the 46px Gaussian blur sigma (~GlowBlur / 2) into low-res buffer pixels for a 3-pass separable box blur.
        var sigmaDip = GlowBlur * 0.5;
        var radiusX = Math.Clamp((int)Math.Round((sigmaDip * scaleX) - 0.5), 1, 16);
        var radiusY = Math.Clamp((int)Math.Round((sigmaDip * scaleY) - 0.5), 1, 16);

        for (var pass = 0; pass < GlowBlurPasses; pass++)
        {
            BoxBlurHorizontal(blurA, blurB, GlowBufferWidth, GlowBufferHeight, radiusX);
            BoxBlurVertical(blurB, blurA, GlowBufferWidth, GlowBufferHeight, radiusY);
        }

        for (var i = 0; i < pixelCount * 4; i += 4)
        {
            var a = (byte)Math.Clamp((int)MathF.Round(blurA[i + 3]), 0, 255);
            pixels[i] = (byte)Math.Clamp((int)MathF.Round(blurA[i]), 0, a);
            pixels[i + 1] = (byte)Math.Clamp((int)MathF.Round(blurA[i + 1]), 0, a);
            pixels[i + 2] = (byte)Math.Clamp((int)MathF.Round(blurA[i + 2]), 0, a);
            pixels[i + 3] = a;
        }

        _glowBitmap ??= new WriteableBitmap(
            new PixelSize(GlowBufferWidth, GlowBufferHeight),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Premul);

        using (var locked = _glowBitmap.Lock())
        {
            const int rowBytes = GlowBufferWidth * 4;
            for (var y = 0; y < GlowBufferHeight; y++)
            {
                Marshal.Copy(pixels, y * rowBytes, locked.Address + (y * locked.RowBytes), rowBytes);
            }
        }

        UpdateGlowCacheSnapshot(screen, content, layers, hasImage: true);
        GlowRecomputeCountForTesting++;

        using var clip = context.PushClip(new Rect(Bounds.Size));
        context.DrawImage(_glowBitmap, new Rect(0, 0, GlowBufferWidth, GlowBufferHeight), glowBounds);
        LastGlowDrawCallCountForTesting = 1;
    }

    private static void BoxBlurHorizontal(float[] src, float[] dst, int width, int height, int radius)
    {
        var invWindow = 1f / ((2 * radius) + 1);
        var rowFloats = width * 4;
        var initEnd = Math.Min(radius, width - 1);

        for (var y = 0; y < height; y++)
        {
            var rowOffset = y * rowFloats;
            float sb = 0f, sg = 0f, sr = 0f, sa = 0f;

            for (var x = 0; x <= initEnd; x++)
            {
                var idx = rowOffset + (x * 4);
                sb += src[idx];
                sg += src[idx + 1];
                sr += src[idx + 2];
                sa += src[idx + 3];
            }

            for (var x = 0; x < width; x++)
            {
                var dstIdx = rowOffset + (x * 4);
                dst[dstIdx] = sb * invWindow;
                dst[dstIdx + 1] = sg * invWindow;
                dst[dstIdx + 2] = sr * invWindow;
                dst[dstIdx + 3] = sa * invWindow;

                var removeX = x - radius;
                if (removeX >= 0)
                {
                    var remIdx = rowOffset + (removeX * 4);
                    sb -= src[remIdx];
                    sg -= src[remIdx + 1];
                    sr -= src[remIdx + 2];
                    sa -= src[remIdx + 3];
                }

                var addX = x + radius + 1;
                if (addX < width)
                {
                    var addIdx = rowOffset + (addX * 4);
                    sb += src[addIdx];
                    sg += src[addIdx + 1];
                    sr += src[addIdx + 2];
                    sa += src[addIdx + 3];
                }
            }
        }
    }

    private static void BoxBlurVertical(float[] src, float[] dst, int width, int height, int radius)
    {
        var invWindow = 1f / ((2 * radius) + 1);
        var rowFloats = width * 4;
        var initEnd = Math.Min(radius, height - 1);

        for (var x = 0; x < width; x++)
        {
            var colOffset = x * 4;
            float sb = 0f, sg = 0f, sr = 0f, sa = 0f;

            for (var y = 0; y <= initEnd; y++)
            {
                var idx = (y * rowFloats) + colOffset;
                sb += src[idx];
                sg += src[idx + 1];
                sr += src[idx + 2];
                sa += src[idx + 3];
            }

            for (var y = 0; y < height; y++)
            {
                var dstIdx = (y * rowFloats) + colOffset;
                dst[dstIdx] = sb * invWindow;
                dst[dstIdx + 1] = sg * invWindow;
                dst[dstIdx + 2] = sr * invWindow;
                dst[dstIdx + 3] = sa * invWindow;

                var removeY = y - radius;
                if (removeY >= 0)
                {
                    var remIdx = (removeY * rowFloats) + colOffset;
                    sb -= src[remIdx];
                    sg -= src[remIdx + 1];
                    sr -= src[remIdx + 2];
                    sa -= src[remIdx + 3];
                }

                var addY = y + radius + 1;
                if (addY < height)
                {
                    var addIdx = (addY * rowFloats) + colOffset;
                    sb += src[addIdx];
                    sg += src[addIdx + 1];
                    sr += src[addIdx + 2];
                    sa += src[addIdx + 3];
                }
            }
        }
    }

    /// <summary>One even glow all round the monitor in the screen's average colour (a dim neutral when idle).</summary>
    private void DrawAverageGlow(DrawingContext context, Rect screen)
    {
        var glowBounds = screen.Inflate(GlowMargin);
        if (glowBounds.Width <= 0 || glowBounds.Height <= 0)
        {
            LastGlowDrawCallCountForTesting = 0;
            return;
        }

        var rgb = AverageGlowColor ?? IdleAverageGlow;
        if (rgb.Max < 6)
        {
            _glowCacheScreen = screen;
            _glowCacheShowGlow = ShowGlow;
            _glowCacheShowAverageGlow = true;
            _glowCacheAverageColor = rgb;
            _glowCacheHasImage = false;
            _glowCacheValid = true;
            _glowCacheEntries.Clear();
            LastGlowDrawCallCountForTesting = 0;
            return;
        }

        if (_glowCacheValid
            && _glowCacheShowGlow == ShowGlow
            && _glowCacheShowAverageGlow
            && _glowCacheHasImage
            && _glowBitmap is not null
            && _glowCacheScreen == screen
            && _glowCacheAverageColor == rgb)
        {
            using var cachedClip = context.PushClip(new Rect(Bounds.Size));
            context.DrawImage(_glowBitmap, new Rect(0, 0, GlowBufferWidth, GlowBufferHeight), glowBounds);
            LastGlowDrawCallCountForTesting = 1;
            return;
        }

        var scaleX = GlowBufferWidth / glowBounds.Width;
        var scaleY = GlowBufferHeight / glowBounds.Height;
        var spread = screen.Inflate(GlowSpread);
        var x0 = Math.Clamp((int)Math.Floor((spread.Left - glowBounds.Left) * scaleX), 0, GlowBufferWidth);
        var x1 = Math.Clamp((int)Math.Ceiling((spread.Right - glowBounds.Left) * scaleX), 0, GlowBufferWidth);
        var y0 = Math.Clamp((int)Math.Floor((spread.Top - glowBounds.Top) * scaleY), 0, GlowBufferHeight);
        var y1 = Math.Clamp((int)Math.Ceiling((spread.Bottom - glowBounds.Top) * scaleY), 0, GlowBufferHeight);
        if (x1 <= x0 || y1 <= y0)
        {
            LastGlowDrawCallCountForTesting = 0;
            return;
        }

        const int pixelCount = GlowBufferWidth * GlowBufferHeight;
        var blurA = _glowBlurA ??= new float[pixelCount * 4];
        var blurB = _glowBlurB ??= new float[pixelCount * 4];
        var pixels = _glowPixels ??= new byte[pixelCount * 4];
        Array.Clear(blurA);

        const float alphaScale = GlowAlpha / 255f;
        var pb = rgb.B * alphaScale;
        var pg = rgb.G * alphaScale;
        var pr = rgb.R * alphaScale;
        for (var y = y0; y < y1; y++)
        {
            var idx = ((y * GlowBufferWidth) + x0) * 4;
            for (var x = x0; x < x1; x++)
            {
                blurA[idx] = pb;
                blurA[idx + 1] = pg;
                blurA[idx + 2] = pr;
                blurA[idx + 3] = GlowAlpha;
                idx += 4;
            }
        }

        var sigmaDip = GlowBlur * 0.5;
        var radiusX = Math.Clamp((int)Math.Round((sigmaDip * scaleX) - 0.5), 1, 16);
        var radiusY = Math.Clamp((int)Math.Round((sigmaDip * scaleY) - 0.5), 1, 16);

        for (var pass = 0; pass < GlowBlurPasses; pass++)
        {
            BoxBlurHorizontal(blurA, blurB, GlowBufferWidth, GlowBufferHeight, radiusX);
            BoxBlurVertical(blurB, blurA, GlowBufferWidth, GlowBufferHeight, radiusY);
        }

        for (var i = 0; i < pixelCount * 4; i += 4)
        {
            var a = (byte)Math.Clamp((int)MathF.Round(blurA[i + 3]), 0, 255);
            pixels[i] = (byte)Math.Clamp((int)MathF.Round(blurA[i]), 0, a);
            pixels[i + 1] = (byte)Math.Clamp((int)MathF.Round(blurA[i + 1]), 0, a);
            pixels[i + 2] = (byte)Math.Clamp((int)MathF.Round(blurA[i + 2]), 0, a);
            pixels[i + 3] = a;
        }

        _glowBitmap ??= new WriteableBitmap(
            new PixelSize(GlowBufferWidth, GlowBufferHeight),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Premul);

        using (var locked = _glowBitmap.Lock())
        {
            const int rowBytes = GlowBufferWidth * 4;
            for (var y = 0; y < GlowBufferHeight; y++)
            {
                Marshal.Copy(pixels, y * rowBytes, locked.Address + (y * locked.RowBytes), rowBytes);
            }
        }

        _glowCacheScreen = screen;
        _glowCacheShowGlow = ShowGlow;
        _glowCacheShowAverageGlow = true;
        _glowCacheAverageColor = rgb;
        _glowCacheHasImage = true;
        _glowCacheValid = true;
        _glowCacheEntries.Clear();
        AverageGlowRecomputeCountForTesting++;

        using var clip = context.PushClip(new Rect(Bounds.Size));
        context.DrawImage(_glowBitmap, new Rect(0, 0, GlowBufferWidth, GlowBufferHeight), glowBounds);
        LastGlowDrawCallCountForTesting = 1;
    }

    private void DrawLayer(DrawingContext context, PreviewLayer layer, Rect content, bool labels, bool live, bool isHighlightedLayer)
    {
        // Over a live picture the zones are see-through, so you can see what each one is looking at.
        var alpha = live ? (byte)0x8C : (byte)0xE6;
        var pen = live ? LiveZonePen : ZonePen;
        var zones = layer.Zones;
        var leaders = layer.Leaders;
        var buffer = _groupBuffer;
        var labelBuffer = _labelBuffer;
        labelBuffer.Clear();

        // Pass 1: draw all zone fills and outlines before any labels so opaque idle fills never cover earlier labels.
        for (var i = 0; i < zones.Count;)
        {
            // Segments that act as one share a box, a colour and a label ("4–6").
            var end = i + 1;
            while (leaders is not null && end < zones.Count && end < leaders.Count && leaders[end] == leaders[i])
            {
                end++;
            }

            buffer.Clear();
            for (var k = i; k < end; k++)
            {
                if (zones[k] is RectN zone)
                {
                    buffer.Add(Map(zone, content));
                }
            }

            if (buffer.Count > 0)
            {
                var rgb = layer.Colors is { } colors && i < colors.Count ? colors[i] : PlaceholderColor(i, zones.Count);
                var brush = _brushes.Get(alpha, rgb.R, rgb.G, rgb.B);
                var labelRect = DrawGroup(context, buffer, brush, pen);
                if (labels && labelRect.Width >= 16 && labelRect.Height >= 14)
                {
                    var text = end - i == 1
                        ? TextLayoutCache.Number(i + 1)
                        : string.Create(CultureInfo.InvariantCulture, $"{i + 1}–{end}");
                    labelBuffer.Add((text, labelRect));
                }
            }

            i = end;
        }

        // Outline segment 1 (or its combined group) so the start of the strip is obvious.
        if (zones.Count > 1 && zones[0] is RectN)
        {
            var firstEnd = 1;
            while (leaders is not null && firstEnd < zones.Count && firstEnd < leaders.Count && leaders[firstEnd] == leaders[0])
            {
                firstEnd++;
            }

            buffer.Clear();
            for (var k = 0; k < firstEnd; k++)
            {
                if (zones[k] is RectN z)
                {
                    buffer.Add(Map(z, content));
                }
            }

            if (buffer.Count > 0)
            {
                DrawGroupOutline(context, buffer, FirstZonePen);
            }
        }

        if (isHighlightedLayer && SelectedSegments is { Count: > 0 } selected)
        {
            foreach (var index in selected)
            {
                if ((uint)index < (uint)zones.Count && zones[index] is RectN z)
                {
                    var box = Map(z, content).Deflate(0.5);
                    context.DrawRectangle(SelectedZoneFill, SelectedZonePen, box, 2, 2);
                }
            }
        }

        // Pass 2: draw all segment labels on top of every zone fill and outline.
        for (var i = 0; i < labelBuffer.Count; i++)
        {
            var (text, labelRect) = labelBuffer[i];
            DrawLabel(context, text, labelRect);
        }

        labelBuffer.Clear();
    }

    private static (Rect Union, Rect Largest, bool Tiles) MeasureGroup(List<Rect> rects)
    {
        var union = rects[0];
        var largest = rects[0];
        var largestArea = largest.Width * largest.Height;
        var area = 0.0;
        foreach (var rect in rects)
        {
            union = union.Union(rect);
            var rectArea = rect.Width * rect.Height;
            area += rectArea;
            if (rectArea > largestArea)
            {
                largest = rect;
                largestArea = rectArea;
            }
        }

        var unionArea = union.Width * union.Height;
        var tiles = rects.Count == 1 || Math.Abs(unionArea - area) <= unionArea * 0.02;
        return (union, largest, tiles);
    }

    private static void DrawGroupOutline(DrawingContext context, List<Rect> rects, IPen pen)
    {
        var (union, _, tiles) = MeasureGroup(rects);
        if (tiles)
        {
            context.DrawRectangle(pen, union.Deflate(1.5), 2);
            return;
        }

        foreach (var rect in rects)
        {
            context.DrawRectangle(pen, rect.Deflate(1.5), 2);
        }
    }

    /// <summary>
    /// Draws one segment, or segments that act as one: as a single box when their areas tile one (a stretch along
    /// one edge), otherwise as boxes of the same colour (a group that turns a corner). Returns where to label it.
    /// </summary>
    private static Rect DrawGroup(DrawingContext context, List<Rect> rects, IBrush brush, IPen pen)
    {
        var (union, largest, tiles) = MeasureGroup(rects);
        if (tiles)
        {
            var box = union.Deflate(0.5);
            context.DrawRectangle(brush, pen, box, 2, 2);
            return box;
        }

        foreach (var rect in rects)
        {
            context.DrawRectangle(brush, pen, rect.Deflate(0.5), 2, 2);
        }

        return largest.Deflate(0.5);
    }

    private void DrawLabel(DrawingContext context, string text, Rect rect)
    {
        var size = Math.Clamp(Math.Min(rect.Width, rect.Height) * 0.45, 9, 15);
        PreviewDrawing.DrawShadowedLabel(context, _text, text, size, rect, LabelBrush, LabelShadowBrush);
    }

    private static Rect Map(RectN area, Rect target) => PreviewDrawing.MapRect(area, target);

    private void UpdateBitmap(ScreenFrame? frame)
    {
        if (frame is null || frame.Width <= 0 || frame.Height <= 0)
        {
            return;
        }

        if (_bitmap is not null && ReferenceEquals(_bitmapFrame, frame))
        {
            return;
        }

        if (_bitmap is null || _bitmap.PixelSize.Width != frame.Width || _bitmap.PixelSize.Height != frame.Height)
        {
            _bitmap?.Dispose();
            _bitmap = new WriteableBitmap(new PixelSize(frame.Width, frame.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        }

        using var buffer = _bitmap.Lock();
        var rowBytes = frame.Width * 4;
        for (var y = 0; y < frame.Height; y++)
        {
            Marshal.Copy(frame.Bgra, y * frame.Stride, buffer.Address + (y * buffer.RowBytes), rowBytes);
        }

        _bitmapFrame = frame;
        _bitmapUploadCount++;
    }
}
