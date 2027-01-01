using System.ComponentModel;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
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

    private void OnLiveLinkToggleClick(object? sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton toggle && _layout is { } layout && toggle.IsChecked != layout.IsLiveLinkZones)
        {
            toggle.SetCurrentValue(ToggleButton.IsCheckedProperty, layout.IsLiveLinkZones);
        }
    }

    /// <summary>
    /// The page's shortcuts: Ctrl+Z undoes and Ctrl+Y (or Ctrl+Shift+Z) redoes a layout change, Enter in a segment-number
    /// box picks those segments, and while placing by lighting Enter takes the guess, S skips, Backspace goes back and Esc stops.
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

        if (modifiers == KeyModifiers.None && e.Key == Key.Escape && layout.NeedsSyncZonesConfirm)
        {
            return layout.CancelSyncZonesCommand;
        }

        if (layout.IsRoomPlacementMode && !IsTextInputSource(e.Source) && modifiers is KeyModifiers.None or KeyModifiers.Shift)
        {
            var roomCommand = e.Key switch
            {
                Key.OemPlus or Key.Add => layout.IncreaseRoomScaleCommand,
                Key.OemMinus or Key.Subtract => layout.DecreaseRoomScaleCommand,
                Key.OemOpenBrackets => modifiers.HasFlag(KeyModifiers.Shift)
                    ? layout.RotateRoomCounterClockwiseCoarseCommand
                    : layout.RotateRoomCounterClockwiseCommand,
                Key.OemCloseBrackets => modifiers.HasFlag(KeyModifiers.Shift)
                    ? layout.RotateRoomClockwiseCoarseCommand
                    : layout.RotateRoomClockwiseCommand,
                _ => null,
            };
            if (roomCommand is not null)
            {
                return roomCommand;
            }
        }

        if (modifiers != KeyModifiers.None)
        {
            return null;
        }

        if (e.Key == Key.Enter && e.Source is TextBox box && box.Classes.Contains("segmentRange"))
        {
            return layout.SelectRangeCommand;
        }

        if (layout.IsDrawingPath)
        {
            return e.Key switch
            {
                Key.Enter => layout.FinishPathCommand,
                Key.Back => layout.RemovePathPointCommand,
                Key.Escape => layout.CancelPathCommand,
                _ => null,
            };
        }

        return !layout.IsPlacing ? null : e.Key switch
        {
            Key.Enter => layout.AcceptPlacementGuessCommand,
            Key.S when !IsTextInputSource(e.Source) => layout.SkipPlacementCommand,
            Key.Back => layout.PlacementBackCommand,
            Key.Escape => layout.FinishPlacingCommand,
            _ => null,
        };
    }

    private static bool IsTextInputSource(object? source)
    {
        for (var visual = source as Visual; visual is not null; visual = visual.GetVisualParent())
        {
            if (visual is TextBox or NumericUpDown)
            {
                return true;
            }
        }

        return false;
    }

    private void OnLayoutPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LayoutPageViewModel.IsPickingPoints) && _layout is { IsPickingPoints: true })
        {
            // Placing and drawing a line are driven from the arrange canvas, and their keys (Enter, Backspace, Esc)
            // reach the page through it.
            Dispatcher.UIThread.Post(() => this.GetVisualDescendants()
                .OfType<DeviceShapeView>()
                .FirstOrDefault(view => view.Name == "ArrangeView")?
                .Focus());
        }
    }
}
