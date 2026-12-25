using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Sparkie.App.Controls;

/// <summary>
/// Attached helper that resets a <see cref="Slider"/> to its configured <see cref="DefaultValueProperty"/>
/// when double-clicked (double-tapped).
/// </summary>
public static class SliderReset
{
    public static readonly AttachedProperty<double?> DefaultValueProperty =
        AvaloniaProperty.RegisterAttached<Slider, double?>("DefaultValue", typeof(SliderReset));

    static SliderReset()
    {
        DefaultValueProperty.Changed.AddClassHandler<Slider>(OnDefaultValueChanged);
    }

    public static double? GetDefaultValue(Slider element) => element.GetValue(DefaultValueProperty);

    public static void SetDefaultValue(Slider element, double? value) => element.SetValue(DefaultValueProperty, value);

    private static void OnDefaultValueChanged(Slider slider, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.OldValue is double && e.NewValue is not double)
        {
            slider.RemoveHandler(InputElement.DoubleTappedEvent, OnSliderDoubleTapped);
            slider.RemoveHandler(InputElement.PointerPressedEvent, OnSliderPointerPressed);
        }
        else if (e.OldValue is not double && e.NewValue is double)
        {
            slider.AddHandler(InputElement.DoubleTappedEvent, OnSliderDoubleTapped, RoutingStrategies.Bubble, handledEventsToo: true);
            slider.AddHandler(InputElement.PointerPressedEvent, OnSliderPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        }
    }

    private static void OnSliderPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Slider slider || !slider.IsEnabled)
        {
            return;
        }

        if (e.ClickCount != 2 || !e.GetCurrentPoint(slider).Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (TryReset(slider))
        {
            e.Handled = true;
        }
    }

    private static void OnSliderDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not Slider slider || !slider.IsEnabled)
        {
            return;
        }

        if (TryReset(slider))
        {
            e.Handled = true;
        }
    }

    private static bool TryReset(Slider slider)
    {
        if (GetDefaultValue(slider) is not double defaultValue || !double.IsFinite(defaultValue))
        {
            return false;
        }

        var clamped = Math.Clamp(defaultValue, slider.Minimum, slider.Maximum);
        slider.SetCurrentValue(RangeBase.ValueProperty, clamped);
        return true;
    }
}
