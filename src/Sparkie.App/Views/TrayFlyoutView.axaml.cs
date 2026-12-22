using Avalonia.Controls;

namespace Sparkie.App.Views;

public partial class TrayFlyoutView : UserControl
{
    public TrayFlyoutView()
    {
        InitializeComponent();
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
