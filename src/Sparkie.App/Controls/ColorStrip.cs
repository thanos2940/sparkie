using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Sparkie.Core.Color;

namespace Sparkie.App.Controls;

/// <summary>The colours a light is currently showing, one block per segment.</summary>
public sealed class ColorStrip : Control
{
    public static readonly StyledProperty<IReadOnlyList<Rgb>?> ColorsProperty =
        AvaloniaProperty.Register<ColorStrip, IReadOnlyList<Rgb>?>(nameof(Colors));

    private static readonly IBrush EmptyBrush = new ImmutableSolidColorBrush(Color.FromRgb(0x2A, 0x2E, 0x37));

    private readonly BrushCache _brushes = new();

    static ColorStrip()
    {
        AffectsRender<ColorStrip>(ColorsProperty);
    }

    public IReadOnlyList<Rgb>? Colors
    {
        get => GetValue(ColorsProperty);
        set => SetValue(ColorsProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        var colors = Colors;
        if (colors is null || colors.Count == 0)
        {
            context.DrawRectangle(EmptyBrush, null, bounds, 4, 4);
            return;
        }

        using (context.PushClip(new RoundedRect(bounds, 4)))
        {
            var gap = colors.Count > 40 ? 0 : 1;
            var width = (bounds.Width - (gap * (colors.Count - 1))) / colors.Count;
            for (var i = 0; i < colors.Count; i++)
            {
                var c = colors[i];
                var rect = new Rect(i * (width + gap), 0, Math.Max(width, 0.5), bounds.Height);
                context.FillRectangle(_brushes.Get(c), rect);
            }
        }
    }
}
