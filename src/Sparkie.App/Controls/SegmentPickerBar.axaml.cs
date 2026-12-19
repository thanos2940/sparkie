using Avalonia;
using Avalonia.Controls;

namespace Sparkie.App.Controls;

public partial class SegmentPickerBar : UserControl
{
    public static readonly StyledProperty<bool> ShowUnplacedButtonProperty =
        AvaloniaProperty.Register<SegmentPickerBar, bool>(nameof(ShowUnplacedButton));

    public SegmentPickerBar()
    {
        InitializeComponent();
    }

    public bool ShowUnplacedButton
    {
        get => GetValue(ShowUnplacedButtonProperty);
        set => SetValue(ShowUnplacedButtonProperty, value);
    }
}
