using Avalonia;
using Avalonia.Data;
using Avalonia.Input;
using Sparkie.Core.Layout;

namespace Sparkie.App.Controls;

/// <summary>
/// Zooming into the drawing, for lights with so many segments that their tiles are too small to see or hit: Ctrl+wheel
/// (or Ctrl and + / − / 0) zooms about the pointer; zoomed in, the wheel scrolls (Shift+wheel sideways) and the middle
/// button drags the view. The canvas always fills the view, so it never scrolls off.
/// </summary>
public sealed partial class DeviceShapeView
{
    /// <summary>Most the drawing can be magnified.</summary>
    public const double MaxZoom = 8.0;

    /// <summary>Whether the user can zoom and pan this drawing (opt-in: views with zoom controls set this).</summary>
    public static readonly StyledProperty<bool> AllowZoomProperty =
        AvaloniaProperty.Register<DeviceShapeView, bool>(nameof(AllowZoom));

    /// <summary>How much the drawing is magnified: 1 shows all of it, up to <see cref="MaxZoom"/>.</summary>
    public static readonly StyledProperty<double> ZoomProperty =
        AvaloniaProperty.Register<DeviceShapeView, double>(nameof(Zoom), 1.0, defaultBindingMode: BindingMode.TwoWay, coerce: (_, z) => ClampZoom(z));

    /// <summary>The canvas point (canvas units) in the middle of the view while zoomed in.</summary>
    public static readonly StyledProperty<CanvasPoint> ViewCenterProperty =
        AvaloniaProperty.Register<DeviceShapeView, CanvasPoint>(nameof(ViewCenter), new CanvasPoint(0.5, 0.5), defaultBindingMode: BindingMode.TwoWay);

    private const double WheelZoomStep = 1.25;
    private const double KeyZoomStep = 1.5;
    private const double WheelScrollPx = 48.0;

    private bool _isPanning;
    private Point _panStart;
    private CanvasPoint _panStartCentre = new(0.5, 0.5);

    public bool AllowZoom
    {
        get => GetValue(AllowZoomProperty);
        set => SetValue(AllowZoomProperty, value);
    }

    public double Zoom
    {
        get => GetValue(ZoomProperty);
        set => SetValue(ZoomProperty, value);
    }

    public CanvasPoint ViewCenter
    {
        get => GetValue(ViewCenterProperty);
        set => SetValue(ViewCenterProperty, value);
    }

    private bool IsZoomed => Zoom > 1.0001;

    /// <summary>Zoom is offered only on full-size interactive drawings that explicitly opt in.</summary>
    private bool CanZoom => AllowZoom && Interactive && !Compact;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if ((change.Property == AllowZoomProperty && !AllowZoom) ||
            (change.Property == LayoutProperty && Layout is null))
        {
            _isPanning = false;
            SetView(1.0, 0.5, 0.5);
        }
    }

    private static double ClampZoom(double zoom) => double.IsFinite(zoom) ? Math.Clamp(zoom, 1.0, MaxZoom) : 1.0;

    /// <summary>The whole canvas fitted into the control: what is drawn at zoom 1, and the window the zoomed canvas is seen through.</summary>
    private Rect FitCanvasRect(Size size, double aspectRatio)
    {
        var pad = Compact ? 6.0 : 12.0;
        var ratio = aspectRatio > 0.1 ? aspectRatio : 1.0;
        var availW = Math.Max(0, size.Width - (2 * pad));
        var availH = Math.Max(0, size.Height - (2 * pad));
        if (availW <= 0 || availH <= 0)
        {
            return default;
        }

        var width = Math.Min(availW, availH * ratio);
        var height = width / ratio;
        return new Rect((size.Width - width) * 0.5, (size.Height - height) * 0.5, width, height);
    }

    /// <summary>Where the canvas is drawn: fitted, then magnified about <see cref="ViewCenter"/> and kept filling the window.</summary>
    private Rect ComputeCanvasRect(Size size, double aspectRatio)
    {
        var fit = FitCanvasRect(size, aspectRatio);
        if (!IsZoomed || fit.Width <= 0 || fit.Height <= 0)
        {
            return fit;
        }

        var zoom = Zoom;
        var centre = ViewCenter ?? new CanvasPoint(0.5, 0.5);
        var w = fit.Width * zoom;
        var h = fit.Height * zoom;
        var x = Math.Clamp(fit.Center.X - (centre.X * w), fit.Right - w, fit.X);
        var y = Math.Clamp(fit.Center.Y - (centre.Y * h), fit.Bottom - h, fit.Y);
        return new Rect(x, y, w, h);
    }

    /// <summary>The part of the control the canvas shows through (all of the drawing when not zoomed in).</summary>
    private Rect Viewport(DevicePhysicalLayout layout) => FitCanvasRect(Bounds.Size, layout.AspectRatio);

    /// <summary>The visible viewport rectangle for the current layout in control coordinates, or null.</summary>
    internal Rect? GetViewportRect() => Layout is { } layout ? Viewport(layout) : null;

    /// <summary>Sets the zoom and the middle of the view, kept where the canvas still fills the window.</summary>
    private void SetView(double zoom, double centreX, double centreY)
    {
        zoom = ClampZoom(zoom);
        var half = 0.5 / zoom;
        var centre = new CanvasPoint(
            Math.Clamp(double.IsFinite(centreX) ? centreX : 0.5, half, 1.0 - half),
            Math.Clamp(double.IsFinite(centreY) ? centreY : 0.5, half, 1.0 - half));
        SetCurrentValue(ZoomProperty, zoom);
        if (ViewCenter is not { } current || Math.Abs(current.X - centre.X) > 1e-12 || Math.Abs(current.Y - centre.Y) > 1e-12)
        {
            SetCurrentValue(ViewCenterProperty, centre);
        }
    }

    /// <summary>The middle of the view as it is drawn (after keeping the canvas filling the window).</summary>
    private static (double X, double Y) EffectiveCentre(Rect fit, Rect canvas) =>
        canvas.Width > 0 && canvas.Height > 0
            ? ((fit.Center.X - canvas.X) / canvas.Width, (fit.Center.Y - canvas.Y) / canvas.Height)
            : (0.5, 0.5);

    /// <summary>Zooms to <paramref name="zoom"/> keeping the canvas point under <paramref name="pos"/> where it is.</summary>
    private void ZoomAt(Point pos, double zoom)
    {
        if (Layout is not { } layout)
        {
            return;
        }

        var fit = FitCanvasRect(Bounds.Size, layout.AspectRatio);
        var canvas = ComputeCanvasRect(Bounds.Size, layout.AspectRatio);
        if (fit.Width <= 0 || fit.Height <= 0 || canvas.Width <= 0 || canvas.Height <= 0)
        {
            return;
        }

        zoom = ClampZoom(zoom);
        var px = Math.Clamp((pos.X - canvas.X) / canvas.Width, 0, 1);
        var py = Math.Clamp((pos.Y - canvas.Y) / canvas.Height, 0, 1);
        var w = fit.Width * zoom;
        var h = fit.Height * zoom;
        SetView(zoom, px + ((fit.Center.X - pos.X) / w), py + ((fit.Center.Y - pos.Y) / h));
    }

    /// <summary>Moves the view by (<paramref name="dx"/>, <paramref name="dy"/>) pixels.</summary>
    private void PanBy(double dx, double dy)
    {
        if (Layout is not { } layout)
        {
            return;
        }

        var fit = FitCanvasRect(Bounds.Size, layout.AspectRatio);
        var canvas = ComputeCanvasRect(Bounds.Size, layout.AspectRatio);
        if (canvas.Width <= 0 || canvas.Height <= 0)
        {
            return;
        }

        var (cx, cy) = EffectiveCentre(fit, canvas);
        SetView(Zoom, cx + (dx / canvas.Width), cy + (dy / canvas.Height));
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (e.Handled || !CanZoom || _isPointerDown || Layout is null)
        {
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            ZoomAt(e.GetPosition(this), Zoom * Math.Pow(WheelZoomStep, Math.Clamp(e.Delta.Y, -4, 4)));
            e.Handled = true;
        }
        else if (IsZoomed)
        {
            // Zoomed in, the wheel scrolls the drawing (not the page); Shift turns it sideways.
            var (dx, dy) = e.KeyModifiers.HasFlag(KeyModifiers.Shift)
                ? (-e.Delta.Y * WheelScrollPx, 0.0)
                : (-e.Delta.X * WheelScrollPx, -e.Delta.Y * WheelScrollPx);
            PanBy(dx, dy);
            e.Handled = true;
        }
    }

    /// <summary>Starts dragging the view with the middle button, when zoomed in. True when it did.</summary>
    private bool TryStartPan(PointerPressedEventArgs e)
    {
        if (!CanZoom || !IsZoomed || !e.GetCurrentPoint(this).Properties.IsMiddleButtonPressed || Layout is not { } layout)
        {
            return false;
        }

        var fit = FitCanvasRect(Bounds.Size, layout.AspectRatio);
        var (cx, cy) = EffectiveCentre(fit, ComputeCanvasRect(Bounds.Size, layout.AspectRatio));
        _isPanning = true;
        _panStart = e.GetPosition(this);
        _panStartCentre = new CanvasPoint(cx, cy);
        e.Pointer.Capture(this);
        e.Handled = true;
        return true;
    }

    /// <summary>Follows a middle-button drag of the view. True while one is going on.</summary>
    private bool ContinuePan(PointerEventArgs e)
    {
        if (!_isPanning || Layout is not { } layout)
        {
            return false;
        }

        var canvas = ComputeCanvasRect(Bounds.Size, layout.AspectRatio);
        if (canvas.Width > 0 && canvas.Height > 0)
        {
            var pos = e.GetPosition(this);
            SetView(
                Zoom,
                _panStartCentre.X - ((pos.X - _panStart.X) / canvas.Width),
                _panStartCentre.Y - ((pos.Y - _panStart.Y) / canvas.Height));
        }

        e.Handled = true;
        return true;
    }

    /// <summary>Ends a middle-button drag of the view. True when one ended.</summary>
    private bool EndPan(PointerEventArgs e)
    {
        if (!_isPanning)
        {
            return false;
        }

        _isPanning = false;
        if (ReferenceEquals(e.Pointer.Captured, this))
        {
            e.Pointer.Capture(null);
        }

        e.Handled = true;
        return true;
    }

    /// <summary>Ctrl and + / − / 0: zoom in, out, or back to the whole drawing. True when the key was one of them.</summary>
    private bool HandleZoomKey(KeyEventArgs e)
    {
        if (!CanZoom || !e.KeyModifiers.HasFlag(KeyModifiers.Control) || Layout is not { } layout)
        {
            return false;
        }

        var fit = FitCanvasRect(Bounds.Size, layout.AspectRatio);
        switch (e.Key)
        {
            case Key.OemPlus or Key.Add:
                ZoomAt(fit.Center, Zoom * KeyZoomStep);
                break;
            case Key.OemMinus or Key.Subtract:
                ZoomAt(fit.Center, Zoom / KeyZoomStep);
                break;
            case Key.D0 or Key.NumPad0:
                SetView(1.0, 0.5, 0.5);
                break;
            default:
                return false;
        }

        e.Handled = true;
        return true;
    }
}
