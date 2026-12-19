using Avalonia;
using Avalonia.Controls;

namespace Sparkie.App.Controls;

public partial class SyncModeToggle : UserControl
{
    public static readonly StyledProperty<string> GroupNameProperty =
        AvaloniaProperty.Register<SyncModeToggle, string>(nameof(GroupName), "SyncArea");

    public static readonly StyledProperty<bool> ShowDescriptionsProperty =
        AvaloniaProperty.Register<SyncModeToggle, bool>(nameof(ShowDescriptions), true);

    public SyncModeToggle()
    {
        InitializeComponent();
        UpdateCompactClass();
    }

    public string GroupName
    {
        get => GetValue(GroupNameProperty);
        set => SetValue(GroupNameProperty, value);
    }

    public bool ShowDescriptions
    {
        get => GetValue(ShowDescriptionsProperty);
        set => SetValue(ShowDescriptionsProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ShowDescriptionsProperty)
        {
            UpdateCompactClass();
        }
    }

    private void UpdateCompactClass() => Classes.Set("compact", !ShowDescriptions);
}
