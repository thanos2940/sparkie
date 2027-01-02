using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Sparkie.App.Controls;

/// <summary>
/// Attached helper that resets a <see cref="Slider"/> to its configured <see cref="DefaultValueProperty"/>
/// when double-clicked (double-tapped) or when the Delete key is pressed while focused, and optionally
/// composes a consistent reset hint onto <see cref="ToolTip.TipProperty"/> via <see cref="TipProperty"/>.
/// </summary>
public static class SliderReset
{
    public const string ResetHintSuffix = "(Double-click or press Delete to reset)";

    public static readonly AttachedProperty<double?> DefaultValueProperty =
        AvaloniaProperty.RegisterAttached<Slider, double?>("DefaultValue", typeof(SliderReset));

    /// <summary>
    /// Base tooltip text for a resettable slider. When set, <see cref="SliderReset"/> owns
    /// <see cref="ToolTip.TipProperty"/> and appends a consistent reset hint without clobbering
    /// dynamic <see cref="TipProperty"/> bindings.
    /// </summary>
    public static readonly AttachedProperty<string?> TipProperty =
        AvaloniaProperty.RegisterAttached<Slider, string?>("Tip", typeof(SliderReset));

    static SliderReset()
    {
        DefaultValueProperty.Changed.AddClassHandler<Slider>(OnDefaultValueChanged);
        TipProperty.Changed.AddClassHandler<Slider>(OnTipChanged);
    }

    public static double? GetDefaultValue(Slider element) => element.GetValue(DefaultValueProperty);

    public static void SetDefaultValue(Slider element, double? value) => element.SetValue(DefaultValueProperty, value);

    public static string? GetTip(Slider element) => element.GetValue(TipProperty);

    public static void SetTip(Slider element, string? value) => element.SetValue(TipProperty, value);

    private static void OnDefaultValueChanged(Slider slider, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.OldValue is double && e.NewValue is not double)
        {
            slider.RemoveHandler(InputElement.DoubleTappedEvent, OnSliderDoubleTapped);
            slider.RemoveHandler(InputElement.PointerPressedEvent, OnSliderPointerPressed);
            slider.RemoveHandler(InputElement.KeyDownEvent, OnSliderKeyDown);
        }
        else if (e.OldValue is not double && e.NewValue is double)
        {
            slider.AddHandler(InputElement.DoubleTappedEvent, OnSliderDoubleTapped, RoutingStrategies.Bubble, handledEventsToo: true);
            slider.AddHandler(InputElement.PointerPressedEvent, OnSliderPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
            slider.AddHandler(InputElement.KeyDownEvent, OnSliderKeyDown, RoutingStrategies.Tunnel, handledEventsToo: false);
        }

        UpdateComposedToolTip(slider);
    }

    private static void OnTipChanged(Slider slider, AvaloniaPropertyChangedEventArgs e) =>
        UpdateComposedToolTip(slider);

    private static void UpdateComposedToolTip(Slider slider)
    {
        if (!slider.IsSet(TipProperty))
        {
            return;
        }

        var tip = GetTip(slider)?.Trim();
        var hasDefault = GetDefaultValue(slider) is double d && double.IsFinite(d);

        if (string.IsNullOrEmpty(tip))
        {
            ToolTip.SetTip(slider, hasDefault ? "Double-click or press Delete to reset" : null);
            return;
        }

        if (!hasDefault)
        {
            ToolTip.SetTip(slider, tip);
            return;
        }

        var normalized = tip.EndsWith('.') ? tip[..^1] : tip;
        ToolTip.SetTip(slider, $"{normalized} {ResetHintSuffix}");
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

    private static void OnSliderKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not Slider slider || !slider.IsEnabled)
        {
            return;
        }

        if (e.Key != Key.Delete || e.KeyModifiers != KeyModifiers.None)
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
