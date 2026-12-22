using Avalonia;
using Avalonia.Controls;

namespace Sparkie.App.Controls;

/// <summary>
/// A two-child responsive panel that arranges its children side-by-side when the available width is at least
/// <see cref="MinSideBySideWidth"/>, and stacks them vertically on narrower viewports.
/// </summary>
public sealed class ResponsiveSplitPanel : Panel
{
    public static readonly StyledProperty<double> MinSideBySideWidthProperty =
        AvaloniaProperty.Register<ResponsiveSplitPanel, double>(nameof(MinSideBySideWidth), 920);

    public static readonly StyledProperty<double> PrimaryFractionProperty =
        AvaloniaProperty.Register<ResponsiveSplitPanel, double>(nameof(PrimaryFraction), 0.54);

    public static readonly StyledProperty<double> SpacingProperty =
        AvaloniaProperty.Register<ResponsiveSplitPanel, double>(nameof(Spacing), 14);

    static ResponsiveSplitPanel()
    {
        AffectsMeasure<ResponsiveSplitPanel>(MinSideBySideWidthProperty, PrimaryFractionProperty, SpacingProperty);
        AffectsArrange<ResponsiveSplitPanel>(MinSideBySideWidthProperty, PrimaryFractionProperty, SpacingProperty);
    }

    public double MinSideBySideWidth
    {
        get => GetValue(MinSideBySideWidthProperty);
        set => SetValue(MinSideBySideWidthProperty, value);
    }

    public double PrimaryFraction
    {
        get => GetValue(PrimaryFractionProperty);
        set => SetValue(PrimaryFractionProperty, value);
    }

    public double Spacing
    {
        get => GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }

    private bool IsSideBySide(double width) =>
        double.IsFinite(width) && width >= MinSideBySideWidth && Children.Count >= 2;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children.Count == 0)
        {
            return default;
        }

        if (Children.Count == 1)
        {
            Children[0].Measure(availableSize);
            return Children[0].DesiredSize;
        }

        var spacing = Math.Max(0, Spacing);
        var primary = Children[0];
        var secondary = Children[1];

        if (IsSideBySide(availableSize.Width))
        {
            var fraction = Math.Clamp(PrimaryFraction, 0.2, 0.8);
            var usableWidth = Math.Max(0, availableSize.Width - spacing);
            var primaryWidth = usableWidth * fraction;
            var secondaryWidth = Math.Max(0, usableWidth - primaryWidth);

            secondary.Measure(new Size(secondaryWidth, availableSize.Height));
            var targetHeight = Math.Max(secondary.DesiredSize.Height, primary.MinHeight);
            primary.Measure(new Size(primaryWidth, Math.Min(availableSize.Height, Math.Max(targetHeight, primary.MinHeight))));

            var height = Math.Max(primary.DesiredSize.Height, secondary.DesiredSize.Height);
            return new Size(availableSize.Width, height);
        }

        primary.Measure(new Size(availableSize.Width, availableSize.Height));
        var remainingHeight = double.IsFinite(availableSize.Height)
            ? Math.Max(0, availableSize.Height - primary.DesiredSize.Height - spacing)
            : double.PositiveInfinity;
        secondary.Measure(new Size(availableSize.Width, remainingHeight));

        var stackedWidth = double.IsFinite(availableSize.Width)
            ? availableSize.Width
            : Math.Max(primary.DesiredSize.Width, secondary.DesiredSize.Width);
        return new Size(stackedWidth, primary.DesiredSize.Height + spacing + secondary.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children.Count == 0)
        {
            return finalSize;
        }

        if (Children.Count == 1)
        {
            Children[0].Arrange(new Rect(finalSize));
            return finalSize;
        }

        var spacing = Math.Max(0, Spacing);
        var primary = Children[0];
        var secondary = Children[1];

        if (IsSideBySide(finalSize.Width))
        {
            var fraction = Math.Clamp(PrimaryFraction, 0.2, 0.8);
            var usableWidth = Math.Max(0, finalSize.Width - spacing);
            var primaryWidth = usableWidth * fraction;
            var secondaryWidth = Math.Max(0, usableWidth - primaryWidth);

            primary.Arrange(new Rect(0, 0, primaryWidth, finalSize.Height));
            secondary.Arrange(new Rect(primaryWidth + spacing, 0, secondaryWidth, finalSize.Height));
            return finalSize;
        }

        var primaryHeight = primary.DesiredSize.Height;
        var secondaryHeight = Math.Max(0, finalSize.Height - primaryHeight - spacing);
        primary.Arrange(new Rect(0, 0, finalSize.Width, primaryHeight));
        secondary.Arrange(new Rect(0, primaryHeight + spacing, finalSize.Width, secondaryHeight));
        return finalSize;
    }
}
