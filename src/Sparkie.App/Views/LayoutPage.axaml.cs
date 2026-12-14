using System.ComponentModel;
using System.Windows.Input;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Sparkie.App.Controls;
using Sparkie.App.ViewModels;

namespace Sparkie.App.Views;

public partial class LayoutPage : UserControl
{
    private LayoutPageViewModel? _layout;

    public LayoutPage()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_layout is not null)
        {
            _layout.PropertyChanged -= OnLayoutPropertyChanged;
        }

        _layout = DataContext as LayoutPageViewModel;
        if (_layout is not null)
        {
            _layout.PropertyChanged += OnLayoutPropertyChanged;
        }
    }

    /// <summary>
    /// The page's shortcuts: Ctrl+Z undoes and Ctrl+Y (or Ctrl+Shift+Z) redoes a layout change, Enter in a segment-number
    /// box picks those segments, and while placing by lighting Enter takes the guess, Backspace goes back and Esc stops.
    /// Text boxes keep their own Ctrl+Z.
    /// </summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || _layout is not { } layout)
        {
            return;
        }

        if (Shortcut(layout, e) is { } command && command.CanExecute(null))
        {
            command.Execute(null);
            e.Handled = true;
        }
    }

    private static ICommand? Shortcut(LayoutPageViewModel layout, KeyEventArgs e)
    {
        var modifiers = e.KeyModifiers;
        if (modifiers.HasFlag(KeyModifiers.Control) || modifiers.HasFlag(KeyModifiers.Meta))
        {
            return e.Key switch
            {
                Key.Z when modifiers.HasFlag(KeyModifiers.Shift) => layout.RedoCommand,
                Key.Z => layout.UndoCommand,
                Key.Y => layout.RedoCommand,
                _ => null,
            };
        }

        if (modifiers != KeyModifiers.None)
        {
            return null;
        }

        if (e.Key == Key.Enter && e.Source is TextBox box && box.Classes.Contains("segmentRange"))
        {
            return layout.SelectRangeCommand;
        }

        return !layout.IsPlacing ? null : e.Key switch
        {
            Key.Enter => layout.AcceptPlacementGuessCommand,
            Key.Back => layout.PlacementBackCommand,
            Key.Escape => layout.FinishPlacingCommand,
            _ => null,
        };
    }

    private void OnLayoutPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LayoutPageViewModel.IsPlacing) && _layout is { IsPlacing: true })
        {
            // Placing is driven from the arrange canvas, and its keys (Enter, Backspace, Esc) reach the page through it.
            Dispatcher.UIThread.Post(() => this.GetVisualDescendants()
                .OfType<DeviceShapeView>()
                .FirstOrDefault(view => view.Name == "ArrangeView")?
                .Focus());
        }
    }
}
