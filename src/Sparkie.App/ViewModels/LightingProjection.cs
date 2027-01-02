using Sparkie.Core.Color;
using Sparkie.Core.Lighting;

namespace Sparkie.App.ViewModels;

/// <summary>One selectable lighting mode entry shared by per-light override menus across cards and tray rows.</summary>
public sealed record LightingModeMenuOption(LightingMode Mode, string Label);

/// <summary>
/// Unified projection of effective lighting state across a set of enabled addressed lights (either All lights or a room),
/// shared between <see cref="AmbientPageViewModel"/> and <see cref="TrayFlyoutViewModel"/>.
/// </summary>
public readonly record struct LightingAggregateState(
    bool IsMixed,
    string MixedLabel,
    bool HasUniformMode,
    LightingMode? UniformMode,
    bool HasUniformBrightness,
    bool AllSameScene,
    bool AllSameSolidColor,
    bool AllSameGradientStops,
    bool AllSameHardwareMetric,
    LightingSettings Representative,
    bool AllSameSegmentPaint = false);

/// <summary>Shared lighting mode catalog and mixed-state aggregation helpers for Ambient and Tray surfaces.</summary>
public static class LightingProjection
{
    /// <summary>
    /// All lighting modes in canonical display order for per-light menus. <see cref="LightingMode.DeviceScene"/> opens
    /// the Ambient page when the light has no scene to play yet.
    /// </summary>
    public static IReadOnlyList<LightingModeMenuOption> ModeMenuOptions { get; } =
    [
        new(LightingMode.ScreenSync, "Screen sync"),
        new(LightingMode.SolidColor, "Solid colour"),
        new(LightingMode.Gradient, "Gradient"),
        new(LightingMode.Scene, "Scene"),
        new(LightingMode.HardwareMetric, "Hardware"),
        new(LightingMode.DeviceScene, "Device scene"),
        new(LightingMode.SegmentPaint, "Paint segments"),
    ];

    /// <summary>
    /// Summarizes the effective lighting state across <paramref name="devices"/>. When <paramref name="filterActive"/> is
    /// true, iterates <paramref name="devices"/> in place skipping disabled, session-powered-off, and unaddressed lights
    /// with zero heap allocations.
    /// </summary>
    public static LightingAggregateState Summarize(
        IReadOnlyList<DeviceViewModel> devices,
        LightingSettings fallbackShared,
        LightingMode? preferredMode = null,
        bool filterActive = false)
    {
        DeviceViewModel? firstDevice = null;
        var activeCount = 0;
        for (var i = 0; i < devices.Count; i++)
        {
            var d = devices[i];
            if (filterActive && (!d.Enabled || d.IsSessionPoweredOff || string.IsNullOrWhiteSpace(d.Address)))
            {
                continue;
            }

            firstDevice ??= d;
            activeCount++;
        }

        if (activeCount == 0 || firstDevice is null)
        {
            return new LightingAggregateState(
                IsMixed: false,
                MixedLabel: string.Empty,
                HasUniformMode: true,
                UniformMode: fallbackShared.Mode,
                HasUniformBrightness: true,
                AllSameScene: fallbackShared.Mode == LightingMode.Scene,
                AllSameSolidColor: fallbackShared.Mode == LightingMode.SolidColor,
                AllSameGradientStops: fallbackShared.Mode == LightingMode.Gradient,
                AllSameHardwareMetric: fallbackShared.Mode == LightingMode.HardwareMetric,
                Representative: fallbackShared,
                AllSameSegmentPaint: fallbackShared.Mode == LightingMode.SegmentPaint);
        }

        var first = firstDevice.EffectiveLighting;
        if (activeCount == 1)
        {
            return new LightingAggregateState(
                IsMixed: false,
                MixedLabel: string.Empty,
                HasUniformMode: true,
                UniformMode: first.Mode,
                HasUniformBrightness: true,
                AllSameScene: first.Mode == LightingMode.Scene,
                AllSameSolidColor: first.Mode == LightingMode.SolidColor,
                AllSameGradientStops: first.Mode == LightingMode.Gradient,
                AllSameHardwareMetric: first.Mode == LightingMode.HardwareMetric,
                Representative: first,
                AllSameSegmentPaint: first.Mode == LightingMode.SegmentPaint);
        }

        var firstSceneId = LightingScenes.Find(first.SceneId).Id;
        var firstHw = first.HardwareMetric;
        var firstPaint = first.SegmentPaint ?? new SegmentPaintSettings { BaseColor = first.SolidColor };

        var allMatchActiveMode = true;
        var allSameMode = true;
        var allSceneMode = first.Mode == LightingMode.Scene;
        var allSameScene = allSceneMode;
        var allSolidMode = first.Mode == LightingMode.SolidColor;
        var allSameSolidColor = allSolidMode;
        var allGradientMode = first.Mode == LightingMode.Gradient;
        var allSameGradientStops = allGradientMode;
        var allHardwareMode = first.Mode == LightingMode.HardwareMetric;
        var allSameHardwareMetric = allHardwareMode;
        var allSameSegmentPaint = first.Mode == LightingMode.SegmentPaint;
        var allSameBrightness = true;

        LightingSettings? repPreferred = null;
        LightingSettings? repAmbient = null;
        LightingSettings? repOverride = null;

        for (var i = 0; i < devices.Count; i++)
        {
            var d = devices[i];
            if (filterActive && (!d.Enabled || d.IsSessionPoweredOff || string.IsNullOrWhiteSpace(d.Address)))
            {
                continue;
            }

            var lighting = d.EffectiveLighting;
            if (repPreferred is null && preferredMode is { } preferred && lighting.Mode == preferred)
            {
                repPreferred = lighting;
            }

            if (repAmbient is null && d.IsAmbientEffective)
            {
                repAmbient = lighting;
            }

            if (repOverride is null && d.HasLightingOverride)
            {
                repOverride = lighting;
            }

            if (ReferenceEquals(d, firstDevice))
            {
                continue;
            }

            if (!lighting.MatchesForActiveMode(first))
            {
                allMatchActiveMode = false;
            }

            if (lighting.Mode != first.Mode)
            {
                allSameMode = false;
            }

            if (lighting.Mode != LightingMode.Scene)
            {
                allSceneMode = false;
                allSameScene = false;
            }
            else if (allSameScene && !string.Equals(LightingScenes.Find(lighting.SceneId).Id, firstSceneId, StringComparison.Ordinal))
            {
                allSameScene = false;
            }

            if (lighting.Mode != LightingMode.SolidColor)
            {
                allSolidMode = false;
                allSameSolidColor = false;
            }
            else if (allSameSolidColor && (lighting.SolidColor != first.SolidColor || lighting.SolidKelvin != first.SolidKelvin))
            {
                allSameSolidColor = false;
            }

            if (lighting.Mode != LightingMode.Gradient)
            {
                allGradientMode = false;
                allSameGradientStops = false;
            }
            else if (allSameGradientStops && !LightingSettings.GradientStopsMatch(lighting.GradientStops, first.GradientStops))
            {
                allSameGradientStops = false;
            }

            if (lighting.Mode != LightingMode.HardwareMetric)
            {
                allHardwareMode = false;
                allSameHardwareMetric = false;
            }
            else if (allSameHardwareMetric)
            {
                var otherHw = lighting.HardwareMetric;
                if (firstHw is null || otherHw is null || !otherHw.Matches(firstHw))
                {
                    allSameHardwareMetric = false;
                }
            }

            if (lighting.Mode != LightingMode.SegmentPaint)
            {
                allSameSegmentPaint = false;
            }
            else if (allSameSegmentPaint)
            {
                var otherPaint = lighting.SegmentPaint ?? new SegmentPaintSettings { BaseColor = lighting.SolidColor };
                if (!otherPaint.Matches(firstPaint))
                {
                    allSameSegmentPaint = false;
                }
            }

            if (Math.Abs(lighting.Brightness - first.Brightness) > 1e-6)
            {
                allSameBrightness = false;
            }
        }

        var isMixed = !allMatchActiveMode;
        var mixedLabel = !isMixed
            ? string.Empty
            : allSceneMode && !allSameScene
                ? "Mixed scenes"
                : "Mixed settings";

        return new LightingAggregateState(
            IsMixed: isMixed,
            MixedLabel: mixedLabel,
            HasUniformMode: allSameMode,
            UniformMode: allSameMode ? first.Mode : null,
            HasUniformBrightness: allSameBrightness,
            AllSameScene: allSameScene,
            AllSameSolidColor: allSameSolidColor,
            AllSameGradientStops: allSameGradientStops,
            AllSameHardwareMetric: allSameHardwareMetric,
            Representative: repPreferred ?? repAmbient ?? repOverride ?? first,
            AllSameSegmentPaint: allSameSegmentPaint);
    }

    public static string FormatDeviceSummary(DeviceViewModel device)
    {
        var l = device.EffectiveLighting;
        var pct = Math.Round(l.Brightness * 100);
        return l.Mode switch
        {
            LightingMode.Scene => $"{device.Title}: {LightingScenes.Find(l.SceneId).Name} ({pct:0}%)",
            LightingMode.Gradient => $"{device.Title}: Gradient ({LightingSettings.NormalizeGradientStops(l.GradientStops).Count}-stop, {pct:0}%)",
            LightingMode.SolidColor => l.SolidKelvin is int kelvin
                ? $"{device.Title}: White {kelvin}K ({pct:0}%)"
                : $"{device.Title}: Solid {l.SolidColor.ToHex()} ({pct:0}%)",
            LightingMode.HardwareMetric => $"{device.Title}: {HardwareMetricSettings.GetDisplayName((l.HardwareMetric ?? new HardwareMetricSettings()).Metric)} ({pct:0}%)",
            LightingMode.DeviceScene => $"{device.Title}: {l.DeviceScene?.DisplayName ?? "Device scene"} (on the light)",
            LightingMode.SegmentPaint => $"{device.Title}: Paint segments ({pct:0}%)",
            _ => $"{device.Title}: Screen sync",
        };
    }
}
