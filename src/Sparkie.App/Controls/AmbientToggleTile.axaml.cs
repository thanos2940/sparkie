using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;

namespace Sparkie.App.Controls;

/// <summary>Shared Ambient control tile with a title, caption subtitle, and right-aligned bare toggle switch.</summary>
public partial class AmbientToggleTile : UserControl
{
    public static readonly StyledProperty<string?> TitleProperty =
        AvaloniaProperty.Register<AmbientToggleTile, string?>(nameof(Title));

    public static readonly StyledProperty<string?> SubtitleProperty =
        AvaloniaProperty.Register<AmbientToggleTile, string?>(nameof(Subtitle));

    public static readonly StyledProperty<bool> IsCheckedProperty =
        AvaloniaProperty.Register<AmbientToggleTile, bool>(nameof(IsChecked), defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<string?> ToggleNameProperty =
        AvaloniaProperty.Register<AmbientToggleTile, string?>(nameof(ToggleName));

    public static readonly StyledProperty<string?> ToggleAutomationNameProperty =
        AvaloniaProperty.Register<AmbientToggleTile, string?>(nameof(ToggleAutomationName));

    public static readonly StyledProperty<string?> ToggleToolTipProperty =
        AvaloniaProperty.Register<AmbientToggleTile, string?>(nameof(ToggleToolTip));

    public AmbientToggleTile()
    {
        InitializeComponent();
        UpdateToggleName();
    }

    public string? Title
    {
        get => GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string? Subtitle
    {
        get => GetValue(SubtitleProperty);
        set => SetValue(SubtitleProperty, value);
    }

    public bool IsChecked
    {
        get => GetValue(IsCheckedProperty);
        set => SetValue(IsCheckedProperty, value);
    }

    public string? ToggleName
    {
        get => GetValue(ToggleNameProperty);
        set => SetValue(ToggleNameProperty, value);
    }

    public string? ToggleAutomationName
    {
        get => GetValue(ToggleAutomationNameProperty);
        set => SetValue(ToggleAutomationNameProperty, value);
    }

    public string? ToggleToolTip
    {
        get => GetValue(ToggleToolTipProperty);
        set => SetValue(ToggleToolTipProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ToggleNameProperty)
        {
            UpdateToggleName();
        }
    }

    private void UpdateToggleName()
    {
        if (Toggle is not null && !string.IsNullOrEmpty(ToggleName))
        {
            Toggle.Name = ToggleName;
        }
    }
}
