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

    private void OnOverrideFlyoutOpened(object? sender, EventArgs e)
    {
        if (sender is MenuFlyout flyout && flyout.Target?.DataContext is { } targetDataContext)
        {
            foreach (var item in flyout.Items)
            {
                if (item is Control control)
                {
                    control.DataContext = targetDataContext;
                }
            }
        }

        if (TopLevel.GetTopLevel(this) is TrayFlyoutWindow window)
        {
            window.NotifyChildFlyoutOpened();
        }
    }

    private void OnOverrideFlyoutClosed(object? sender, EventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is TrayFlyoutWindow window)
        {
            window.NotifyChildFlyoutClosed();
        }
    }
}
