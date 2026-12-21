using Avalonia;
using Avalonia.Controls;

namespace Sparkie.App.Controls;

public partial class SegmentPickerBar : UserControl
{
    public static readonly StyledProperty<bool> ShowUnplacedButtonProperty =
        AvaloniaProperty.Register<SegmentPickerBar, bool>(nameof(ShowUnplacedButton));

    public static readonly StyledProperty<bool> CompactProperty =
        AvaloniaProperty.Register<SegmentPickerBar, bool>(nameof(Compact));

    public SegmentPickerBar()
    {
        InitializeComponent();
        UpdateCompactClass();
    }

    public bool ShowUnplacedButton
    {
        get => GetValue(ShowUnplacedButtonProperty);
        set => SetValue(ShowUnplacedButtonProperty, value);
    }

    public bool Compact
    {
        get => GetValue(CompactProperty);
        set => SetValue(CompactProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == CompactProperty)
        {
            UpdateCompactClass();
        }
    }

    private void UpdateCompactClass() => Classes.Set("compact", Compact);
}
