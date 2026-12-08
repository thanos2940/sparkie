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

/// <summary>One light's zones on the screen and, while syncing, the colours being sent to them.</summary>
public sealed record PreviewLayer(string Id, string Name, IReadOnlyList<RectN?> Zones, IReadOnlyList<Rgb>? Colors, bool Enabled);

/// <summary>
/// Draws a monitor: the latest captured frame (if any) with every light's sampling zones on top.
/// With <see cref="HighlightId"/> set, that light is drawn with segment numbers and the others are dimmed.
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

    private static readonly IBrush BezelBrush = new ImmutableSolidColorBrush(Color.FromRgb(0x0B, 0x0C, 0x10));
    private static readonly IBrush EmptyScreenBrush = new ImmutableLinearGradientBrush(
        [new ImmutableGradientStop(0, Color.FromRgb(0x1E, 0x22, 0x2B)), new ImmutableGradientStop(1, Color.FromRgb(0x14, 0x16, 0x1C))],
        startPoint: new RelativePoint(0, 0, RelativeUnit.Relative),
        endPoint: new RelativePoint(1, 1, RelativeUnit.Relative));

    private static readonly IBrush ShadeBrush = new ImmutableSolidColorBrush(Colors.Black, 0.35);
    private static readonly IPen ZonePen = new ImmutablePen(new ImmutableSolidColorBrush(Colors.Black, 0.55), 1);
    private static readonly IPen FirstZonePen = new ImmutablePen(Brushes.White, 2);
    private static readonly IPen ContentPen = new ImmutablePen(new ImmutableSolidColorBrush(Colors.White, 0.35), 1, new ImmutableDashStyle([4, 4], 0));
    private static readonly IBrush LabelBrush = Brushes.White;
    private static readonly IBrush LabelShadowBrush = new ImmutableSolidColorBrush(Colors.Black, 0.7);
    private static readonly Typeface LabelTypeface = new(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold);

    private WriteableBitmap? _bitmap;

    static ScreenPreview()
    {
        AffectsRender<ScreenPreview>(FrameProperty, ContentAreaProperty, LayersProperty, HighlightIdProperty, ShowLabelsProperty);
        AffectsMeasure<ScreenPreview>(AspectRatioProperty);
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

    /// <summary>Colour for segment <paramref name="index"/> of <paramref name="count"/> when no live colour is known: a rainbow from red at the first segment.</summary>
    public static Rgb PlaceholderColor(int index, int count) =>
        Rgb.FromHsv(count <= 1 ? 0.08 : index / (double)count * 0.8, 0.75, 0.95);

    protected override Size MeasureOverride(Size availableSize)
    {
        var ratio = AspectRatio > 0.1 ? AspectRatio : 16.0 / 9.0;
        var width = double.IsInfinity(availableSize.Width) ? 640 : availableSize.Width;
        var height = width / ratio;
        if (!double.IsInfinity(availableSize.Height) && height > availableSize.Height)
        {
            height = availableSize.Height;
            width = height * ratio;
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
        if (size.Width < 8 || size.Height < 8)
        {
            return;
        }

        var width = Math.Min(size.Width - 8, (size.Height - 8) * ratio);
        var height = width / ratio;
        var screen = new Rect((size.Width - width) / 2, (size.Height - height) / 2, width, height);
        context.DrawRectangle(BezelBrush, null, screen.Inflate(4), 8, 8);

        using (context.PushClip(new RoundedRect(screen, 4)))
        {
            if (_bitmap is not null && Frame is not null)
            {
                context.DrawImage(_bitmap, new Rect(0, 0, _bitmap.PixelSize.Width, _bitmap.PixelSize.Height), screen);
                context.FillRectangle(ShadeBrush, screen);
            }
            else
            {
                context.FillRectangle(EmptyScreenBrush, screen);
            }

            var content = ContentArea;
            var contentRect = Map(content, screen);
            if (content.W < 0.999 || content.H < 0.999)
            {
                context.DrawRectangle(ContentPen, contentRect);
            }

            var layers = Layers;
            if (layers is null)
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
                    DrawLayer(context, layer, contentRect, focused && ShowLabels);
                }
            }
        }
    }

    private static void DrawLayer(DrawingContext context, PreviewLayer layer, Rect content, bool labels)
    {
        var zones = layer.Zones;
        for (var i = 0; i < zones.Count; i++)
        {
            if (zones[i] is not RectN zone)
            {
                continue;
            }

            var rect = Map(zone, content).Deflate(0.5);
            var rgb = layer.Colors is { } colors && i < colors.Count ? colors[i] : PlaceholderColor(i, zones.Count);
            var brush = new ImmutableSolidColorBrush(Color.FromArgb(0xE6, rgb.R, rgb.G, rgb.B));
            context.DrawRectangle(brush, ZonePen, rect, 2, 2);
            if (labels && rect.Width >= 16 && rect.Height >= 14)
            {
                DrawLabel(context, (i + 1).ToString(CultureInfo.InvariantCulture), rect);
            }
        }

        // Outline segment 1 so the start of the strip is obvious.
        if (zones.Count > 1 && zones[0] is RectN start)
        {
            context.DrawRectangle(FirstZonePen, Map(start, content).Deflate(1.5), 2);
        }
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
