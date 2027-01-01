using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Sparkie.Core.Color;

namespace Sparkie.App.Controls;

/// <summary>
/// Compact colour swatch button that opens an anchored flyout with Hue, Saturation, and Hex controls.
/// Stores Hue and Saturation internally so hue is preserved when dragging saturation to 0%.
/// </summary>
public partial class ColorSwatchPicker : UserControl
{
    public static readonly StyledProperty<Rgb> SelectedColorProperty =
        AvaloniaProperty.Register<ColorSwatchPicker, Rgb>(
            nameof(SelectedColor),
            defaultValue: new Rgb(255, 168, 92),
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly DirectProperty<ColorSwatchPicker, IBrush> SwatchBrushProperty =
        AvaloniaProperty.RegisterDirect<ColorSwatchPicker, IBrush>(
            nameof(SwatchBrush),
            o => o.SwatchBrush);

    public static readonly DirectProperty<ColorSwatchPicker, double> HueProperty =
        AvaloniaProperty.RegisterDirect<ColorSwatchPicker, double>(
            nameof(Hue),
            o => o.Hue,
            (o, v) => o.Hue = v);

    public static readonly DirectProperty<ColorSwatchPicker, double> SaturationProperty =
        AvaloniaProperty.RegisterDirect<ColorSwatchPicker, double>(
            nameof(Saturation),
            o => o.Saturation,
            (o, v) => o.Saturation = v);

    public static readonly DirectProperty<ColorSwatchPicker, string> HexInputProperty =
        AvaloniaProperty.RegisterDirect<ColorSwatchPicker, string>(
            nameof(HexInput),
            o => o.HexInput,
            (o, v) => o.HexInput = v);

    public static readonly DirectProperty<ColorSwatchPicker, bool> IsHexInvalidProperty =
        AvaloniaProperty.RegisterDirect<ColorSwatchPicker, bool>(
            nameof(IsHexInvalid),
            o => o.IsHexInvalid);

    private IBrush _swatchBrush = Brushes.Transparent;
    private double _hue = 28;
    private double _saturation = 64;
    private string _hexInput = "#FFA85C";
    private bool _isHexInvalid;
    private bool _syncing;

    static ColorSwatchPicker()
    {
        SelectedColorProperty.Changed.AddClassHandler<ColorSwatchPicker>((picker, e) =>
            picker.OnSelectedColorChanged(e.GetNewValue<Rgb>()));
    }

    public ColorSwatchPicker()
    {
        InitializeComponent();
        SyncFromColor(SelectedColor, preserveHueIfAchromatic: false);
    }

    public event EventHandler<Rgb>? ColorPicked;

    public Rgb SelectedColor
    {
        get => GetValue(SelectedColorProperty);
        set => SetValue(SelectedColorProperty, value);
    }

    public IBrush SwatchBrush
    {
        get => _swatchBrush;
        private set => SetAndRaise(SwatchBrushProperty, ref _swatchBrush, value);
    }

    public double Hue
    {
        get => _hue;
        set
        {
            var clamped = double.IsFinite(value) ? Math.Clamp(Math.Round(value, 1), 0, 360) : _hue;
            if (SetAndRaise(HueProperty, ref _hue, clamped) && !_syncing)
            {
                CommitFromHsv();
            }
        }
    }

    public double Saturation
    {
        get => _saturation;
        set
        {
            var clamped = double.IsFinite(value) ? Math.Clamp(Math.Round(value, 1), 0, 100) : _saturation;
            if (SetAndRaise(SaturationProperty, ref _saturation, clamped) && !_syncing)
            {
                CommitFromHsv();
            }
        }
    }

    public string HexInput
    {
        get => _hexInput;
        set
        {
            var next = value ?? string.Empty;
            if (SetAndRaise(HexInputProperty, ref _hexInput, next) && !_syncing)
            {
                if (Rgb.TryParseHex(next, out var parsed))
                {
                    IsHexInvalid = false;
                    ApplyParsedHex(parsed);
                }
                else
                {
                    IsHexInvalid = true;
                }
            }
        }
    }

    public bool IsHexInvalid
    {
        get => _isHexInvalid;
        private set => SetAndRaise(IsHexInvalidProperty, ref _isHexInvalid, value);
    }

    private void OnSelectedColorChanged(Rgb next)
    {
        if (_syncing)
        {
            return;
        }

        SyncFromColor(next, preserveHueIfAchromatic: true);
    }

    private void CommitFromHsv()
    {
        var next = Rgb.FromHsv(_hue / 360.0, _saturation / 100.0, 1.0);
        _syncing = true;
        try
        {
            SwatchBrush = new ImmutableSolidColorBrush(Color.FromRgb(next.R, next.G, next.B));
            SetAndRaise(HexInputProperty, ref _hexInput, next.ToHex());
            IsHexInvalid = false;
            SetCurrentValue(SelectedColorProperty, next);
        }
        finally
        {
            _syncing = false;
        }

        ColorPicked?.Invoke(this, next);
    }

    private void ApplyParsedHex(Rgb parsed)
    {
        _syncing = true;
        try
        {
            var (h, s) = ToHueSaturation(parsed);
            if (s > 0.5)
            {
                SetAndRaise(HueProperty, ref _hue, Math.Round(h, 1));
            }

            SetAndRaise(SaturationProperty, ref _saturation, Math.Round(s, 1));
            SwatchBrush = new ImmutableSolidColorBrush(Color.FromRgb(parsed.R, parsed.G, parsed.B));
            SetCurrentValue(SelectedColorProperty, parsed);
        }
        finally
        {
            _syncing = false;
        }

        ColorPicked?.Invoke(this, parsed);
    }

    private void SyncFromColor(Rgb color, bool preserveHueIfAchromatic)
    {
        _syncing = true;
        try
        {
            var (h, s) = ToHueSaturation(color);
            if (!preserveHueIfAchromatic || s > 0.5)
            {
                SetAndRaise(HueProperty, ref _hue, Math.Round(h, 1));
            }

            SetAndRaise(SaturationProperty, ref _saturation, Math.Round(s, 1));
            SetAndRaise(HexInputProperty, ref _hexInput, color.ToHex());
            IsHexInvalid = false;
            SwatchBrush = new ImmutableSolidColorBrush(Color.FromRgb(color.R, color.G, color.B));
        }
        finally
        {
            _syncing = false;
        }
    }

    private void OnHexLostFocus(object? sender, RoutedEventArgs e) => CommitOrRevertHex();

    private void OnHexKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitOrRevertHex();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            SyncFromColor(SelectedColor, preserveHueIfAchromatic: true);
            SwatchButton.Flyout?.Hide();
            e.Handled = true;
        }
    }

    private void CommitOrRevertHex()
    {
        if (Rgb.TryParseHex(_hexInput, out var parsed))
        {
            _syncing = true;
            try
            {
                SetAndRaise(HexInputProperty, ref _hexInput, parsed.ToHex());
                IsHexInvalid = false;
            }
            finally
            {
                _syncing = false;
            }
        }
        else
        {
            SyncFromColor(SelectedColor, preserveHueIfAchromatic: true);
        }
    }

    private static (double HueDegrees, double SaturationPercent) ToHueSaturation(Rgb color)
    {
        var r = color.R / 255.0;
        var g = color.G / 255.0;
        var b = color.B / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var delta = max - min;
        if (delta < 1e-6)
        {
            return (0, 0);
        }

        double hue;
        if (max == r)
        {
            hue = ((g - b) / delta) % 6.0;
        }
        else if (max == g)
        {
            hue = ((b - r) / delta) + 2.0;
        }
        else
        {
            hue = ((r - g) / delta) + 4.0;
        }

        hue *= 60.0;
        if (hue < 0)
        {
            hue += 360.0;
        }

        var sat = max > 0 ? (delta / max) * 100.0 : 0.0;
        return (hue, sat);
    }
}
