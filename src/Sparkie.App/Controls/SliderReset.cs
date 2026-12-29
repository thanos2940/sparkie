using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Sparkie.App.Controls;

/// <summary>
/// Attached helper that resets a <see cref="Slider"/> to its configured <see cref="DefaultValueProperty"/>
/// when double-clicked (double-tapped) and automatically appends a concise reset hint to <see cref="ToolTip.TipProperty"/>.
/// </summary>
public static class SliderReset
{
    public const string DefaultResetHint = "Double-click to reset";

    public static readonly AttachedProperty<double?> DefaultValueProperty =
        AvaloniaProperty.RegisterAttached<Slider, double?>("DefaultValue", typeof(SliderReset));

    private static readonly ConditionalWeakTable<Slider, TooltipState> TooltipStates = new();

    static SliderReset()
    {
        DefaultValueProperty.Changed.AddClassHandler<Slider>(OnDefaultValueChanged);
        ToolTip.TipProperty.Changed.AddClassHandler<Slider>(OnToolTipChanged);
    }

    public static double? GetDefaultValue(Slider element) => element.GetValue(DefaultValueProperty);

    public static void SetDefaultValue(Slider element, double? value) => element.SetValue(DefaultValueProperty, value);

    /// <summary>
    /// Composes a tooltip string that includes the double-click reset hint without duplicating it.
    /// </summary>
    public static string ComposeToolTip(string? baseTip)
    {
        if (string.IsNullOrWhiteSpace(baseTip))
        {
            return DefaultResetHint;
        }

        var trimmed = baseTip.Trim();
        if (trimmed.Contains("double-click to reset", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        var lastChar = trimmed[^1];
        return lastChar is '.' or '!' or '?'
            ? $"{trimmed} {DefaultResetHint}."
            : $"{trimmed} (double-click to reset)";
    }

    private static bool HasFiniteDefault(object? value) => value is double d && double.IsFinite(d);

    private static void OnDefaultValueChanged(Slider slider, AvaloniaPropertyChangedEventArgs e)
    {
        var wasActive = HasFiniteDefault(e.OldValue);
        var isActive = HasFiniteDefault(e.NewValue);

        if (wasActive && !isActive)
        {
            slider.RemoveHandler(InputElement.DoubleTappedEvent, OnSliderDoubleTapped);
            slider.RemoveHandler(InputElement.PointerPressedEvent, OnSliderPointerPressed);
            RestoreToolTip(slider);
        }
        else if (!wasActive && isActive)
        {
            slider.AddHandler(InputElement.DoubleTappedEvent, OnSliderDoubleTapped, RoutingStrategies.Bubble, handledEventsToo: true);
            slider.AddHandler(InputElement.PointerPressedEvent, OnSliderPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
            ApplyToolTipHint(slider, fromToolTipChange: false, incomingTip: ToolTip.GetTip(slider));
        }
    }

    private static void OnToolTipChanged(Slider slider, AvaloniaPropertyChangedEventArgs e)
    {
        if (!HasFiniteDefault(GetDefaultValue(slider)))
        {
            return;
        }

        if (TooltipStates.TryGetValue(slider, out var state) && state.IsUpdating)
        {
            return;
        }

        ApplyToolTipHint(slider, fromToolTipChange: true, incomingTip: e.NewValue);
    }

    private static void ApplyToolTipHint(Slider slider, bool fromToolTipChange, object? incomingTip)
    {
        if (incomingTip is not null and not string)
        {
            return;
        }

        var state = TooltipStates.GetOrCreateValue(slider);
        var rawTip = incomingTip as string;

        if (fromToolTipChange && state.AppliedTip is not null && string.Equals(rawTip, state.AppliedTip, StringComparison.Ordinal))
        {
            return;
        }

        if (fromToolTipChange || slider.IsSet(ToolTip.TipProperty))
        {
            state.HadBaseValue = true;
        }

        state.BaseTip = rawTip;

        var composed = ComposeToolTip(rawTip);
        if (string.Equals(rawTip, composed, StringComparison.Ordinal))
        {
            state.AppliedTip = null;
            return;
        }

        state.AppliedTip = composed;
        state.IsUpdating = true;
        try
        {
            slider.SetCurrentValue(ToolTip.TipProperty, composed);
        }
        finally
        {
            state.IsUpdating = false;
        }
    }

    private static void RestoreToolTip(Slider slider)
    {
        if (!TooltipStates.TryGetValue(slider, out var state))
        {
            return;
        }

        TooltipStates.Remove(slider);

        if (state.AppliedTip is null)
        {
            return;
        }

        if (ToolTip.GetTip(slider) is not string currentTip
            || !string.Equals(currentTip, state.AppliedTip, StringComparison.Ordinal))
        {
            return;
        }

        state.IsUpdating = true;
        try
        {
            if (state.HadBaseValue)
            {
                slider.SetCurrentValue(ToolTip.TipProperty, state.BaseTip);
            }
            else
            {
                slider.ClearValue(ToolTip.TipProperty);
            }
        }
        finally
        {
            state.IsUpdating = false;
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

    private sealed class TooltipState
    {
        public bool IsUpdating;
        public bool HadBaseValue;
        public string? BaseTip;
        public string? AppliedTip;
    }
}
