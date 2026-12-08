using System.Numerics;
using System.Text.Json;
using Sparkie.Core.Color;
using Sparkie.Core.Devices;
using Xunit;

namespace Sparkie.Core.Tests;

public class ColorTemperatureTests
{
    [Fact]
    public void Neutral6500K_ReturnsExactUnityGains()
    {
        Assert.Equal(Vector3.One, ColorTemperature.ToRgbGains(ColorTemperature.NeutralKelvin));
        Assert.Equal(Vector3.One, ColorTemperature.ToLinearGains(ColorTemperature.NeutralKelvin));
    }

    [Fact]
    public void WarmTemperature_ReducesBlueAndKeepsRedDominant()
    {
        var warm = ColorTemperature.ToRgbGains(3000);
        Assert.Equal(1f, warm.X, 4);
        Assert.InRange(warm.Y, 0.5f, 0.95f);
        Assert.InRange(warm.Z, 0.2f, warm.Y - 0.05f);
    }

    [Fact]
    public void CoolTemperature_ReducesRedAndKeepsBlueDominant()
    {
        var cool = ColorTemperature.ToRgbGains(9500);
        Assert.Equal(1f, cool.Z, 4);
        Assert.InRange(cool.Y, 0.7f, 0.98f);
        Assert.InRange(cool.X, 0.5f, cool.Y - 0.02f);
    }

    [Fact]
    public void OutOfRangeKelvin_IsClampedToBounds()
    {
        Assert.Equal(ColorTemperature.ToRgbGains(ColorTemperature.MinKelvin), ColorTemperature.ToRgbGains(500));
        Assert.Equal(ColorTemperature.ToRgbGains(ColorTemperature.MaxKelvin), ColorTemperature.ToRgbGains(25000));
    }

    [Fact]
    public void SweepFromWarmToCool_IsMonotonicInRedAndBlue()
    {
        var prev = ColorTemperature.ToRgbGains(ColorTemperature.MinKelvin);
        for (var k = ColorTemperature.MinKelvin + 500; k <= ColorTemperature.MaxKelvin; k += 500)
        {
            var cur = ColorTemperature.ToRgbGains(k);
            Assert.True(cur.Z >= prev.Z - 1e-5f, $"Blue should not decrease at {k}K");
            Assert.True(cur.X <= prev.X + 1e-5f, $"Red should not increase at {k}K");
            prev = cur;
        }
    }
}

public class ColorCalibrationAndSmoothingTests
{
    private static ColorSettings CreateNeutral() => new()
    {
        Saturation = 1.0,
        Gamma = 1.0,
        Brightness = 1.0,
        BlackThreshold = 0,
        MinBrightness = 0.0f,
        SmoothingMs = 0,
        AdaptiveSmoothing = true,
        FastChangeThreshold = 110,
    };

    [Fact]
    public void DeviceConfig_DefaultsCloneAndJsonBackwardsCompatibility()
    {
        var cfg = new DeviceConfig();
        Assert.Equal(ColorTemperature.NeutralKelvin, cfg.ColorTemperatureK);
        Assert.Equal(1.0f, cfg.Gamma);
        Assert.Equal(ColorTemperature.NeutralKelvin, cfg.ColorAdjust.ColorTemperatureK);
        Assert.Equal(1.0f, cfg.ColorAdjust.Gamma);

        cfg.ColorTemperatureK = 4200;
        cfg.Gamma = 1.6f;
        var clone = cfg.Clone();
        Assert.Equal(4200, clone.ColorTemperatureK);
        Assert.Equal(1.6f, clone.Gamma);
        Assert.Equal(4200, clone.ColorAdjust.ColorTemperatureK);
        Assert.Equal(1.6f, clone.ColorAdjust.Gamma);

        // Old config JSON lacking ColorTemperatureK and Gamma must deserialize to neutral defaults.
        var legacy = JsonSerializer.Deserialize<DeviceConfig>("{\"Name\":\"Strip\",\"Brightness\":0.8}")!;
        Assert.Equal(ColorTemperature.NeutralKelvin, legacy.ColorTemperatureK);
        Assert.Equal(1.0f, legacy.Gamma);
        Assert.Equal(0.8, legacy.Brightness, 4);
    }

    [Fact]
    public void PerLightGamma_AdjustsMidtones_WhileKeepingBlackAndWhiteFixed()
    {
        var settings = CreateNeutral();
        var processor = new ColorProcessor();
        var output = new Rgb[3];
        Rgb[] inputs = [Rgb.Black, new Rgb(128, 128, 128), Rgb.White];

        processor.Process(inputs, output, settings, new DeviceColorAdjust(1, 1, 1, 1, 6500, 1.5f), 0.033);
        Assert.Equal(Rgb.Black, output[0]);
        Assert.InRange(output[1].R, 80, 100); // (128/255)^1.5 * 255 ~ 91
        Assert.Equal(Rgb.White, output[2]);

        processor.Process(inputs, output, settings, new DeviceColorAdjust(1, 1, 1, 1, 6500, 0.7f), 0.033);
        Assert.Equal(Rgb.Black, output[0]);
        Assert.InRange(output[1].R, 150, 165); // (128/255)^0.7 * 255 ~ 157
        Assert.Equal(Rgb.White, output[2]);

        // Per-light gamma multiplies with global ColorSettings.Gamma.
        var combinedOut = new Rgb[1];
        var globalOnlyOut = new Rgb[1];
        var s1 = CreateNeutral();
        s1.Gamma = 1.2;
        var s2 = CreateNeutral();
        s2.Gamma = 1.8;
        new ColorProcessor().Process([new Rgb(128, 128, 128)], combinedOut, s1, new DeviceColorAdjust(1, 1, 1, 1, 6500, 1.5f), 0.033);
        new ColorProcessor().Process([new Rgb(128, 128, 128)], globalOnlyOut, s2, DeviceColorAdjust.Neutral, 0.033);
        Assert.Equal(globalOnlyOut[0], combinedOut[0]);
    }

    [Fact]
    public void KelvinTemperature_InProcessor_TintsWhiteWarmOrCool()
    {
        var settings = CreateNeutral();
        var warmOut = new Rgb[1];
        var coolOut = new Rgb[1];
        var neutralOut = new Rgb[1];

        new ColorProcessor().Process([Rgb.White], warmOut, settings, new DeviceColorAdjust(1, 1, 1, 1, 3500, 1.0f), 0.033);
        new ColorProcessor().Process([Rgb.White], coolOut, settings, new DeviceColorAdjust(1, 1, 1, 1, 9500, 1.0f), 0.033);
        new ColorProcessor().Process([Rgb.White], neutralOut, settings, new DeviceColorAdjust(1, 1, 1, 1, 6500, 1.0f), 0.033);

        Assert.Equal(Rgb.White, neutralOut[0]);
        Assert.Equal(255, warmOut[0].R);
        Assert.True(warmOut[0].G < warmOut[0].R && warmOut[0].B < warmOut[0].G);
        Assert.Equal(255, coolOut[0].B);
        Assert.True(coolOut[0].G < coolOut[0].B && coolOut[0].R < coolOut[0].G);
    }

    [Fact]
    public void LinearLightSaturation_DesaturatesToTrueLinearLuminance()
    {
        var settings = CreateNeutral();
        settings.Saturation = 0.0;
        var input = new Rgb(200, 100, 100);
        var output = new Rgb[1];
        new ColorProcessor().Process([input], output, settings, DeviceColorAdjust.Neutral, 0.033);

        Assert.Equal(output[0].R, output[0].G);
        Assert.Equal(output[0].G, output[0].B);

        var expectedLinearLuma = (0.2126 * Srgb.ToLinear(200))
            + (0.7152 * Srgb.ToLinear(100))
            + (0.0722 * Srgb.ToLinear(100));
        var expectedByte = Srgb.FromLinear(expectedLinearLuma);
        Assert.InRange(Math.Abs(output[0].R - expectedByte), 0, 1);
    }

    [Fact]
    public void SoftKneeBlackLevel_FadesSmoothlyWithoutAbruptPop()
    {
        var settings = CreateNeutral();
        settings.BlackThreshold = 20;
        var processor = new ColorProcessor();
        var output = new Rgb[1];

        processor.Process([new Rgb(19, 19, 19)], output, settings, DeviceColorAdjust.Neutral, 0.033);
        Assert.Equal(Rgb.Black, output[0]);

        processor.Process([new Rgb(20, 20, 20)], output, settings, DeviceColorAdjust.Neutral, 0.033);
        Assert.InRange(output[0].R, 0, 5); // Smoothly ramps instead of popping to 20.

        byte prev = 0;
        for (var v = 19; v <= 45; v++)
        {
            processor.Process([new Rgb((byte)v, (byte)v, (byte)v)], output, settings, DeviceColorAdjust.Neutral, 0.033);
            Assert.True(output[0].R >= prev, $"Expected monotonic rise at input {v}: {output[0].R} < {prev}");
            Assert.True(output[0].R - prev <= 4, $"Unexpected jump at input {v}: {prev} -> {output[0].R}");
            prev = output[0].R;
        }

        // Above the knee (20 + 20 = 40), colours pass through unattenuated.
        Assert.Equal(45, prev);
    }

    [Fact]
    public void MinBrightness_ProvidesAmbientFloor_WithoutWashingOutSaturatedColours()
    {
        var settings = CreateNeutral();
        settings.MinBrightness = 0.1f;
        var output = new Rgb[2];

        new ColorProcessor().Process([Rgb.Black, new Rgb(255, 0, 0)], output, settings, DeviceColorAdjust.Neutral, 0.033);
        Assert.InRange(output[0].R, 25, 26); // 0.1 * 255 = 25.5 -> 26
        Assert.Equal(output[0].R, output[0].G);
        Assert.Equal(output[0].G, output[0].B);
        Assert.Equal(new Rgb(255, 0, 0), output[1]);

        // Warm white-balance tints the ambient floor consistently.
        var warmFloor = new Rgb[1];
        new ColorProcessor().Process([Rgb.Black], warmFloor, settings, new DeviceColorAdjust(1, 1, 1, 1, 3500, 1.0f), 0.033);
        Assert.True(warmFloor[0].R > warmFloor[0].G && warmFloor[0].G > warmFloor[0].B && warmFloor[0].B > 0);

        // Brightness = 0 still turns the light completely off even when MinBrightness > 0.
        settings.Brightness = 0.0;
        var offOut = new Rgb[1];
        new ColorProcessor().Process([Rgb.Black], offOut, settings, DeviceColorAdjust.Neutral, 0.033);
        Assert.Equal(Rgb.Black, offOut[0]);
    }

    [Fact]
    public void FastChangeThreshold_SnapsCleanlyAtLowBrightness_AndStillSmoothsSmallChanges()
    {
        var settings = CreateNeutral();
        settings.Brightness = 0.2;
        settings.SmoothingMs = 150;
        settings.FastChangeThreshold = 110;
        var processor = new ColorProcessor();
        var output = new Rgb[1];

        // Start from black.
        processor.Process([Rgb.Black], output, settings, DeviceColorAdjust.Neutral, 0.033);
        Assert.Equal(Rgb.Black, output[0]);

        // Small change (60/255 < 110/255): target is 12, must smooth rather than snap.
        processor.Process([new Rgb(60, 0, 0)], output, settings, DeviceColorAdjust.Neutral, 0.033);
        Assert.InRange(output[0].R, 1, 9);

        // Scene cut to white: raw delta is ~51 (< 110), but normalized delta is ~0.88 (>= 110/255) -> snaps!
        processor.Process([Rgb.White], output, settings, DeviceColorAdjust.Neutral, 0.033);
        Assert.Equal(new Rgb(51, 51, 51), output[0]);
    }

    [Fact]
    public void OneEuro_SuppressesSmallJitter()
    {
        var settings = CreateNeutral();
        settings.SmoothingMs = 100;
        settings.AdaptiveSmoothing = true;
        settings.FastChangeThreshold = 256;
        var processor = new ColorProcessor();
        var output = new Rgb[1];

        byte minR = 255;
        byte maxR = 0;
        for (var i = 0; i < 40; i++)
        {
            byte val = (i % 2 == 0) ? (byte)122 : (byte)134; // 12-step peak-to-peak jitter
            processor.Process([new Rgb(val, val, val)], output, settings, DeviceColorAdjust.Neutral, 0.033);
            if (i >= 20)
            {
                minR = Math.Min(minR, output[0].R);
                maxR = Math.Max(maxR, output[0].R);
            }
        }

        Assert.True(maxR - minR <= 5, $"Expected jitter <= 5, got {maxR - minR} ({minR}..{maxR})");
    }

    [Fact]
    public void OneEuro_TracksFastPanWithLowerLagThanFixedEma()
    {
        var adaptiveSettings = CreateNeutral();
        adaptiveSettings.SmoothingMs = 120;
        adaptiveSettings.AdaptiveSmoothing = true;
        adaptiveSettings.FastChangeThreshold = 256;

        var emaSettings = adaptiveSettings.Clone();
        emaSettings.AdaptiveSmoothing = false;

        var adaptive = new ColorProcessor();
        var ema = new ColorProcessor();
        var adaptiveOut = new Rgb[1];
        var emaOut = new Rgb[1];

        double adaptiveErrorSum = 0;
        double emaErrorSum = 0;

        for (var frame = 0; frame <= 12; frame++)
        {
            var level = (byte)(frame * 20); // Fast pan: 0 -> 240 over 0.4s
            var input = new Rgb(level, 0, 0);
            adaptive.Process([input], adaptiveOut, adaptiveSettings, DeviceColorAdjust.Neutral, 0.033);
            ema.Process([input], emaOut, emaSettings, DeviceColorAdjust.Neutral, 0.033);

            if (frame >= 2)
            {
                adaptiveErrorSum += Math.Abs(level - adaptiveOut[0].R);
                emaErrorSum += Math.Abs(level - emaOut[0].R);
            }
        }

        Assert.True(
            adaptiveErrorSum < emaErrorSum * 0.75,
            $"Expected One-Euro lag ({adaptiveErrorSum:F1}) to be much lower than fixed EMA ({emaErrorSum:F1})");
    }

    [Fact]
    public void OneEuro_PreservesExactHueAlignmentAcrossRgbChannels()
    {
        var state = Vector3.Zero;
        var dxState = Vector3.Zero;
        var target = new Vector3(0.8f, 0.4f, 0.2f); // 4:2:1 ratio
        var minCutoff = OneEuroFilter.MinCutoffFromTau(0.15f);

        for (var i = 0; i < 20; i++)
        {
            OneEuroFilter.Step(ref state, ref dxState, target, 0.033f, minCutoff);
            Assert.Equal(2.0f, state.X / state.Y, 4);
            Assert.Equal(2.0f, state.Y / state.Z, 4);
        }
    }
}

public class CalibrationPresetsTests
{
    [Fact]
    public void Steps_ContainsFiveOrderedCalibrationStepsWithSwatchesAndGuidance()
    {
        var steps = CalibrationPresets.Steps;
        Assert.Equal(5, steps.Count);

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            Assert.Equal(i + 1, step.StepNumber);
            Assert.False(string.IsNullOrWhiteSpace(step.Id));
            Assert.True(ids.Add(step.Id), $"Duplicate step id: {step.Id}");
            Assert.False(string.IsNullOrWhiteSpace(step.Title));
            Assert.False(string.IsNullOrWhiteSpace(step.Guidance));
            Assert.False(string.IsNullOrWhiteSpace(step.TargetControlHint));
            Assert.NotEmpty(step.Swatches);
            Assert.All(step.Swatches, sw => Assert.False(string.IsNullOrWhiteSpace(sw.Label)));
            Assert.Same(step, CalibrationPresets.FindById(step.Id.ToUpperInvariant()));
        }

        Assert.Null(CalibrationPresets.FindById("nonexistent"));

        // Verify expected reference swatches for each of the 5 steps.
        Assert.Equal(Rgb.White, steps[0].PrimaryColor);
        Assert.Equal(new Rgb(128, 128, 128), steps[1].PrimaryColor);
        Assert.InRange(steps[2].PrimaryColor.Max, 1, 20);
        Assert.Equal(4, steps[3].Swatches.Count);
        Assert.Contains(steps[3].Swatches, s => s.Color == new Rgb(255, 0, 0));
        Assert.Contains(steps[3].Swatches, s => s.Color == new Rgb(0, 255, 0));
        Assert.Contains(steps[3].Swatches, s => s.Color == new Rgb(0, 0, 255));
        Assert.Contains(steps[3].Swatches, s => s.Color == new Rgb(255, 255, 0));
        Assert.True(steps[4].PrimaryColor.R > steps[4].PrimaryColor.G && steps[4].PrimaryColor.G > steps[4].PrimaryColor.B);
    }
}
