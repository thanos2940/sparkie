using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using Avalonia.Platform;
using Avalonia.Rendering;
using Sparkie.Core.Capture;
using Sparkie.Core.Color;
using Sparkie.Core.Layout;

namespace Sparkie.App.Controls;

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
    IReadOnlyList<int>? Leaders = null);

/// <summary>
/// Draws a monitor: the latest captured frame (if any) with every light's sampling zones on top. Over a live frame
/// the zones are see-through so the picture stays visible. With <see cref="ShowGlow"/>, the colours being sent
/// spill around the monitor like the lights behind it. With <see cref="HighlightId"/> set, that light is drawn
/// with segment numbers and the others are dimmed.
/// </summary>
public sealed class ScreenPreview : Control, ICustomHitTest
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

    public static readonly StyledProperty<bool> AllowRegionSelectionProperty =
        AvaloniaProperty.Register<ScreenPreview, bool>(nameof(AllowRegionSelection));

    public static readonly StyledProperty<IReadOnlyList<int>?> SelectedSegmentsProperty =
        AvaloniaProperty.Register<ScreenPreview, IReadOnlyList<int>?>(nameof(SelectedSegments));

    public static readonly StyledProperty<ICommand?> RegionCommittedCommandProperty =
        AvaloniaProperty.Register<ScreenPreview, ICommand?>(nameof(RegionCommittedCommand));

    /// <summary>Room left around the monitor for the glow.</summary>
    private const double GlowMargin = 40;

    /// <summary>Room left around the monitor for its bezel.</summary>
    private const double BezelMargin = 4;

    private const double MinDragPixels = 4.0;
    private const double MinDragNormalized = 0.02;

    private static readonly IBrush BezelBrush = new ImmutableSolidColorBrush(Color.FromRgb(0x0B, 0x0C, 0x10));
    private static readonly IBrush EmptyScreenBrush = new ImmutableLinearGradientBrush(
        [new ImmutableGradientStop(0, Color.FromRgb(0x1E, 0x22, 0x2B)), new ImmutableGradientStop(1, Color.FromRgb(0x14, 0x16, 0x1C))],
        startPoint: new RelativePoint(0, 0, RelativeUnit.Relative),
        endPoint: new RelativePoint(1, 1, RelativeUnit.Relative));

    private static readonly IBrush ShadeBrush = new ImmutableSolidColorBrush(Colors.Black, 0.18);
    private static readonly IPen ZonePen = new ImmutablePen(new ImmutableSolidColorBrush(Colors.Black, 0.55), 1);
    private static readonly IPen LiveZonePen = new ImmutablePen(new ImmutableSolidColorBrush(Colors.White, 0.28), 1);
    private static readonly IPen FirstZonePen = new ImmutablePen(Brushes.White, 2);
    private static readonly IPen SelectedZonePen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(0xFF, 0xA9, 0x4D)), 2.5);
    private static readonly IBrush SelectedZoneFill = new ImmutableSolidColorBrush(Color.FromRgb(0xFF, 0xA9, 0x4D), 0.14);
    private static readonly IBrush DragRegionFill = new ImmutableSolidColorBrush(Color.FromRgb(0xFF, 0xA9, 0x4D), 0.20);
    private static readonly IPen DragRegionPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(0xFF, 0xA9, 0x4D)), 2, new ImmutableDashStyle([5, 3], 0));
    private static readonly IPen ContentPen = new ImmutablePen(new ImmutableSolidColorBrush(Colors.White, 0.35), 1, new ImmutableDashStyle([4, 4], 0));
    private static readonly IBrush LabelBrush = Brushes.White;
    private static readonly IBrush LabelShadowBrush = new ImmutableSolidColorBrush(Colors.Black, 0.7);
    private static readonly Typeface LabelTypeface = new(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold);

    private WriteableBitmap? _bitmap;
    private readonly List<Rect> _groupBuffer = [];
    private readonly List<GlowEdge> _glowEdges = [];
    private readonly Dictionary<uint, ImmutableSolidColorBrush> _brushCache = [];
    private bool _isDrawingRegion;
    private Point _dragStartPoint;
    private Point _dragCurrentPoint;
    private Point _dragStartNorm;
    private Point _dragCurrentNorm;

    private readonly record struct GlowEdge(int Edge, Rect Source, Rgb Color);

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
            AllowRegionSelectionProperty,
            SelectedSegmentsProperty);
        AffectsMeasure<ScreenPreview>(AspectRatioProperty, ShowGlowProperty);
    }

    public event EventHandler<RectN>? RegionCommitted;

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

    /// <summary>When true, dragging across the screen draws and commits a normalized sampling <see cref="RectN"/>.</summary>
    public bool AllowRegionSelection
    {
        get => GetValue(AllowRegionSelectionProperty);
        set => SetValue(AllowRegionSelectionProperty, value);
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

    public bool HitTest(Point point) => AllowRegionSelection && IsHitTestVisible && new Rect(Bounds.Size).Contains(point);

    /// <summary>Gets the rendered screen and content rectangles in control coordinates.</summary>
    public bool TryGetScreenRect(out Rect screen, out Rect content)
    {
        var ratio = AspectRatio > 0.1 ? AspectRatio : 16.0 / 9.0;
        var size = Bounds.Size;
        var margin = ShowGlow ? GlowMargin : BezelMargin;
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

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!AllowRegionSelection || !TryGetScreenRect(out var screen, out var content))
        {
            return;
        }

        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        var pos = point.Position;
        if (!screen.Contains(pos) && !content.Contains(pos))
        {
            return;
        }

        _isDrawingRegion = true;
        _dragStartPoint = pos;
        _dragCurrentPoint = pos;
        _dragStartNorm = NormalizePoint(pos, content);
        _dragCurrentNorm = _dragStartNorm;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_isDrawingRegion || !AllowRegionSelection || !TryGetScreenRect(out _, out var content))
        {
            return;
        }

        var pos = e.GetPosition(this);
        _dragCurrentPoint = pos;
        _dragCurrentNorm = NormalizePoint(pos, content);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_isDrawingRegion)
        {
            return;
        }

        var pos = e.GetPosition(this);
        var hasRect = TryGetScreenRect(out _, out var content);
        var endNorm = hasRect ? NormalizePoint(pos, content) : _dragCurrentNorm;

        _isDrawingRegion = false;
        if (ReferenceEquals(e.Pointer.Captured, this))
        {
            e.Pointer.Capture(null);
        }

        InvalidateVisual();
        e.Handled = true;

        if (!AllowRegionSelection || !hasRect)
        {
            return;
        }

        var dx = pos.X - _dragStartPoint.X;
        var dy = pos.Y - _dragStartPoint.Y;
        var pxDist = Math.Sqrt((dx * dx) + (dy * dy));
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

        RegionCommitted?.Invoke(this, committed);
        if (RegionCommittedCommand?.CanExecute(committed) == true)
        {
            RegionCommittedCommand.Execute(committed);
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _isDrawingRegion = false;
        InvalidateVisual();
    }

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
        var margin = 2 * (ShowGlow ? GlowMargin : BezelMargin);
        var width = double.IsInfinity(availableSize.Width) ? 640 : availableSize.Width;
        var height = (Math.Max(0, width - margin) / ratio) + margin;
        if (!double.IsInfinity(availableSize.Height) && height > availableSize.Height)
        {
            height = availableSize.Height;
            width = (Math.Max(0, height - margin) * ratio) + margin;
        }

        return new Size(width, height);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == FrameProperty)
        {
            UpdateBitmap(change.GetNewValue<ScreenFrame?>());
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _bitmap?.Dispose();
        _bitmap = null;
    }

    public override void Render(DrawingContext context)
    {
        if (!TryGetScreenRect(out var screen, out var contentRect))
        {
            return;
        }

        var content = ContentArea;
        var layers = Layers;
        if (ShowGlow && layers is not null)
        {
            DrawGlow(context, screen, contentRect, layers);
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
                var highlight = HighlightId;
                if (highlight is null)
                {
                    for (var i = 0; i < layers.Count; i++)
                    {
                        var layer = layers[i];
                        var opacity = layer.Enabled ? 1.0 : 0.45;
                        using (context.PushOpacity(opacity))
                        {
                            DrawLayer(context, layer, contentRect, ShowLabels, live, isHighlightedLayer: false);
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
                            DrawLayer(context, highlighted, contentRect, ShowLabels, live, isHighlightedLayer: true);
                        }
                    }
                }
            }

            if (_isDrawingRegion && AllowRegionSelection)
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
    }

    /// <summary>
    /// Light spilling around the monitor, as the lights behind it would cast it: each zone near an edge glows along
    /// that edge in the colour sent to it (a zone covering most of the screen glows all round). The bezel and screen
    /// are drawn on top, so only the light outside the monitor shows.
    /// </summary>
    private void DrawGlow(DrawingContext context, Rect screen, Rect content, IReadOnlyList<PreviewLayer> layers)
    {
        using var clip = context.PushClip(new Rect(Bounds.Size));
        var reach = Math.Min(screen.Width, screen.Height) * 0.15;
        _glowEdges.Clear();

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

                int edge;
                Rect source;
                if (rect.Width >= screen.Width * 0.6 && rect.Height >= screen.Height * 0.6)
                {
                    edge = 4;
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
                        edge = 0;
                        source = new Rect(screen.Left, rect.Top, 2, rect.Height);
                    }
                    else if (nearest == toRight)
                    {
                        edge = 1;
                        source = new Rect(screen.Right - 2, rect.Top, 2, rect.Height);
                    }
                    else if (nearest == toTop)
                    {
                        edge = 2;
                        source = new Rect(rect.Left, screen.Top, rect.Width, 2);
                    }
                    else
                    {
                        edge = 3;
                        source = new Rect(rect.Left, screen.Bottom - 2, rect.Width, 2);
                    }
                }

                // Coalesce adjacent segments on the same edge with similar colours to keep Gaussian blur passes low.
                if (_glowEdges.Count > 0)
                {
                    var prev = _glowEdges[^1];
                    if (prev.Edge == edge && edge < 4 && IsSimilarColor(prev.Color, rgb) && AreAdjacentOnEdge(edge, prev.Source, source))
                    {
                        var merged = prev.Source.Union(source);
                        var avg = new Rgb(
                            (byte)((prev.Color.R + rgb.R) / 2),
                            (byte)((prev.Color.G + rgb.G) / 2),
                            (byte)((prev.Color.B + rgb.B) / 2));
                        _glowEdges[^1] = new GlowEdge(edge, merged, avg);
                        continue;
                    }
                }

                _glowEdges.Add(new GlowEdge(edge, source, rgb));
            }
        }

        for (var i = 0; i < _glowEdges.Count; i++)
        {
            var g = _glowEdges[i];
            var colour = Color.FromArgb(235, g.Color.R, g.Color.G, g.Color.B);
            var glow = new BoxShadows(new BoxShadow { Blur = GlowMargin + 6, Spread = 8, Color = colour });
            context.DrawRectangle(GetBrush(235, g.Color.R, g.Color.G, g.Color.B), null, new RoundedRect(g.Source), glow);
        }
    }

    private static bool IsSimilarColor(Rgb a, Rgb b) =>
        Math.Abs(a.R - b.R) <= 14 && Math.Abs(a.G - b.G) <= 14 && Math.Abs(a.B - b.B) <= 14;

    private static bool AreAdjacentOnEdge(int edge, Rect a, Rect b)
    {
        if (edge is 0 or 1)
        {
            return a.Top <= b.Bottom + 2 && b.Top <= a.Bottom + 2;
        }

        return a.Left <= b.Right + 2 && b.Left <= a.Right + 2;
    }

    private ImmutableSolidColorBrush GetBrush(byte a, byte r, byte g, byte b)
    {
        var key = ((uint)a << 24) | ((uint)r << 16) | ((uint)g << 8) | b;
        if (!_brushCache.TryGetValue(key, out var brush))
        {
            if (_brushCache.Count >= 512)
            {
                _brushCache.Clear();
            }

            brush = new ImmutableSolidColorBrush(Color.FromArgb(a, r, g, b));
            _brushCache[key] = brush;
        }

        return brush;
    }

    private void DrawLayer(DrawingContext context, PreviewLayer layer, Rect content, bool labels, bool live, bool isHighlightedLayer)
    {
        // Over a live picture the zones are see-through, so you can see what each one is looking at.
        var alpha = live ? (byte)0x8C : (byte)0xE6;
        var pen = live ? LiveZonePen : ZonePen;
        var zones = layer.Zones;
        var leaders = layer.Leaders;
        var buffer = _groupBuffer;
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
                var brush = GetBrush(alpha, rgb.R, rgb.G, rgb.B);
                var text = end - i == 1
                    ? (i + 1).ToString(CultureInfo.InvariantCulture)
                    : string.Create(CultureInfo.InvariantCulture, $"{i + 1}–{end}");
                var labelRect = DrawGroup(context, buffer, brush, pen);
                if (labels && labelRect.Width >= 16 && labelRect.Height >= 14)
                {
                    DrawLabel(context, text, labelRect);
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
    }

    private static void DrawGroupOutline(DrawingContext context, List<Rect> rects, IPen pen)
    {
        var union = rects[0];
        var area = 0.0;
        foreach (var rect in rects)
        {
            union = union.Union(rect);
            area += rect.Width * rect.Height;
        }

        var unionArea = union.Width * union.Height;
        if (rects.Count == 1 || Math.Abs(unionArea - area) <= unionArea * 0.02)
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
        var union = rects[0];
        var area = 0.0;
        var largest = rects[0];
        foreach (var rect in rects)
        {
            union = union.Union(rect);
            area += rect.Width * rect.Height;
            if (rect.Width * rect.Height > largest.Width * largest.Height)
            {
                largest = rect;
            }
        }

        var unionArea = union.Width * union.Height;
        if (rects.Count == 1 || Math.Abs(unionArea - area) <= unionArea * 0.02)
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

    private static void DrawLabel(DrawingContext context, string text, Rect rect)
    {
        var size = Math.Clamp(Math.Min(rect.Width, rect.Height) * 0.45, 9, 15);
        var label = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, LabelTypeface, size, LabelBrush);
        var origin = new Point(rect.Center.X - (label.Width / 2), rect.Center.Y - (label.Height / 2));
        var shadow = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, LabelTypeface, size, LabelShadowBrush);
        context.DrawText(shadow, origin + new Point(1, 1));
        context.DrawText(label, origin);
    }

    private static Rect Map(RectN area, Rect target) => new(
        target.X + (area.X * target.Width),
        target.Y + (area.Y * target.Height),
        area.W * target.Width,
        area.H * target.Height);

    private void UpdateBitmap(ScreenFrame? frame)
    {
        if (frame is null || frame.Width <= 0 || frame.Height <= 0)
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
    }
}
