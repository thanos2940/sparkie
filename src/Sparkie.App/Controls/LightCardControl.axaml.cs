using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;

namespace Sparkie.App.Controls;

public partial class LightCardControl : UserControl
{
    public static readonly StyledProperty<bool> ShowSettingsButtonProperty =
        AvaloniaProperty.Register<LightCardControl, bool>(nameof(ShowSettingsButton));

    public static readonly StyledProperty<ICommand?> OpenSettingsCommandProperty =
        AvaloniaProperty.Register<LightCardControl, ICommand?>(nameof(OpenSettingsCommand));

    public static readonly StyledProperty<bool> ShowDetailsProperty =
        AvaloniaProperty.Register<LightCardControl, bool>(nameof(ShowDetails));

    public static readonly StyledProperty<string?> CardToolTipProperty =
        AvaloniaProperty.Register<LightCardControl, string?>(
            nameof(CardToolTip),
            "Click to use or skip this light while syncing");

    public LightCardControl()
    {
        InitializeComponent();
        UpdateHeaderColumns();
    }

    public bool ShowSettingsButton
    {
        get => GetValue(ShowSettingsButtonProperty);
        set => SetValue(ShowSettingsButtonProperty, value);
    }

    public ICommand? OpenSettingsCommand
    {
        get => GetValue(OpenSettingsCommandProperty);
        set => SetValue(OpenSettingsCommandProperty, value);
    }

    public bool ShowDetails
    {
        get => GetValue(ShowDetailsProperty);
        set => SetValue(ShowDetailsProperty, value);
    }

    public string? CardToolTip
    {
        get => GetValue(CardToolTipProperty);
        set => SetValue(CardToolTipProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ShowSettingsButtonProperty)
        {
            UpdateHeaderColumns();
        }
    }

    private void UpdateHeaderColumns()
    {
        if (HeaderGrid is null)
        {
            return;
        }

        HeaderGrid.ColumnDefinitions = ColumnDefinitions.Parse(
            ShowSettingsButton ? "Auto,*,Auto,Auto,38" : "Auto,*,Auto,Auto");
    }
}
