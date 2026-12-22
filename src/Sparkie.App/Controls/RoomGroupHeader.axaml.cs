using Avalonia;
using Avalonia.Controls;

namespace Sparkie.App.Controls;

/// <summary>Shared room group header displaying the room name, light count, and batch enable toggle.</summary>
public partial class RoomGroupHeader : UserControl
{
    public static readonly StyledProperty<string?> CountTextProperty =
        AvaloniaProperty.Register<RoomGroupHeader, string?>(nameof(CountText));

    public RoomGroupHeader()
    {
        InitializeComponent();
    }

    public string? CountText
    {
        get => GetValue(CountTextProperty);
        set => SetValue(CountTextProperty, value);
    }
}
