using Avalonia;
using Avalonia.Controls;
using Sparkie.App.ViewModels;

namespace Sparkie.App.Controls;

/// <summary>Shared lights section (heading, zero-light onboarding card, and per-light toggle cards with gear shortcuts).</summary>
public partial class LightCardList : UserControl
{
    public static readonly StyledProperty<MainViewModel?> MainProperty =
        AvaloniaProperty.Register<LightCardList, MainViewModel?>(nameof(Main));

    public static readonly StyledProperty<bool> ShowDetailsProperty =
        AvaloniaProperty.Register<LightCardList, bool>(nameof(ShowDetails));

    public LightCardList()
    {
        InitializeComponent();
    }

    public MainViewModel? Main
    {
        get => GetValue(MainProperty);
        set => SetValue(MainProperty, value);
    }

    public bool ShowDetails
    {
        get => GetValue(ShowDetailsProperty);
        set => SetValue(ShowDetailsProperty, value);
    }
}
