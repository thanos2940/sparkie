using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Sparkie.App.ViewModels;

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
        AddHandler(KeyDownEvent, OnBarKeyDown, RoutingStrategies.Bubble);
    }

    private void OnBarKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter
            && e.Source is TextBox box
            && box.Classes.Contains("segmentRange")
            && DataContext is ISegmentSelectionHost host
            && host.SelectRangeCommand.CanExecute(null))
        {
            host.SelectRangeCommand.Execute(null);
            e.Handled = true;
        }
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
