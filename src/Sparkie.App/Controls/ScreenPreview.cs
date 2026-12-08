using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using Avalonia.Platform;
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
public sealed class ScreenPreview : Control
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

    /// <summary>Room left around the monitor for the glow.</summary>
    private const double GlowMargin = 40;

    /// <summary>Room left around the monitor for its bezel.</summary>
    private const double BezelMargin = 4;

    private static readonly IBrush BezelBrush = new ImmutableSolidColorBrush(Color.FromRgb(0x0B, 0x0C, 0x10));
    private static readonly IBrush EmptyScreenBrush = new ImmutableLinearGradientBrush(
        [new ImmutableGradientStop(0, Color.FromRgb(0x1E, 0x22, 0x2B)), new ImmutableGradientStop(1, Color.FromRgb(0x14, 0x16, 0x1C))],
        startPoint: new RelativePoint(0, 0, RelativeUnit.Relative),
        endPoint: new RelativePoint(1, 1, RelativeUnit.Relative));

    private static readonly IBrush ShadeBrush = new ImmutableSolidColorBrush(Colors.Black, 0.18);
    private static readonly IPen ZonePen = new ImmutablePen(new ImmutableSolidColorBrush(Colors.Black, 0.55), 1);
    private static readonly IPen LiveZonePen = new ImmutablePen(new ImmutableSolidColorBrush(Colors.White, 0.28), 1);
    private static readonly IPen FirstZonePen = new ImmutablePen(Brushes.White, 2);
    private static readonly IPen ContentPen = new ImmutablePen(new ImmutableSolidColorBrush(Colors.White, 0.35), 1, new ImmutableDashStyle([4, 4], 0));
    private static readonly IBrush LabelBrush = Brushes.White;
    private static readonly IBrush LabelShadowBrush = new ImmutableSolidColorBrush(Colors.Black, 0.7);
    private static readonly Typeface LabelTypeface = new(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold);

    private WriteableBitmap? _bitmap;

    static ScreenPreview()
    {
        AffectsRender<ScreenPreview>(FrameProperty, ContentAreaProperty, LayersProperty, HighlightIdProperty, ShowLabelsProperty, ShowZonesProperty, ShowGlowProperty);
        AffectsMeasure<ScreenPreview>(AspectRatioProperty, ShowGlowProperty);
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
        var ratio = AspectRatio > 0.1 ? AspectRatio : 16.0 / 9.0;
        var size = Bounds.Size;
        var margin = ShowGlow ? GlowMargin : BezelMargin;
        if (size.Width < (2 * margin) + 8 || size.Height < (2 * margin) + 8)
        {
            return;
        }

        var width = Math.Min(size.Width - (2 * margin), (size.Height - (2 * margin)) * ratio);
        var height = width / ratio;
        var screen = new Rect((size.Width - width) / 2, (size.Height - height) / 2, width, height);
        var content = ContentArea;
        var contentRect = Map(content, screen);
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

            if (layers is null || !ShowZones)
            {
                return;
            }

            var highlight = HighlightId;
            foreach (var layer in layers.OrderBy(l => l.Id == highlight))
            {
                var focused = highlight is null || layer.Id == highlight;
                var opacity = !focused ? 0.22 : layer.Enabled ? 1.0 : 0.45;
                using (context.PushOpacity(opacity))
                {
                    DrawLayer(context, layer, contentRect, focused && ShowLabels, live);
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
        foreach (var layer in layers)
        {
            if (!layer.Enabled || layer.Colors is not { Count: > 0 } colors)
            {
                continue;
            }

            for (var i = 0; i < layer.Zones.Count && i < colors.Count; i++)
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

                    source = nearest == toLeft ? new Rect(screen.Left, rect.Top, 2, rect.Height)
                        : nearest == toRight ? new Rect(screen.Right - 2, rect.Top, 2, rect.Height)
                        : nearest == toTop ? new Rect(rect.Left, screen.Top, rect.Width, 2)
                        : new Rect(rect.Left, screen.Bottom - 2, rect.Width, 2);
                }

                var colour = Color.FromArgb(235, rgb.R, rgb.G, rgb.B);
                var glow = new BoxShadows(new BoxShadow { Blur = GlowMargin + 6, Spread = 8, Color = colour });
                context.DrawRectangle(new ImmutableSolidColorBrush(colour), null, new RoundedRect(source), glow);
            }
        }
    }

    private static void DrawLayer(DrawingContext context, PreviewLayer layer, Rect content, bool labels, bool live)
    {
        // Over a live picture the zones are see-through, so you can see what each one is looking at.
        var alpha = live ? (byte)0x8C : (byte)0xE6;
        var pen = live ? LiveZonePen : ZonePen;
        var zones = layer.Zones;
        var leaders = layer.Leaders;
        var buffer = new List<Rect>();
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
                var brush = new ImmutableSolidColorBrush(Color.FromArgb(alpha, rgb.R, rgb.G, rgb.B));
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

        // Outline segment 1 so the start of the strip is obvious.
        if (zones.Count > 1 && zones[0] is RectN start)
        {
            context.DrawRectangle(FirstZonePen, Map(start, content).Deflate(1.5), 2);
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
