using Avalonia;
using Avalonia.Controls.Primitives;

namespace Sparkie.App.Controls;

/// <summary>A <see cref="UniformGrid"/> that adapts its column count to the available width.</summary>
public sealed class ResponsiveUniformGrid : UniformGrid
{
    public static readonly StyledProperty<double> MinColumnWidthProperty =
        AvaloniaProperty.Register<ResponsiveUniformGrid, double>(nameof(MinColumnWidth), 190);

    public static readonly StyledProperty<int> MaxColumnsProperty =
        AvaloniaProperty.Register<ResponsiveUniformGrid, int>(nameof(MaxColumns), 5);

    static ResponsiveUniformGrid()
    {
        AffectsMeasure<ResponsiveUniformGrid>(MinColumnWidthProperty, MaxColumnsProperty);
    }

    public double MinColumnWidth
    {
        get => GetValue(MinColumnWidthProperty);
        set => SetValue(MinColumnWidthProperty, value);
    }

    public int MaxColumns
    {
        get => GetValue(MaxColumnsProperty);
        set => SetValue(MaxColumnsProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var maxColumns = Math.Max(1, MaxColumns);
        var minWidth = Math.Max(1, MinColumnWidth);
        var spacing = Math.Max(0, ColumnSpacing);

        var cols = double.IsFinite(availableSize.Width) && availableSize.Width > 0
            ? Math.Clamp((int)Math.Floor((availableSize.Width + spacing) / (minWidth + spacing)), 1, maxColumns)
            : maxColumns;

        if (Columns != cols)
        {
            SetCurrentValue(ColumnsProperty, cols);
        }

        return base.MeasureOverride(availableSize);
    }
}
