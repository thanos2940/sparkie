using System.Collections.Immutable;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using Avalonia.Platform;
using Avalonia.Rendering;
using Avalonia.Threading;
using Sparkie.Core.Color;
using Sparkie.Core.Layout;
using Sparkie.Core.Lighting;
using CoreGradientStop = Sparkie.Core.Lighting.GradientStop;

namespace Sparkie.App.Controls;

/// <summary>
/// Interactive 2D room spatial scene and static gradient preview for the Ambient page. Renders configured lights at
/// their 2D room positions around the monitor, animates active <see cref="LightingScenes"/> waves at 25 FPS or renders
/// static <see cref="LightingGradients"/> without timer ticks, and overlays a draggable 0–360° directional flow vector
/// when <see cref="SpatialScenes"/> is enabled.
/// </summary>
[SuppressMessage(
    "Reliability",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "Avalonia Control lifecycle disposes _backdropBitmap in OnDetachedFromVisualTree.")]
public sealed class SpatialScenePreview : Control, ICustomHitTest
{
    public static readonly StyledProperty<IReadOnlyList<PreviewLayer>?> LayersProperty =
        AvaloniaProperty.Register<SpatialScenePreview, IReadOnlyList<PreviewLayer>?>(nameof(Layers));

    public static readonly StyledProperty<double> AspectRatioProperty =
        AvaloniaProperty.Register<SpatialScenePreview, double>(nameof(AspectRatio), 16.0 / 9.0);

    public static readonly StyledProperty<string?> SceneIdProperty =
        AvaloniaProperty.Register<SpatialScenePreview, string?>(nameof(SceneId), "aurora");

    public static readonly StyledProperty<bool> SpatialScenesProperty =
        AvaloniaProperty.Register<SpatialScenePreview, bool>(nameof(SpatialScenes), true);

    public static readonly StyledProperty<double> DirectionDegreesProperty =
        AvaloniaProperty.Register<SpatialScenePreview, double>(
            nameof(DirectionDegrees),
            0.0,
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<double> SceneSpeedPercentProperty =
        AvaloniaProperty.Register<SpatialScenePreview, double>(nameof(SceneSpeedPercent), 100.0);

    public static readonly StyledProperty<double> BrightnessPercentProperty =
        AvaloniaProperty.Register<SpatialScenePreview, double>(nameof(BrightnessPercent), 85.0);

    public static readonly StyledProperty<bool> IsActiveProperty =
        AvaloniaProperty.Register<SpatialScenePreview, bool>(nameof(IsActive));

    public static readonly StyledProperty<IReadOnlyList<string>?> HighlightIdsProperty =
        AvaloniaProperty.Register<SpatialScenePreview, IReadOnlyList<string>?>(nameof(HighlightIds));

    public static readonly StyledProperty<string?> ScopeLabelProperty =
        AvaloniaProperty.Register<SpatialScenePreview, string?>(nameof(ScopeLabel));

    public static readonly StyledProperty<bool> IsGradientModeProperty =
        AvaloniaProperty.Register<SpatialScenePreview, bool>(nameof(IsGradientMode));

    public static readonly StyledProperty<IReadOnlyList<CoreGradientStop>?> GradientStopsProperty =
        AvaloniaProperty.Register<SpatialScenePreview, IReadOnlyList<CoreGradientStop>?>(nameof(GradientStops));

    private const int BackdropWidth = 48;
    private const int BackdropHeight = 28;
    private const double FrameCornerRadius = 12;
    private const double GridStep = 28;
    private const double CardinalHitRadius = 14;

    private static readonly IBrush CanvasFillBrush = new ImmutableSolidColorBrush(Color.FromRgb(0x0C, 0x0E, 0x13));
    private static readonly IPen CanvasBorderPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(0x23, 0x27, 0x31)), 1);
    private static readonly IPen FocusRingInnerPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(0x0E, 0x10, 0x15)), 4.5);
    private static readonly IPen FocusRingOuterPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(0xFF, 0xC2, 0x78)), 2.5);
    private static readonly IPen GridPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromArgb(0x24, 0x4A, 0x55, 0x68)), 1);
    private static readonly IBrush MonitorFillBrush = new ImmutableSolidColorBrush(Color.FromArgb(0xD8, 0x0E, 0x10, 0x16));
    private static readonly IPen MonitorBorderPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromArgb(0x88, 0x4A, 0x52, 0x64)), 1.25);
    private static readonly IBrush MonitorStandBrush = new ImmutableSolidColorBrush(Color.FromRgb(0x23, 0x27, 0x33));
    private static readonly IBrush DeviceHousingBrush = new ImmutableSolidColorBrush(Color.FromArgb(0xCC, 0x13, 0x16, 0x1E));
    private static readonly IPen DeviceHousingPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)), 1);
    private static readonly IPen TargetOutlinePen = new ImmutablePen(new ImmutableSolidColorBrush(PreviewDrawing.AccentColor), 1.75);
    private static readonly IPen TargetGlowPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xA9, 0x4D)), 4.5);
    private static readonly IBrush TagFillBrush = new ImmutableSolidColorBrush(Color.FromArgb(0xD6, 0x0C, 0x0E, 0x13));
    private static readonly IPen TagBorderPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromArgb(0x88, 0x2E, 0x33, 0x40)), 1);
    private static readonly IPen TagBorderHighlightPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromArgb(0x88, 0xFF, 0xA9, 0x4D)), 1);
    private static readonly IBrush TagTextBrush = new ImmutableSolidColorBrush(Color.FromRgb(0xC9, 0xCE, 0xD8));
    private static readonly IPen ScopePillBorder = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromArgb(0x70, 0xFF, 0xA9, 0x4D)), 1);
    private static readonly IBrush ScopePillTextBrush = new ImmutableSolidColorBrush(Color.FromRgb(0xE2, 0xE2, 0xE8));
    private static readonly IBrush TagTextHighlightBrush = Brushes.White;
    private static readonly Rgb NonTargetIdleColor = new(0x28, 0x36, 0x4E);
    private static readonly ImmutableArray<CoreGradientStop> DefaultHardwareRamp =
        ImmutableArray.CreateRange(HardwareMetricSettings.CreateDefaultColorRamp());
    private readonly HardwareMetricSettings _hardwareSettingsScratch = new();
    private static readonly IPen CompassRingPen = new ImmutablePen(
        new ImmutableSolidColorBrush(Color.FromArgb(0x70, 0xA3, 0xAA, 0xB7)),
        1,
        new ImmutableDashStyle([3, 5], 0));
    private static readonly IPen CardinalTickPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromArgb(0xB0, 0xC9, 0xCE, 0xD8)), 1.5);
    private static readonly IPen ActiveCardinalTickPen = new ImmutablePen(new ImmutableSolidColorBrush(PreviewDrawing.AccentColor), 2);
    private static readonly IPen ArrowGlowPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromArgb(0x55, 0xFF, 0xA9, 0x4D)), 5, lineCap: PenLineCap.Round);
    private static readonly IPen ArrowShaftPen = new ImmutablePen(new ImmutableSolidColorBrush(PreviewDrawing.AccentColor), 2, lineCap: PenLineCap.Round);
    private static readonly IBrush ArrowHandleFill = new ImmutableSolidColorBrush(PreviewDrawing.AccentColor);
    private static readonly IPen ArrowHandleBorderPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(0x0C, 0x0E, 0x13)), 2);
    private static readonly IPen ArrowChevronPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(0x1B, 0x12, 0x08)), 1.6, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
    private static readonly IBrush CenterDotBrush = new ImmutableSolidColorBrush(Color.FromArgb(0xAA, 0xFF, 0xA9, 0x4D));
    private static readonly IBrush DegreePillFill = new ImmutableSolidColorBrush(Color.FromArgb(0xE8, 0x0C, 0x0E, 0x13));
    private static readonly IPen DegreePillBorder = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromArgb(0x99, 0xFF, 0xA9, 0x4D)), 1);
    private static readonly IBrush DegreePillTextBrush = new ImmutableSolidColorBrush(Color.FromRgb(0xFF, 0xB8, 0x66));
    private static readonly IBrush PerDevicePillTextBrush = new ImmutableSolidColorBrush(Color.FromRgb(0xA3, 0xAA, 0xB7));
    private static readonly Typeface LabelTypeface = new(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold);

    private readonly DispatcherTimer _timer;
    private readonly BrushCache _brushes = new();
    private readonly TextLayoutCache _text = new(LabelTypeface);
    private readonly Vector2[] _backdropCoords;
    private readonly Vector3[] _backdropLinear = new Vector3[BackdropWidth * BackdropHeight];
    private readonly byte[] _backdropPixels = new byte[BackdropWidth * BackdropHeight * 4];

    private readonly List<Rect> _placedTags = [];
    private readonly List<PhysicalCoordCacheEntry> _physicalCoordCache = [];

    private WriteableBitmap? _backdropBitmap;
    private Vector2[] _coordBuffer = [];
    private Vector3[] _linearBuffer = [];
    private Rgb[] _rgbBuffer = [];
    private Rect[] _partBounds = [];
    private bool[] _partHasBounds = [];
    private int _physicalCoordCacheBuildCount;
    private double _sceneTime;
    private long _lastTickTimestamp;
    private bool _isAttached;
    private bool _isDraggingDirection;
    private Window? _hostWindow;
    private Cursor? _handCursor;

    private Point _compassCenter;
    private double _compassRadius;
    private Point _arrowTip;
    private Rect _scopePillRect;
    private Rect _degreePillRect;

    static SpatialScenePreview()
    {
        AffectsRender<SpatialScenePreview>(
            LayersProperty,
            AspectRatioProperty,
            SceneIdProperty,
            SpatialScenesProperty,
            DirectionDegreesProperty,
            SceneSpeedPercentProperty,
            BrightnessPercentProperty,
            IsActiveProperty,
            HighlightIdsProperty,
            ScopeLabelProperty,
            IsGradientModeProperty,
            GradientStopsProperty);
    }

    public SpatialScenePreview()
    {
        Focusable = true;
        FocusAdorner = null;
        ClipToBounds = true;
        _backdropCoords = BuildBackdropCoords();
        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(40), // 25 FPS
        };
        _timer.Tick += OnAnimationTick;
    }

    public IReadOnlyList<PreviewLayer>? Layers
    {
        get => GetValue(LayersProperty);
        set => SetValue(LayersProperty, value);
    }

    public double AspectRatio
    {
        get => GetValue(AspectRatioProperty);
        set => SetValue(AspectRatioProperty, value);
    }

    public string? SceneId
    {
        get => GetValue(SceneIdProperty);
        set => SetValue(SceneIdProperty, value);
    }

    public bool SpatialScenes
    {
        get => GetValue(SpatialScenesProperty);
        set => SetValue(SpatialScenesProperty, value);
    }

    public double DirectionDegrees
    {
        get => GetValue(DirectionDegreesProperty);
        set => SetValue(DirectionDegreesProperty, value);
    }

    public double SceneSpeedPercent
    {
        get => GetValue(SceneSpeedPercentProperty);
        set => SetValue(SceneSpeedPercentProperty, value);
    }

    public double BrightnessPercent
    {
        get => GetValue(BrightnessPercentProperty);
        set => SetValue(BrightnessPercentProperty, value);
    }

    public bool IsActive
    {
        get => GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    public IReadOnlyList<string>? HighlightIds
    {
        get => GetValue(HighlightIdsProperty);
        set => SetValue(HighlightIdsProperty, value);
    }

    public bool IsGradientMode
    {
        get => GetValue(IsGradientModeProperty);
        set => SetValue(IsGradientModeProperty, value);
    }

    public IReadOnlyList<CoreGradientStop>? GradientStops
    {
        get => GetValue(GradientStopsProperty);
        set => SetValue(GradientStopsProperty, value);
    }

    public string? ScopeLabel
    {
        get => GetValue(ScopeLabelProperty);
        set => SetValue(ScopeLabelProperty, value);
    }

    internal bool IsAnimationRunningForTesting => _timer.IsEnabled;

    internal Point CompassCenterForTesting => _compassCenter;

    internal double CompassRadiusForTesting => _compassRadius;

    internal Point ArrowTipForTesting => _arrowTip;

    internal Rect ScopePillRectForTesting => _scopePillRect;

    internal Rect DegreePillRectForTesting => _degreePillRect;

    internal int PhysicalCoordCacheBuildCountForTesting => _physicalCoordCacheBuildCount;

    internal int PhysicalCoordCacheCountForTesting => _physicalCoordCache.Count;

    internal bool IsLayerTargetedForTesting(string layerId)
    {
        var ids = HighlightIds;
        return ids is null || ContainsId(ids, layerId);
    }

    public bool HitTest(Point point) => IsHitTestVisible && new Rect(Bounds.Size).Contains(point);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;
        if (TopLevel.GetTopLevel(this) is Window window)
        {
            _hostWindow = window;
            _hostWindow.PropertyChanged += OnHostWindowPropertyChanged;
        }

        UpdateAnimationState();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _isAttached = false;
        _isDraggingDirection = false;
        if (_hostWindow is not null)
        {
            _hostWindow.PropertyChanged -= OnHostWindowPropertyChanged;
            _hostWindow = null;
        }

        _timer.Stop();
        _backdropBitmap?.Dispose();
        _backdropBitmap = null;
        _physicalCoordCache.Clear();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsActiveProperty
            || change.Property == IsVisibleProperty
            || change.Property == IsGradientModeProperty)
        {
            UpdateAnimationState();
        }
        else if (change.Property == SpatialScenesProperty && !SpatialScenes)
        {
            _isDraggingDirection = false;
            Cursor = null;
        }
    }

    private void OnHostWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        // Closing to the tray hides the window without detaching this control, so both have to restart the animation.
        if (e.Property == Window.WindowStateProperty || e.Property == IsVisibleProperty)
        {
            UpdateAnimationState();
        }
    }

    private void UpdateAnimationState()
    {
        var shouldRun = _isAttached
            && IsActive
            && !IsGradientMode
            && IsVisible
            && (_hostWindow is null || (_hostWindow.IsVisible && _hostWindow.WindowState != WindowState.Minimized));

        if (shouldRun)
        {
            if (!_timer.IsEnabled)
            {
                _lastTickTimestamp = Stopwatch.GetTimestamp();
                _timer.Start();
            }
        }
        else if (_timer.IsEnabled)
        {
            _timer.Stop();
        }
    }

    private void OnAnimationTick(object? sender, EventArgs e)
    {
        if (IsGradientMode || !IsEffectivelyVisible || (_hostWindow is not null && _hostWindow.WindowState == WindowState.Minimized))
        {
            _timer.Stop();
            return;
        }

        var now = Stopwatch.GetTimestamp();
        var elapsed = _lastTickTimestamp > 0
            ? Math.Clamp(Stopwatch.GetElapsedTime(_lastTickTimestamp, now).TotalSeconds, 0.0, 0.25)
            : 0.04;
        _lastTickTimestamp = now;

        var speed = Math.Clamp(SceneSpeedPercent / 100.0, LightingSettings.MinSceneSpeed, LightingSettings.MaxSceneSpeed);
        _sceneTime += elapsed * speed;
        if (_sceneTime > 1_000_000.0)
        {
            _sceneTime %= 10_000.0;
        }

        InvalidateVisual();
    }

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        InvalidateVisual();
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!SpatialScenes)
        {
            return;
        }

        if (e.KeyModifiers is not (KeyModifiers.None or KeyModifiers.Shift))
        {
            return;
        }

        var step = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 15.0 : 5.0;
        double next;
        switch (e.Key)
        {
            case Key.Left:
                next = NormalizeDegrees(DirectionDegrees - step);
                break;
            case Key.Right:
                next = NormalizeDegrees(DirectionDegrees + step);
                break;
            case Key.Home when e.KeyModifiers == KeyModifiers.None:
                next = 0.0;
                break;
            default:
                return;
        }

        SetCurrentValue(DirectionDegreesProperty, next);
        e.Handled = true;
        InvalidateVisual();
    }

    private static double NormalizeDegrees(double degrees)
    {
        var normalized = Math.Round(degrees) % 360.0;
        if (normalized < 0.0)
        {
            normalized += 360.0;
        }

        return normalized;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!SpatialScenes || Bounds.Width < 16 || Bounds.Height < 16)
        {
            return;
        }

        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        Focus(NavigationMethod.Pointer);

        var pos = point.Position;
        if (TryHitCardinalMarker(pos, out var cardinalDegrees))
        {
            SetCurrentValue(DirectionDegreesProperty, cardinalDegrees);
            _isDraggingDirection = true;
            e.Pointer.Capture(this);
            e.Handled = true;
            InvalidateVisual();
            return;
        }

        _isDraggingDirection = true;
        UpdateDirectionFromPointer(pos, e.KeyModifiers);
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!SpatialScenes)
        {
            return;
        }

        var pos = e.GetPosition(this);
        if (_isDraggingDirection)
        {
            UpdateDirectionFromPointer(pos, e.KeyModifiers);
            e.Handled = true;
            return;
        }

        var desired = _handCursor ??= new Cursor(StandardCursorType.Hand);
        if (!ReferenceEquals(Cursor, desired))
        {
            Cursor = desired;
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_isDraggingDirection)
        {
            return;
        }

        _isDraggingDirection = false;
        if (ReferenceEquals(e.Pointer.Captured, this))
        {
            e.Pointer.Capture(null);
        }

        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _isDraggingDirection = false;
    }

    private bool TryHitCardinalMarker(Point pos, out double degrees)
    {
        if (_compassRadius <= 4)
        {
            degrees = 0;
            return false;
        }

        ReadOnlySpan<(double Angle, double Dx, double Dy)> cardinals =
        [
            (0.0, 1.0, 0.0),
            (90.0, 0.0, 1.0),
            (180.0, -1.0, 0.0),
            (270.0, 0.0, -1.0),
        ];

        for (var i = 0; i < cardinals.Length; i++)
        {
            var (angle, dx, dy) = cardinals[i];
            var marker = new Point(
                _compassCenter.X + (dx * _compassRadius),
                _compassCenter.Y + (dy * _compassRadius));
            if (Distance(pos, marker) <= CardinalHitRadius)
            {
                degrees = angle;
                return true;
            }
        }

        degrees = 0;
        return false;
    }

    private void UpdateDirectionFromPointer(Point pos, KeyModifiers modifiers)
    {
        var dx = pos.X - _compassCenter.X;
        var dy = pos.Y - _compassCenter.Y;
        if ((dx * dx) + (dy * dy) < 9.0)
        {
            return;
        }

        var deg = Math.Atan2(dy, dx) * (180.0 / Math.PI);
        if (deg < 0.0)
        {
            deg += 360.0;
        }

        if (modifiers.HasFlag(KeyModifiers.Shift))
        {
            deg = Math.Round(deg / 15.0) * 15.0;
        }
        else
        {
            deg = Math.Round(deg);
        }

        deg %= 360.0;
        if (deg < 0.0)
        {
            deg += 360.0;
        }

        SetCurrentValue(DirectionDegreesProperty, deg);
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var bounds = new Rect(Bounds.Size);
        if (bounds.Width < 16 || bounds.Height < 16)
        {
            return;
        }

        var isGradient = IsGradientMode;
        var scene = LightingScenes.Find(SceneId);
        Span<CoreGradientStop> stopsBuffer = stackalloc CoreGradientStop[LightingSettings.MaxGradientStops];
        var gradientStops = isGradient ? CopyGradientStops(GradientStops, stopsBuffer) : ReadOnlySpan<CoreGradientStop>.Empty;
        var brightness = (float)Math.Clamp(BrightnessPercent / 100.0, LightingSettings.MinBrightness, LightingSettings.MaxBrightness);
        var angleRadians = (float)(DirectionDegrees * (Math.PI / 180.0));
        var innerBounds = bounds.Deflate(0.5);
        var clipRect = new RoundedRect(innerBounds, FrameCornerRadius);

        // 1. Canvas background and clipped interior.
        _placedTags.Clear();
        _scopePillRect = default;
        _degreePillRect = default;

        // Pre-compute top corner pill rects and reserve them in _placedTags so device name tags never overlap them.
        var normDeg = ((Math.Round(DirectionDegrees) % 360) + 360) % 360;
        FormattedText? degreeText = null;
        if (SpatialScenes)
        {
            degreeText = _text.Get(FormatDirectionLabel(normDeg), 10, DegreePillTextBrush);
            var pillWidth = degreeText.Width + 14;
            var pillHeight = degreeText.Height + 6;
            _degreePillRect = new Rect(bounds.Width - pillWidth - 8, 8, pillWidth, pillHeight);
            _placedTags.Add(_degreePillRect);
        }

        var scopeLabel = ScopeLabel;
        FormattedText? scopeText = null;
        if (!string.IsNullOrWhiteSpace(scopeLabel))
        {
            scopeText = _text.Get(scopeLabel, 10, ScopePillTextBrush);
            var maxScopeRight = _degreePillRect.Width > 0 ? Math.Max(40, _degreePillRect.Left - 8) : bounds.Width - 8;
            var rawWidth = scopeText.Width + 24;
            var pillWidth = Math.Min(rawWidth, Math.Max(24, maxScopeRight - 8));
            var pillHeight = scopeText.Height + 6;
            _scopePillRect = new Rect(8, 8, pillWidth, pillHeight);
            _placedTags.Add(_scopePillRect);
        }

        context.DrawRectangle(CanvasFillBrush, null, innerBounds, FrameCornerRadius, FrameCornerRadius);
        using (context.PushClip(clipRect))
        {
            // 2. Live 2D wave or static gradient backdrop (spatial room field when Room sync is active).
            if (SpatialScenes)
            {
                DrawSpatialBackdrop(context, bounds, scene, isGradient, gradientStops, angleRadians, brightness);
            }

            // 3. Subtle room coordinate grid.
            DrawRoomGrid(context, bounds);

            // 4. Compute monitor rectangle centered with room margins for surrounding lights.
            var monitor = ComputeMonitorRect(bounds);
            DrawMonitor(context, monitor);

            // 5. Render each configured light at its 2D room position with live scene or gradient colors.
            var layers = Layers;
            if (layers is { Count: > 0 })
            {
                if (_physicalCoordCache.Count > layers.Count)
                {
                    _physicalCoordCache.RemoveRange(layers.Count, _physicalCoordCache.Count - layers.Count);
                }

                var highlightIds = HighlightIds;
                if (highlightIds is not null)
                {
                    for (var i = 0; i < layers.Count; i++)
                    {
                        var layer = layers[i];
                        if (!ContainsId(highlightIds, layer.Id))
                        {
                            DrawLayer(context, layer, i, monitor, scene, isGradient, gradientStops, angleRadians, brightness, isTargeted: false, isTargetedHighlight: false);
                        }
                    }

                    for (var i = 0; i < layers.Count; i++)
                    {
                        var layer = layers[i];
                        if (ContainsId(highlightIds, layer.Id))
                        {
                            DrawLayer(context, layer, i, monitor, scene, isGradient, gradientStops, angleRadians, brightness, isTargeted: true, isTargetedHighlight: true);
                        }
                    }
                }
                else
                {
                    for (var i = 0; i < layers.Count; i++)
                    {
                        DrawLayer(context, layers[i], i, monitor, scene, isGradient, gradientStops, angleRadians, brightness, isTargeted: true, isTargetedHighlight: false);
                    }
                }
            }
            else
            {
                _physicalCoordCache.Clear();
            }

            // 6. Interactive 0–360° directional flow arrow overlay (or Per-device indicator) and top-left scope pill.
            DrawDirectionOverlay(context, monitor, normDeg, degreeText);
            if (scopeText is not null && _scopePillRect.Width > 0)
            {
                DrawScopePill(context, scopeText, _scopePillRect);
            }
        }

        // Crisp outer frame border (or high-contrast focus-visible ring when keyboard-focused).
        context.DrawRectangle(null, CanvasBorderPen, innerBounds, FrameCornerRadius, FrameCornerRadius);
        if (Classes.Contains(":focus-visible"))
        {
            var focusBounds = bounds.Deflate(1.5);
            var radius = Math.Max(0, FrameCornerRadius - 1);
            context.DrawRectangle(null, FocusRingInnerPen, focusBounds, radius, radius);
            context.DrawRectangle(null, FocusRingOuterPen, focusBounds, radius, radius);
        }
    }

    private void DrawSpatialBackdrop(
        DrawingContext context,
        Rect bounds,
        LightingScene scene,
        bool isGradient,
        ReadOnlySpan<CoreGradientStop> gradientStops,
        float angleRadians,
        float brightness)
    {
        if (isGradient)
        {
            LightingGradients.RenderSpatial(_backdropLinear, _backdropCoords, gradientStops, angleRadians);
        }
        else
        {
            scene.RenderSpatial(_backdropLinear, _backdropCoords, _sceneTime, angleRadians);
        }

        _backdropBitmap ??= new WriteableBitmap(
            new PixelSize(BackdropWidth, BackdropHeight),
            new Avalonia.Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Premul);

        // Subtle atmospheric wave glow behind the monitor & lights.
        EncodeBackdropPixels(_backdropLinear, _backdropPixels, brightness);

        using (var locked = _backdropBitmap.Lock())
        {
            CopyBackdropPixels(_backdropPixels, locked.Address, BackdropWidth, BackdropHeight, locked.RowBytes);
        }

        context.DrawImage(_backdropBitmap, new Rect(0, 0, BackdropWidth, BackdropHeight), bounds);
    }

    private static void DrawRoomGrid(DrawingContext context, Rect bounds)
    {
        for (var x = GridStep; x < bounds.Width; x += GridStep)
        {
            context.DrawLine(GridPen, new Point(x, 0), new Point(x, bounds.Height));
        }

        for (var y = GridStep; y < bounds.Height; y += GridStep)
        {
            context.DrawLine(GridPen, new Point(0, y), new Point(bounds.Width, y));
        }
    }

    private Rect ComputeMonitorRect(Rect bounds)
    {
        var ratio = double.IsFinite(AspectRatio) && AspectRatio > 0.2 ? Math.Clamp(AspectRatio, 0.5, 4.0) : 16.0 / 9.0;
        var marginX = Math.Max(68, bounds.Width * 0.28);
        var marginY = Math.Max(26, bounds.Height * 0.21);
        var availW = Math.Max(56, bounds.Width - (2 * marginX));
        var availH = Math.Max(36, bounds.Height - (2 * marginY));

        var width = Math.Min(availW, availH * ratio);
        var height = width / ratio;
        var x = (bounds.Width - width) * 0.5;
        var y = ((bounds.Height - height) * 0.5) - 6;
        return new Rect(x, Math.Max(16, y), width, height);
    }

    private static void DrawMonitor(DrawingContext context, Rect monitor)
    {
        // Subtle stand beneath the display.
        var stemW = Math.Clamp(monitor.Width * 0.10, 10, 20);
        var stemH = Math.Clamp(monitor.Height * 0.11, 5, 10);
        var baseW = Math.Clamp(monitor.Width * 0.28, 30, 58);
        var stemRect = new Rect(monitor.Center.X - (stemW * 0.5), monitor.Bottom, stemW, stemH);
        var baseRect = new Rect(monitor.Center.X - (baseW * 0.5), stemRect.Bottom - 1, baseW, 3);
        context.DrawRectangle(MonitorStandBrush, null, stemRect, 1, 1);
        context.DrawRectangle(MonitorStandBrush, null, baseRect, 1.5, 1.5);

        // Display frame.
        context.DrawRectangle(MonitorFillBrush, MonitorBorderPen, monitor, 8, 8);
    }

    private void DrawLayer(
        DrawingContext context,
        PreviewLayer layer,
        int layerIndex,
        Rect monitor,
        LightingScene scene,
        bool isGradient,
        ReadOnlySpan<CoreGradientStop> gradientStops,
        float angleRadians,
        float brightness,
        bool isTargeted,
        bool isTargetedHighlight)
    {
        var opacity = isTargeted
            ? (layer.Enabled ? 1.0 : 0.32)
            : (layer.Enabled ? 0.34 : 0.22);
        using var _ = opacity < 0.99 ? context.PushOpacity(opacity) : default;

        if (layer.PhysicalLayout is { Nodes.Count: > 0 } layout)
        {
            DrawPhysicalLayer(context, layer, layout, layerIndex, monitor, scene, isGradient, gradientStops, angleRadians, brightness, isTargeted, isTargetedHighlight);
            return;
        }

        if (layerIndex < _physicalCoordCache.Count)
        {
            _physicalCoordCache[layerIndex] = default;
        }

        DrawZoneFallbackLayer(context, layer, layerIndex, monitor, scene, isGradient, gradientStops, angleRadians, brightness, isTargeted, isTargetedHighlight);
    }

    private void DrawPhysicalLayer(
        DrawingContext context,
        PreviewLayer layer,
        DevicePhysicalLayout layout,
        int layerIndex,
        Rect monitor,
        LightingScene scene,
        bool isGradient,
        ReadOnlySpan<CoreGradientStop> gradientStops,
        float angleRadians,
        float brightness,
        bool isTargeted,
        bool isTargetedHighlight)
    {
        var screenAspect = monitor.Height > 1 ? monitor.Width / monitor.Height : RoomPlacement.DefaultScreenAspect;
        var hasCustomTransform = layer.RoomTransform.HasValue;
        var transform = layer.RoomTransform?.Clamped()
            ?? RoomPlacement.DefaultTransform(layout, layer.Zones, layerIndex, screenAspect);
        var (baseW, baseH) = RoomPlacement.BaseFootprint(layout, screenAspect);

        // For unplaced dual light bars, spread them cleanly outside the left and right edges of the monitor.
        if (!hasCustomTransform && layout.Shape == DeviceShapeKind.DualLightBars)
        {
            baseW = Math.Max(baseW, screenAspect * 1.62);
            baseH = Math.Max(baseH, 0.88);
        }

        var widthPx = Math.Max(12, baseW * transform.Scale * monitor.Height);
        var heightPx = Math.Max(12, baseH * transform.Scale * monitor.Height);
        var centerPx = new Point(
            Math.Clamp(monitor.X + (transform.X * monitor.Width), 16, Math.Max(16, Bounds.Width - 16)),
            Math.Clamp(monitor.Y + (transform.Y * monitor.Height), 16, Math.Max(16, Bounds.Height - 24)));
        var localRect = new Rect(centerPx.X - (widthPx * 0.5), centerPx.Y - (heightPx * 0.5), widthPx, heightPx);

        var nodeCount = layout.Nodes.Count;
        var segmentCount = Math.Max(nodeCount, layer.Zones.Count);
        EnsureLinearBuffer(segmentCount);

        var rgbSpan = _rgbBuffer.AsSpan(0, segmentCount);
        if (isTargeted)
        {
            if (isGradient)
            {
                EvaluatePhysicalGradientColors(layout, transform, screenAspect, layerIndex, gradientStops, SpatialScenes, angleRadians, brightness, segmentCount, rgbSpan);
            }
            else
            {
                EvaluatePhysicalSceneColors(layout, transform, screenAspect, layerIndex, scene, SpatialScenes, angleRadians, brightness, segmentCount, rgbSpan);
            }
        }
        else
        {
            ResolveNonTargetedPhysicalColors(layer, layout, transform, screenAspect, layerIndex, segmentCount, rgbSpan);
        }

        var rad = transform.RotationDeg * (Math.PI / 180.0);
        var matrix = Matrix.CreateTranslation(-centerPx.X, -centerPx.Y)
            * Matrix.CreateRotation(rad)
            * Matrix.CreateTranslation(centerPx.X, centerPx.Y);

        var isOpenFrameShape = layout.Shape is DeviceShapeKind.TvPerimeter or DeviceShapeKind.DualLightBars;

        using (context.PushTransform(matrix))
        {
            if (!isOpenFrameShape)
            {
                // Soft ambient glow halo + subtle dark housing behind compact lamps/strips.
                var midColor = rgbSpan[segmentCount / 2];
                if (isTargeted)
                {
                    var haloBrush = _brushes.Get(0x38, midColor.R, midColor.G, midColor.B);
                    context.DrawRectangle(haloBrush, null, localRect.Inflate(7), 10, 10);
                }

                var housing = localRect.Inflate(2.5);
                if (isTargetedHighlight)
                {
                    context.DrawRectangle(null, TargetGlowPen, housing.Inflate(1.5), 6.5, 6.5);
                    context.DrawRectangle(DeviceHousingBrush, TargetOutlinePen, housing, 5, 5);
                }
                else
                {
                    context.DrawRectangle(DeviceHousingBrush, DeviceHousingPen, housing, 5, 5);
                }
            }
            else if (isTargetedHighlight)
            {
                DrawOpenFrameTargetOutline(context, layout, transform, localRect);
            }

            for (var i = 0; i < nodeCount; i++)
            {
                var node = layout.Nodes[i];
                var segRect = PreviewDrawing.SegmentLocalRect(node, transform, localRect, minSize: 3.5);

                var idx = Math.Clamp(node.VisualIndex, 0, segmentCount - 1);
                var rgb = rgbSpan[idx];
                var brush = _brushes.Get(rgb);

                if (isOpenFrameShape && isTargeted)
                {
                    var segHalo = _brushes.Get(0x36, rgb.R, rgb.G, rgb.B);
                    context.DrawRectangle(segHalo, null, segRect.Inflate(3.5), 5, 5);
                }

                if (node.Primitive is SegmentPrimitive.Circle or SegmentPrimitive.BulbDome)
                {
                    context.DrawEllipse(brush, null, segRect.Center, segRect.Width * 0.5, segRect.Height * 0.5);
                }
                else
                {
                    var cornerR = Math.Min(3.0, Math.Min(segRect.Width, segRect.Height) * 0.35);
                    context.DrawRectangle(brush, null, segRect, cornerR, cornerR);
                }
            }
        }

        // Compute axis-aligned bounds for label tag placement.
        var frameRect = localRect.Inflate(3);
        Span<Point> corners =
        [
            matrix.Transform(frameRect.TopLeft),
            matrix.Transform(frameRect.TopRight),
            matrix.Transform(frameRect.BottomRight),
            matrix.Transform(frameRect.BottomLeft),
        ];
        var aabb = BoundsOf(corners);
        var preferTop = layout.Shape == DeviceShapeKind.TvPerimeter;
        var preferSide = layout.Shape == DeviceShapeKind.DualLightBars;
        DrawDeviceTag(context, layer.Name, aabb, preferTop, preferSide, isTargetedHighlight);
    }

    private void DrawOpenFrameTargetOutline(DrawingContext context, DevicePhysicalLayout layout, RoomTransform transform, Rect localRect)
    {
        if (layout.Shape == DeviceShapeKind.DualLightBars)
        {
            var maxPart = 0;
            var nodes = layout.Nodes;
            for (var i = 0; i < nodes.Count; i++)
            {
                var p = nodes[i].PartIndex ?? 0;
                if (p > maxPart)
                {
                    maxPart = p;
                }
            }

            var partCount = maxPart + 1;
            EnsurePartBuffers(partCount);
            for (var p = 0; p < partCount; p++)
            {
                _partHasBounds[p] = false;
            }

            for (var i = 0; i < nodes.Count; i++)
            {
                var node = nodes[i];
                var p = node.PartIndex ?? 0;
                if ((uint)p >= (uint)partCount)
                {
                    continue;
                }

                var segRect = PreviewDrawing.SegmentLocalRect(node, transform, localRect, minSize: 3.5);
                _partBounds[p] = _partHasBounds[p] ? _partBounds[p].Union(segRect) : segRect;
                _partHasBounds[p] = true;
            }

            for (var p = 0; p < partCount; p++)
            {
                if (!_partHasBounds[p])
                {
                    continue;
                }

                var frame = _partBounds[p].Inflate(3.0);
                context.DrawRectangle(null, TargetGlowPen, frame.Inflate(1.5), 6.5, 6.5);
                context.DrawRectangle(DeviceHousingBrush, TargetOutlinePen, frame, 5, 5);
            }

            return;
        }

        var perimeter = localRect.Inflate(3.5);
        context.DrawRectangle(null, TargetGlowPen, perimeter.Inflate(1.5), 9, 9);
        context.DrawRectangle(null, TargetOutlinePen, perimeter, 8, 8);
    }

    private void EvaluatePhysicalSceneColors(
        DevicePhysicalLayout layout,
        RoomTransform transform,
        double screenAspect,
        int layerIndex,
        LightingScene scene,
        bool spatial,
        float angleRadians,
        float brightness,
        int segmentCount,
        Span<Rgb> destination)
    {
        var linearSpan = _linearBuffer.AsSpan(0, segmentCount);
        if (spatial)
        {
            var coords = GetOrBuildPhysicalCoords(layerIndex, layout, transform, segmentCount, screenAspect);
            scene.RenderSpatial(linearSpan, coords, _sceneTime, angleRadians);
        }
        else
        {
            scene.RenderLinear(linearSpan, _sceneTime + (layerIndex * 0.85));
        }

        for (var i = 0; i < segmentCount; i++)
        {
            destination[i] = ToRgb(linearSpan[i], brightness);
        }
    }

    private void EvaluatePhysicalGradientColors(
        DevicePhysicalLayout layout,
        RoomTransform transform,
        double screenAspect,
        int layerIndex,
        ReadOnlySpan<CoreGradientStop> stops,
        bool spatial,
        float angleRadians,
        float brightness,
        int segmentCount,
        Span<Rgb> destination)
    {
        var linearSpan = _linearBuffer.AsSpan(0, segmentCount);
        if (spatial)
        {
            var coords = GetOrBuildPhysicalCoords(layerIndex, layout, transform, segmentCount, screenAspect);
            LightingGradients.RenderSpatial(linearSpan, coords, stops, angleRadians);
        }
        else
        {
            LightingGradients.RenderLinear(linearSpan, stops);
        }

        for (var i = 0; i < segmentCount; i++)
        {
            destination[i] = ToRgb(linearSpan[i], brightness);
        }
    }

    private void EvaluateHardwareMetricColors(
        PreviewLightingState state,
        int segmentCount,
        Span<Rgb> destination)
    {
        var hw = _hardwareSettingsScratch;
        hw.DisplayStyle = state.HardwareDisplayStyle;
        hw.LowThreshold = state.HardwareLowThreshold;
        hw.HighThreshold = state.HardwareHighThreshold;
        hw.CriticalPulse = state.HardwareCriticalPulse;

        var ramp = state.HardwareColorRamp.IsDefaultOrEmpty ? DefaultHardwareRamp : state.HardwareColorRamp;
        hw.ColorRamp.Clear();
        for (var i = 0; i < ramp.Length; i++)
        {
            hw.ColorRamp.Add(ramp[i]);
        }

        var reading = double.IsFinite(state.HardwareReading)
            ? state.HardwareReading
            : state.HardwareLowThreshold + ((state.HardwareHighThreshold - state.HardwareLowThreshold) * 0.5);
        var linearSpan = _linearBuffer.AsSpan(0, segmentCount);
        HardwareMetricRenderer.Render(linearSpan, hw, reading, _sceneTime);
        for (var i = 0; i < segmentCount; i++)
        {
            destination[i] = ToRgb(linearSpan[i], state.Brightness);
        }
    }

    private void ResolveNonTargetedPhysicalColors(
        PreviewLayer layer,
        DevicePhysicalLayout layout,
        RoomTransform transform,
        double screenAspect,
        int layerIndex,
        int segmentCount,
        Span<Rgb> destination)
    {
        if (layer.Colors is { Count: > 0 } liveColors)
        {
            for (var i = 0; i < segmentCount; i++)
            {
                destination[i] = liveColors[Math.Clamp(i, 0, liveColors.Count - 1)];
            }

            return;
        }

        if (layer.LightingState is { } state)
        {
            if (state.Mode == LightingMode.Scene)
            {
                var layerScene = LightingScenes.Find(state.SceneId);
                var layerAngle = (float)(state.DirectionDegrees * (Math.PI / 180.0));
                EvaluatePhysicalSceneColors(layout, transform, screenAspect, layerIndex, layerScene, state.SpatialScenes, layerAngle, state.Brightness, segmentCount, destination);
                return;
            }

            if (state.Mode == LightingMode.Gradient)
            {
                var layerStops = state.GradientStops.IsDefaultOrEmpty
                    ? ReadOnlySpan<CoreGradientStop>.Empty
                    : state.GradientStops.AsSpan();
                var layerAngle = (float)(state.GradientAngleDegrees * (Math.PI / 180.0));
                EvaluatePhysicalGradientColors(layout, transform, screenAspect, layerIndex, layerStops, state.GradientSpatial, layerAngle, state.Brightness, segmentCount, destination);
                return;
            }

            if (state.Mode == LightingMode.SolidColor)
            {
                var solid = ScaleRgb(state.SolidColor, state.Brightness);
                destination.Fill(solid);
                return;
            }

            if (state.Mode == LightingMode.HardwareMetric)
            {
                EvaluateHardwareMetricColors(state, segmentCount, destination);
                return;
            }
        }

        destination.Fill(NonTargetIdleColor);
    }

    private void DrawZoneFallbackLayer(
        DrawingContext context,
        PreviewLayer layer,
        int layerIndex,
        Rect monitor,
        LightingScene scene,
        bool isGradient,
        ReadOnlySpan<CoreGradientStop> gradientStops,
        float angleRadians,
        float brightness,
        bool isTargeted,
        bool isTargetedHighlight)
    {
        var count = Math.Max(1, layer.Zones.Count);
        EnsureEvalBuffers(count);
        var coordSpan = _coordBuffer.AsSpan(0, count);
        var rgbSpan = _rgbBuffer.AsSpan(0, count);

        for (var i = 0; i < count; i++)
        {
            if (i < layer.Zones.Count && layer.Zones[i] is RectN z)
            {
                coordSpan[i] = new Vector2((float)(z.X + (z.W * 0.5)), (float)(z.Y + (z.H * 0.5)));
            }
            else
            {
                coordSpan[i] = new Vector2((i + 0.5f) / count, 0.5f);
            }
        }

        if (isTargeted)
        {
            var linearSpan = _linearBuffer.AsSpan(0, count);
            if (isGradient)
            {
                if (SpatialScenes)
                {
                    LightingGradients.RenderSpatial(linearSpan, coordSpan, gradientStops, angleRadians);
                }
                else
                {
                    LightingGradients.RenderLinear(linearSpan, gradientStops);
                }
            }
            else if (SpatialScenes)
            {
                scene.RenderSpatial(linearSpan, coordSpan, _sceneTime, angleRadians);
            }
            else
            {
                scene.RenderLinear(linearSpan, _sceneTime + (layerIndex * 0.85));
            }

            for (var i = 0; i < count; i++)
            {
                rgbSpan[i] = ToRgb(linearSpan[i], brightness);
            }
        }
        else if (layer.Colors is { Count: > 0 } liveColors)
        {
            for (var i = 0; i < count; i++)
            {
                rgbSpan[i] = liveColors[Math.Clamp(i, 0, liveColors.Count - 1)];
            }
        }
        else if (layer.LightingState is { } state)
        {
            if (state.Mode == LightingMode.Scene)
            {
                var layerScene = LightingScenes.Find(state.SceneId);
                var linearSpan = _linearBuffer.AsSpan(0, count);
                if (state.SpatialScenes)
                {
                    layerScene.RenderSpatial(linearSpan, coordSpan, _sceneTime, (float)(state.DirectionDegrees * (Math.PI / 180.0)));
                }
                else
                {
                    layerScene.RenderLinear(linearSpan, _sceneTime + (layerIndex * 0.85));
                }

                for (var i = 0; i < count; i++)
                {
                    rgbSpan[i] = ToRgb(linearSpan[i], state.Brightness);
                }
            }
            else if (state.Mode == LightingMode.Gradient)
            {
                var layerStops = state.GradientStops.IsDefaultOrEmpty
                    ? ReadOnlySpan<CoreGradientStop>.Empty
                    : state.GradientStops.AsSpan();
                var linearSpan = _linearBuffer.AsSpan(0, count);
                if (state.GradientSpatial)
                {
                    LightingGradients.RenderSpatial(linearSpan, coordSpan, layerStops, (float)(state.GradientAngleDegrees * (Math.PI / 180.0)));
                }
                else
                {
                    LightingGradients.RenderLinear(linearSpan, layerStops);
                }

                for (var i = 0; i < count; i++)
                {
                    rgbSpan[i] = ToRgb(linearSpan[i], state.Brightness);
                }
            }
            else if (state.Mode == LightingMode.SolidColor)
            {
                rgbSpan.Fill(ScaleRgb(state.SolidColor, state.Brightness));
            }
            else if (state.Mode == LightingMode.HardwareMetric)
            {
                EvaluateHardwareMetricColors(state, count, rgbSpan);
            }
            else
            {
                rgbSpan.Fill(NonTargetIdleColor);
            }
        }
        else
        {
            rgbSpan.Fill(NonTargetIdleColor);
        }

        for (var i = 0; i < count; i++)
        {
            var pt = new Point(
                monitor.X + (coordSpan[i].X * monitor.Width),
                monitor.Y + (coordSpan[i].Y * monitor.Height));
            var rgb = rgbSpan[i];
            if (isTargeted)
            {
                context.DrawEllipse(_brushes.Get(0x40, rgb.R, rgb.G, rgb.B), null, pt, 10, 10);
            }

            if (isTargetedHighlight)
            {
                context.DrawEllipse(null, TargetOutlinePen, pt, 7.5, 7.5);
            }

            context.DrawEllipse(_brushes.Get(rgb), null, pt, 4.5, 4.5);
        }
    }

    private void DrawDeviceTag(DrawingContext context, string name, Rect aabb, bool preferTop, bool preferSide, bool isTargetedHighlight)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        var text = _text.Get(name, 9.5, isTargetedHighlight ? TagTextHighlightBrush : TagTextBrush);
        const double padX = 5.0;
        const double padY = 1.5;
        var tagW = text.Width + (padX * 2);
        var tagH = text.Height + (padY * 2);

        var maxX = Math.Max(6, Bounds.Width - tagW - 6);
        var maxY = Math.Max(4, Bounds.Height - tagH - 4);
        var centeredX = Math.Clamp(aabb.Center.X - (tagW * 0.5), 6, maxX);

        Span<Point> candidates = preferTop
            ? [
                new Point(centeredX, Math.Clamp(aabb.Top - tagH - 3, 4, maxY)),
                new Point(6, 6),
                new Point(centeredX, Math.Clamp(aabb.Bottom + 3, 4, maxY)),
            ]
            : preferSide
            ? [
                new Point(Math.Clamp(aabb.Left - 2, 6, maxX), Math.Clamp(aabb.Bottom + 3, 4, maxY)),
                new Point(Math.Clamp(aabb.Left - 2, 6, maxX), Math.Clamp(aabb.Top - tagH - 3, 4, maxY)),
                new Point(centeredX, Math.Clamp(aabb.Bottom + 3, 4, maxY)),
            ]
            : [
                new Point(centeredX, Math.Clamp(aabb.Bottom + 3, 4, maxY)),
                new Point(Math.Clamp(aabb.Right + 6, 6, maxX), Math.Clamp(aabb.Center.Y - (tagH * 0.5), 4, maxY)),
                new Point(Math.Clamp(aabb.Left - tagW - 6, 6, maxX), Math.Clamp(aabb.Center.Y - (tagH * 0.5), 4, maxY)),
                new Point(centeredX, Math.Clamp(aabb.Top - tagH - 3, 4, maxY)),
            ];

        var tagRect = new Rect(candidates[0], new Size(tagW, tagH));
        for (var c = 0; c < candidates.Length; c++)
        {
            var candidate = new Rect(candidates[c], new Size(tagW, tagH));
            if (!OverlapsAnyTag(candidate))
            {
                tagRect = candidate;
                break;
            }
        }

        _placedTags.Add(tagRect);
        context.DrawRectangle(TagFillBrush, isTargetedHighlight ? TagBorderHighlightPen : TagBorderPen, tagRect, 4, 4);
        context.DrawText(text, new Point(tagRect.X + padX, tagRect.Y + padY));
    }

    private bool OverlapsAnyTag(Rect candidate)
    {
        for (var i = 0; i < _placedTags.Count; i++)
        {
            if (_placedTags[i].Inflate(2).Intersects(candidate))
            {
                return true;
            }
        }

        return false;
    }

    private void DrawDirectionOverlay(DrawingContext context, Rect monitor, double normDeg, FormattedText? degreeText)
    {
        _compassCenter = monitor.Center;
        _compassRadius = Math.Clamp(Math.Min(monitor.Width, monitor.Height) * 0.34, 22, 42);

        if (!SpatialScenes)
        {
            _arrowTip = _compassCenter;
            var label = _text.Get(IsGradientMode ? "Per-device gradient" : "Per-device motion", 10, PerDevicePillTextBrush);
            var pillW = label.Width + 14;
            var pillH = label.Height + 6;
            var pillRect = new Rect(
                _compassCenter.X - (pillW * 0.5),
                _compassCenter.Y - (pillH * 0.5),
                pillW,
                pillH);
            context.DrawRectangle(DegreePillFill, TagBorderPen, pillRect, pillH * 0.5, pillH * 0.5);
            context.DrawText(label, new Point(pillRect.X + 7, pillRect.Y + 3));
            return;
        }

        // Subtle dashed compass ring.
        context.DrawEllipse(null, CompassRingPen, _compassCenter, _compassRadius, _compassRadius);

        // Four cardinal ticks (0° right, 90° down, 180° left, 270° up).
        ReadOnlySpan<(double Angle, double Dx, double Dy)> cardinals =
        [
            (0.0, 1.0, 0.0),
            (90.0, 0.0, 1.0),
            (180.0, -1.0, 0.0),
            (270.0, 0.0, -1.0),
        ];
        for (var i = 0; i < cardinals.Length; i++)
        {
            var (angle, dx, dy) = cardinals[i];
            var inner = new Point(_compassCenter.X + (dx * (_compassRadius - 4)), _compassCenter.Y + (dy * (_compassRadius - 4)));
            var outer = new Point(_compassCenter.X + (dx * (_compassRadius + 3)), _compassCenter.Y + (dy * (_compassRadius + 3)));
            var pen = Math.Abs(normDeg - angle) < 0.5 ? ActiveCardinalTickPen : CardinalTickPen;
            context.DrawLine(pen, inner, outer);
        }

        // Directional flow vector shaft + draggable arrowhead handle.
        var rad = DirectionDegrees * (Math.PI / 180.0);
        var cos = Math.Cos(rad);
        var sin = Math.Sin(rad);
        var tail = new Point(_compassCenter.X - (cos * (_compassRadius * 0.35)), _compassCenter.Y - (sin * (_compassRadius * 0.35)));
        _arrowTip = new Point(_compassCenter.X + (cos * _compassRadius), _compassCenter.Y + (sin * _compassRadius));

        context.DrawLine(ArrowGlowPen, tail, _arrowTip);
        context.DrawLine(ArrowShaftPen, tail, _arrowTip);
        context.DrawEllipse(CenterDotBrush, null, _compassCenter, 2.5, 2.5);

        // Circular draggable handle with crisp directional chevron inside.
        const double handleRadius = 8.0;
        context.DrawEllipse(ArrowHandleFill, ArrowHandleBorderPen, _arrowTip, handleRadius, handleRadius);

        var perpX = -sin;
        var perpY = cos;
        var tipFront = new Point(_arrowTip.X + (cos * 3.0), _arrowTip.Y + (sin * 3.0));
        var wing1 = new Point(_arrowTip.X - (cos * 2.2) + (perpX * 3.2), _arrowTip.Y - (sin * 2.2) + (perpY * 3.2));
        var wing2 = new Point(_arrowTip.X - (cos * 2.2) - (perpX * 3.2), _arrowTip.Y - (sin * 2.2) - (perpY * 3.2));
        context.DrawLine(ArrowChevronPen, wing1, tipFront);
        context.DrawLine(ArrowChevronPen, wing2, tipFront);

        // Crisp degree pill badge anchored in the top-right corner so it never collides with lights around the monitor.
        if (degreeText is not null && _degreePillRect.Width > 0)
        {
            context.DrawRectangle(DegreePillFill, DegreePillBorder, _degreePillRect, _degreePillRect.Height * 0.5, _degreePillRect.Height * 0.5);
            context.DrawText(degreeText, new Point(_degreePillRect.X + 7, _degreePillRect.Y + 3));
        }
    }

    private static void DrawScopePill(DrawingContext context, FormattedText label, Rect pillRect)
    {
        var radius = pillRect.Height * 0.5;
        context.DrawRectangle(DegreePillFill, ScopePillBorder, pillRect, radius, radius);
        using (context.PushClip(new RoundedRect(pillRect.Deflate(1), Math.Max(0, radius - 1))))
        {
            var dotCenter = new Point(pillRect.X + 9.5, pillRect.Center.Y);
            context.DrawEllipse(ArrowHandleFill, null, dotCenter, 2.5, 2.5);
            context.DrawText(label, new Point(pillRect.X + 16, pillRect.Y + 3));
        }
    }

    private void EnsureLinearBuffer(int count)
    {
        if (_linearBuffer.Length < count)
        {
            _linearBuffer = new Vector3[count];
        }

        if (_rgbBuffer.Length < count)
        {
            _rgbBuffer = new Rgb[count];
        }
    }

    private void EnsureEvalBuffers(int count)
    {
        if (_coordBuffer.Length < count)
        {
            _coordBuffer = new Vector2[count];
        }

        EnsureLinearBuffer(count);
    }

    internal Vector2[] GetOrBuildPhysicalCoords(
        int layerIndex,
        DevicePhysicalLayout layout,
        RoomTransform transform,
        int segmentCount,
        double screenAspect)
    {
        var clamped = transform.Clamped();
        while (_physicalCoordCache.Count <= layerIndex)
        {
            _physicalCoordCache.Add(default);
        }

        var entry = _physicalCoordCache[layerIndex];
        if (entry.Coords is not null
            && Equals(entry.Layout, layout)
            && entry.Transform == clamped
            && entry.SegmentCount == segmentCount
            && entry.ScreenAspect.Equals(screenAspect))
        {
            return entry.Coords;
        }

        var coords = entry.Coords is { Length: var len } && len == segmentCount
            ? entry.Coords
            : new Vector2[segmentCount];

        var fallback = new Vector2((float)clamped.X, (float)clamped.Y);
        coords.AsSpan().Fill(fallback);

        var nodes = layout.Nodes;
        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if ((uint)node.VisualIndex >= (uint)segmentCount)
            {
                continue;
            }

            var localCx = node.Bounds.X + (node.Bounds.W * 0.5);
            var localCy = node.Bounds.Y + (node.Bounds.H * 0.5);
            var (nx, ny) = RoomPlacement.MapLocalPoint(layout, clamped, localCx, localCy, screenAspect);
            coords[node.VisualIndex] = new Vector2((float)nx, (float)ny);
        }

        _physicalCoordCache[layerIndex] = new PhysicalCoordCacheEntry(layout, clamped, segmentCount, screenAspect, coords);
        _physicalCoordCacheBuildCount++;
        return coords;
    }

    internal static void EncodeBackdropPixels(ReadOnlySpan<Vector3> linear, Span<byte> bgraPixels, float brightness)
    {
        var count = linear.Length;
        if (bgraPixels.Length < count * 4)
        {
            throw new ArgumentException("Destination buffer is too small for BGRA pixel output.", nameof(bgraPixels));
        }

        var alphaScale = 0.30f * (0.45f + (0.55f * brightness));
        var a = (byte)Math.Clamp((int)MathF.Round(alphaScale * 255f), 0, 255);
        var premul = a / 255f;
        for (var i = 0; i < count; i++)
        {
            var c = linear[i];
            var r = Srgb.FromLinearFast(c.X * brightness);
            var g = Srgb.FromLinearFast(c.Y * brightness);
            var b = Srgb.FromLinearFast(c.Z * brightness);
            var offset = i * 4;
            bgraPixels[offset] = (byte)(b * premul);
            bgraPixels[offset + 1] = (byte)(g * premul);
            bgraPixels[offset + 2] = (byte)(r * premul);
            bgraPixels[offset + 3] = a;
        }
    }

    internal static void CopyBackdropPixels(byte[] source, nint destination, int width, int height, int destinationRowBytes)
    {
        var rowBytes = width * 4;
        if (destinationRowBytes == rowBytes)
        {
            Marshal.Copy(source, 0, destination, rowBytes * height);
            return;
        }

        for (var y = 0; y < height; y++)
        {
            Marshal.Copy(source, y * rowBytes, destination + (y * destinationRowBytes), rowBytes);
        }
    }

    private void EnsurePartBuffers(int count)
    {
        if (_partBounds.Length < count)
        {
            _partBounds = new Rect[count];
            _partHasBounds = new bool[count];
        }
    }

    private static ReadOnlySpan<CoreGradientStop> CopyGradientStops(IReadOnlyList<CoreGradientStop>? source, Span<CoreGradientStop> destination)
    {
        if (source is null || source.Count == 0)
        {
            return ReadOnlySpan<CoreGradientStop>.Empty;
        }

        var count = Math.Min(source.Count, destination.Length);
        for (var i = 0; i < count; i++)
        {
            destination[i] = source[i];
        }

        return destination[..count];
    }

    private static bool ContainsId(IReadOnlyList<string> ids, string id)
    {
        for (var i = 0; i < ids.Count; i++)
        {
            if (string.Equals(ids[i], id, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static Rgb ScaleRgb(Rgb color, float brightness) => new(
        (byte)Math.Clamp((int)MathF.Round(color.R * brightness), 0, 255),
        (byte)Math.Clamp((int)MathF.Round(color.G * brightness), 0, 255),
        (byte)Math.Clamp((int)MathF.Round(color.B * brightness), 0, 255));

    private static Vector2[] BuildBackdropCoords()
    {
        var coords = new Vector2[BackdropWidth * BackdropHeight];
        for (var y = 0; y < BackdropHeight; y++)
        {
            var ny = ((y + 0.5f) / BackdropHeight * 1.6f) - 0.3f;
            for (var x = 0; x < BackdropWidth; x++)
            {
                var nx = ((x + 0.5f) / BackdropWidth * 1.6f) - 0.3f;
                coords[(y * BackdropWidth) + x] = new Vector2(nx, ny);
            }
        }

        return coords;
    }

    internal static Rgb ToRgb(Vector3 linear, float brightness) => new(
        Srgb.FromLinearFast(linear.X * brightness),
        Srgb.FromLinearFast(linear.Y * brightness),
        Srgb.FromLinearFast(linear.Z * brightness));

    private readonly record struct PhysicalCoordCacheEntry(
        DevicePhysicalLayout? Layout,
        RoomTransform Transform,
        int SegmentCount,
        double ScreenAspect,
        Vector2[]? Coords);

    private static string FormatDirectionLabel(double deg) => deg switch
    {
        0 => "0° →",
        90 => "90° ↓",
        180 => "180° ←",
        270 => "270° ↑",
        _ => $"{deg:0}°",
    };

    private static double Distance(Point a, Point b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }

    private static Rect BoundsOf(ReadOnlySpan<Point> pts)
    {
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        for (var i = 0; i < pts.Length; i++)
        {
            var p = pts[i];
            if (p.X < minX) minX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.X > maxX) maxX = p.X;
            if (p.Y > maxY) maxY = p.Y;
        }

        return new Rect(minX, minY, Math.Max(0, maxX - minX), Math.Max(0, maxY - minY));
    }
}
