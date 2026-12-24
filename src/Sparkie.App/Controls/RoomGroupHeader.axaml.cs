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
        SizeChanged += OnHeaderSizeChanged;
    }

    private void OnHeaderSizeChanged(object? sender, SizeChangedEventArgs e) =>
        Classes.Set("narrow", e.NewSize.Width > 0 && e.NewSize.Width < 330);

    public string? CountText
    {
        get => GetValue(CountTextProperty);
        set => SetValue(CountTextProperty, value);
    }
}
