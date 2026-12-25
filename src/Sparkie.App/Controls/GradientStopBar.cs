using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Sparkie.Core.Color;
using Sparkie.Core.Lighting;
using CoreGradientStop = Sparkie.Core.Lighting.GradientStop;

namespace Sparkie.App.Controls;

public sealed class GradientStopMovedEventArgs(int index, double position) : EventArgs
{
    public int Index { get; } = index;

    public double Position { get; } = position;

    /// <summary>Updated sorted index of the moved stop after the handler applies the move.</summary>
    public int ResultIndex { get; set; } = index;
}

/// <summary>
/// Interactive horizontal multi-stop OKLab gradient bar.
/// Click a handle to select it, drag a handle to reposition it, or click the track to insert a new stop.
/// </summary>
public sealed class GradientStopBar : Control
{
    public static readonly StyledProperty<IReadOnlyList<CoreGradientStop>?> StopsProperty =
        AvaloniaProperty.Register<GradientStopBar, IReadOnlyList<CoreGradientStop>?>(nameof(Stops));

    public static readonly StyledProperty<int> SelectedIndexProperty =
        AvaloniaProperty.Register<GradientStopBar, int>(nameof(SelectedIndex));

    private const double HandleInset = 14.0;
    private const double HitRadius = 16.0;
    private const double UnselectedRadius = 9.5;
    private const double SelectedRadius = 11.5;
    private const int TrackSamples = 32;

    private static readonly IPen TrackBorderPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(0x34, 0x39, 0x46)), 1.0);
    private static readonly IPen UnselectedHandlePen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromArgb(0xDC, 0xE8, 0xEA, 0xF0)), 2.0);
    private static readonly IPen SelectedInnerPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(0x0E, 0x10, 0x15)), 2.0);
    private static readonly IPen SelectedOuterPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF)), 2.5);
    private static readonly IBrush HandleShadowBrush = new ImmutableSolidColorBrush(Color.FromArgb(0x70, 0x00, 0x00, 0x00));

    private readonly BrushCache _brushes = new();
    private readonly CoreGradientStop[] _cachedTrackStops = new CoreGradientStop[LightingSettings.MaxGradientStops];
    private LinearGradientBrush? _cachedTrackBrush;
    private int _cachedTrackStopCount = -1;
    private Cursor? _handCursor;
    private Cursor? _crossCursor;
    private int _draggingIndex = -1;

    static GradientStopBar()
    {
        AffectsRender<GradientStopBar>(StopsProperty, SelectedIndexProperty);
    }

    public GradientStopBar()
    {
        Focusable = true;
        Cursor = _crossCursor ??= new Cursor(StandardCursorType.Cross);
        MinHeight = 40;
    }

    internal LinearGradientBrush? CachedTrackBrush => _cachedTrackBrush;

    public IReadOnlyList<CoreGradientStop>? Stops
    {
        get => GetValue(StopsProperty);
        set => SetValue(StopsProperty, value);
    }

    public int SelectedIndex
    {
        get => GetValue(SelectedIndexProperty);
        set => SetValue(SelectedIndexProperty, value);
    }

    public event EventHandler<int>? StopSelected;

    public event EventHandler<double>? StopInserted;

    public event EventHandler<GradientStopMovedEventArgs>? StopMoved;

    public event EventHandler? RemoveSelectedStopRequested;

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            return;
        }

        var stops = Stops;
        var brush = GetOrBuildTrackBrush(stops);
        var trackRect = new Rect(0, 0, bounds.Width, bounds.Height);
        context.DrawRectangle(brush, TrackBorderPen, trackRect, 8, 8);

        if (stops is null || stops.Count == 0)
        {
            return;
        }

        var centerY = bounds.Height * 0.5;
        var selected = Math.Clamp(SelectedIndex, 0, stops.Count - 1);

        // Draw unselected handles first, then the selected handle on top.
        for (var i = 0; i < stops.Count; i++)
        {
            if (i == selected)
            {
                continue;
            }

            DrawHandle(context, stops[i], PositionToX(stops[i].Position, bounds.Width), centerY, isSelected: false);
        }

        DrawHandle(context, stops[selected], PositionToX(stops[selected].Position, bounds.Width), centerY, isSelected: true);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        Focus();
        var point = e.GetPosition(this);
        var stops = Stops;
        var hitIndex = HitTestHandle(stops, point);

        if (hitIndex >= 0)
        {
            _draggingIndex = hitIndex;
            e.Pointer.Capture(this);
            StopSelected?.Invoke(this, hitIndex);
            e.Handled = true;
            return;
        }

        if (stops is not null && stops.Count < LightingSettings.MaxGradientStops)
        {
            var position = XToPosition(point.X, Bounds.Width);
            StopInserted?.Invoke(this, position);
            _draggingIndex = SelectedIndex;
            e.Pointer.Capture(this);
            e.Handled = true;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_draggingIndex < 0)
        {
            var hit = HitTestHandle(Stops, e.GetPosition(this));
            var desired = hit >= 0
                ? (_handCursor ??= new Cursor(StandardCursorType.Hand))
                : (_crossCursor ??= new Cursor(StandardCursorType.Cross));
            if (!ReferenceEquals(Cursor, desired))
            {
                Cursor = desired;
            }

            return;
        }

        var pos = XToPosition(e.GetPosition(this).X, Bounds.Width);
        var args = new GradientStopMovedEventArgs(_draggingIndex, pos);
        StopMoved?.Invoke(this, args);
        _draggingIndex = args.ResultIndex;
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_draggingIndex >= 0)
        {
            _draggingIndex = -1;
            if (ReferenceEquals(e.Pointer.Captured, this))
            {
                e.Pointer.Capture(null);
            }

            e.Handled = true;
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _draggingIndex = -1;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var stops = Stops;
        if (stops is null || stops.Count == 0)
        {
            return;
        }

        var selected = Math.Clamp(SelectedIndex, 0, stops.Count - 1);
        var step = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 0.01 : 0.02;

        switch (e.Key)
        {
            case Key.Left:
            {
                var nextPos = Math.Clamp(stops[selected].Position - step, 0.0, 1.0);
                StopMoved?.Invoke(this, new GradientStopMovedEventArgs(selected, nextPos));
                e.Handled = true;
                break;
            }
            case Key.Right:
            {
                var nextPos = Math.Clamp(stops[selected].Position + step, 0.0, 1.0);
                StopMoved?.Invoke(this, new GradientStopMovedEventArgs(selected, nextPos));
                e.Handled = true;
                break;
            }
            case Key.Up:
            case Key.Down:
            {
                var delta = e.Key == Key.Up ? 1 : -1;
                var nextIndex = (selected + delta + stops.Count) % stops.Count;
                StopSelected?.Invoke(this, nextIndex);
                e.Handled = true;
                break;
            }
            case Key.Delete:
            case Key.Back:
            {
                RemoveSelectedStopRequested?.Invoke(this, EventArgs.Empty);
                e.Handled = true;
                break;
            }
        }
    }

    private void DrawHandle(DrawingContext context, CoreGradientStop stop, double cx, double cy, bool isSelected)
    {
        var fill = _brushes.Get(stop.Color);
        var center = new Point(cx, cy);
        var shadowCenter = new Point(cx, cy + 1.5);

        if (isSelected)
        {
            context.DrawEllipse(HandleShadowBrush, null, shadowCenter, SelectedRadius + 1.5, SelectedRadius + 1.5);
            context.DrawEllipse(fill, SelectedOuterPen, center, SelectedRadius, SelectedRadius);
            context.DrawEllipse(null, SelectedInnerPen, center, SelectedRadius - 2.0, SelectedRadius - 2.0);
        }
        else
        {
            context.DrawEllipse(HandleShadowBrush, null, shadowCenter, UnselectedRadius + 1.0, UnselectedRadius + 1.0);
            context.DrawEllipse(fill, UnselectedHandlePen, center, UnselectedRadius, UnselectedRadius);
        }
    }

    private int HitTestHandle(IReadOnlyList<CoreGradientStop>? stops, Point point)
    {
        if (stops is null || stops.Count == 0 || Bounds.Width <= 0)
        {
            return -1;
        }

        var centerY = Bounds.Height * 0.5;
        var bestIndex = -1;
        var bestDistSq = HitRadius * HitRadius;

        for (var i = 0; i < stops.Count; i++)
        {
            var hx = PositionToX(stops[i].Position, Bounds.Width);
            var dx = point.X - hx;
            var dy = point.Y - centerY;
            var distSq = (dx * dx) + (dy * dy);
            if (distSq <= bestDistSq)
            {
                bestDistSq = distSq;
                bestIndex = i;
            }
        }

        return bestIndex;
    }

    private LinearGradientBrush GetOrBuildTrackBrush(IReadOnlyList<CoreGradientStop>? stops)
    {
        var count = stops is null ? 0 : Math.Min(stops.Count, LightingSettings.MaxGradientStops);
        if (_cachedTrackBrush is not null && _cachedTrackStopCount == count)
        {
            var matches = true;
            for (var i = 0; i < count; i++)
            {
                var stop = stops![i];
                if (!stop.Position.Equals(_cachedTrackStops[i].Position) || stop.Color != _cachedTrackStops[i].Color)
                {
                    matches = false;
                    break;
                }
            }

            if (matches)
            {
                return _cachedTrackBrush;
            }
        }

        for (var i = 0; i < count; i++)
        {
            _cachedTrackStops[i] = stops![i];
        }

        _cachedTrackStopCount = count;
        _cachedTrackBrush = BuildTrackBrush(_cachedTrackStops.AsSpan(0, count));
        return _cachedTrackBrush;
    }

    private static LinearGradientBrush BuildTrackBrush(ReadOnlySpan<CoreGradientStop> stops)
    {
        Span<Rgb> sampled = stackalloc Rgb[TrackSamples + 1];
        LightingGradients.SampleSrgb(stops, sampled);

        var avaloniaStops = new GradientStops();
        for (var i = 0; i <= TrackSamples; i++)
        {
            var t = (double)i / TrackSamples;
            var rgb = sampled[i];
            avaloniaStops.Add(new Avalonia.Media.GradientStop(Color.FromRgb(rgb.R, rgb.G, rgb.B), t));
        }

        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
            GradientStops = avaloniaStops,
        };
    }

    private static double PositionToX(double position, double width)
    {
        var usable = Math.Max(1.0, width - (HandleInset * 2.0));
        return HandleInset + (Math.Clamp(position, 0.0, 1.0) * usable);
    }

    private static double XToPosition(double x, double width)
    {
        var usable = Math.Max(1.0, width - (HandleInset * 2.0));
        return Math.Clamp((x - HandleInset) / usable, 0.0, 1.0);
    }
}
