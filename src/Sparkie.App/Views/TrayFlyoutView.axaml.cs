using Avalonia;
using Avalonia.Controls;

namespace Sparkie.App.Views;

public partial class TrayFlyoutView : UserControl
{
    public TrayFlyoutView()
    {
        InitializeComponent();
        BodyScrollViewer.PropertyChanged += OnBodyScrollViewerPropertyChanged;
        UpdateScrollSeparators();
    }

    private void OnBodyScrollViewerPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == ScrollViewer.ExtentProperty || e.Property == ScrollViewer.ViewportProperty)
        {
            UpdateScrollSeparators();
        }
    }

    private void UpdateScrollSeparators()
    {
        var isScrollable = BodyScrollViewer.Extent.Height > BodyScrollViewer.Viewport.Height + 0.5;
        HeaderBorder.Classes.Set("scrollable", isScrollable);
        FooterBorder.Classes.Set("scrollable", isScrollable);
    }
}
