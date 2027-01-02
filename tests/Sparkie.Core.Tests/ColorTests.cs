using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using Sparkie.Core.Color;
using Sparkie.Core.Devices;
using Sparkie.Core.Layout;
using Xunit;

namespace Sparkie.Core.Tests;

public class ColorTemperatureTests
{
    [Fact]
    public void Neutral6500K_ReturnsExactUnityGains()
    {
        Assert.Equal(Vector3.One, ColorTemperature.ToRgbGains(ColorTemperature.NeutralKelvin));
        Assert.Equal(Vector3.One, CoreTestHelpers.ToLinearGains(ColorTemperature.NeutralKelvin));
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
        }

        // Verify expected reference swatches for each of the 5 steps.
        Assert.Equal(Rgb.White, steps[0].Swatches[0].Color);
        Assert.Equal(new Rgb(128, 128, 128), steps[1].Swatches[0].Color);
        Assert.InRange(steps[2].Swatches[0].Color.Max, 1, 20);
        Assert.Equal(4, steps[3].Swatches.Count);
        Assert.Contains(steps[3].Swatches, s => s.Color == new Rgb(255, 0, 0));
        Assert.Contains(steps[3].Swatches, s => s.Color == new Rgb(0, 255, 0));
        Assert.Contains(steps[3].Swatches, s => s.Color == new Rgb(0, 0, 255));
        Assert.Contains(steps[3].Swatches, s => s.Color == new Rgb(255, 255, 0));
        Assert.True(steps[4].Swatches[0].Color.R > steps[4].Swatches[0].Color.G && steps[4].Swatches[0].Color.G > steps[4].Swatches[0].Color.B);
    }
}

public class RelativeBrightnessTests
{
    private static ColorSettings CreateNeutral() => new()
    {
        Saturation = 1.0,
        Gamma = 1.0,
        Brightness = 1.0,
        BlackThreshold = 0,
        MinBrightness = 0.0f,
        RelativeBrightness = 0.0f,
        SmoothingMs = 0,
        AdaptiveSmoothing = true,
        FastChangeThreshold = 110,
    };

    [Fact]
    public void ZeroIsExactIdentity_AndDefaultsAreBackwardsCompatible()
    {
        var defaults = new ColorSettings();
        Assert.Equal(0.0f, defaults.RelativeBrightness);

        defaults.RelativeBrightness = 0.45f;
        Assert.Equal(0.45f, defaults.Clone().RelativeBrightness);

        var legacy = JsonSerializer.Deserialize<ColorSettings>("{\"Saturation\":1.4}")!;
        Assert.Equal(0.0f, legacy.RelativeBrightness);
        Assert.Equal(1.4, legacy.Saturation, 4);

        Rgb[] samples = [Rgb.Black, new Rgb(40, 25, 15), new Rgb(80, 50, 30), new Rgb(128, 80, 40), new Rgb(180, 120, 60), Rgb.White];
        var output = new Rgb[samples.Length];
        new ColorProcessor().Process(samples, output, CreateNeutral(), DeviceColorAdjust.Neutral, 0.033);
        var styled = CreateNeutral();
        styled.BlackThreshold = 10;
        styled.Saturation = 1.25;
        styled.Gamma = 1.2;
        var styledOut = new Rgb[samples.Length];
        new ColorProcessor().Process(samples, styledOut, styled, DeviceColorAdjust.Neutral, 0.033);
        for (var i = 0; i < samples.Length; i++)
        {
            Assert.Equal(samples[i], output[i]);
            var linear = new Vector3((float)Srgb.ToLinear(samples[i].R), (float)Srgb.ToLinear(samples[i].G), (float)Srgb.ToLinear(samples[i].B));
            var blackScale = ColorProcessor.SoftKneeBlackScale((double)samples[i].Max, 10);
            var corrected = ColorProcessor.CorrectLinear(linear, blackScale, 1.25f, 1.2f, Vector3.One, 0.0f);
            Assert.Equal(styledOut[i], new Rgb(
                (byte)Math.Clamp((int)MathF.Round(corrected.X * 255f), 0, 255),
                (byte)Math.Clamp((int)MathF.Round(corrected.Y * 255f), 0, 255),
                (byte)Math.Clamp((int)MathF.Round(corrected.Z * 255f), 0, 255)));
        }
    }

    [Fact]
    public void BoostsDimAndMidtones_WhilePreservingHueRatios()
    {
        Rgb[] samples = [new Rgb(40, 25, 15), new Rgb(80, 50, 30), new Rgb(128, 80, 40), new Rgb(20, 40, 80)];

        foreach (var rb in new[] { 0.5f, 1.0f })
        {
            var settings = CreateNeutral();
            settings.RelativeBrightness = rb;
            var output = new Rgb[samples.Length];
            new ColorProcessor().Process(samples, output, settings, DeviceColorAdjust.Neutral, 0.033);

            for (var i = 0; i < samples.Length; i++)
            {
                var input = samples[i];
                var boosted = output[i];

                Assert.True(boosted.Max > input.Max, $"Expected {input} to brighten at rb={rb}, got {boosted}");
                if (input.Max <= 80)
                {
                    var minFactor = rb >= 0.99f ? 1.7 : 1.4;
                    Assert.True(boosted.Max >= (int)(input.Max * minFactor), $"Expected strong dim lift for {input} at rb={rb}, got {boosted}");
                }

                // Hue ratios (R:G and G:B) must remain proportional within 8-bit quantization tolerance.
                var inRg = input.R / (double)input.G;
                var inGb = input.G / (double)input.B;
                var outRg = boosted.R / (double)boosted.G;
                var outGb = boosted.G / (double)boosted.B;
                Assert.InRange(Math.Abs(outRg - inRg), 0.0, 0.06);
                Assert.InRange(Math.Abs(outGb - inGb), 0.0, 0.06);
            }
        }

        // Verify filmic real-world lift under Sparkie's default colour curve (Sat=1.25, Gamma=1.2, BlackThreshold=10).
        var baseline = new ColorSettings { SmoothingMs = 0, RelativeBrightness = 0.0f };
        var medium = new ColorSettings { SmoothingMs = 0, RelativeBrightness = 0.5f };
        var full = new ColorSettings { SmoothingMs = 0, RelativeBrightness = 1.0f };
        Rgb[] moody = [new Rgb(40, 25, 15), new Rgb(80, 50, 30)];
        var baseOut = new Rgb[2];
        var medOut = new Rgb[2];
        var fullOut = new Rgb[2];

        new ColorProcessor().Process(moody, baseOut, baseline, DeviceColorAdjust.Neutral, 0.033);
        new ColorProcessor().Process(moody, medOut, medium, DeviceColorAdjust.Neutral, 0.033);
        new ColorProcessor().Process(moody, fullOut, full, DeviceColorAdjust.Neutral, 0.033);

        Assert.InRange(baseOut[0].R, 28, 34);
        Assert.InRange(medOut[0].R, 52, 75);
        Assert.InRange(fullOut[0].R, 80, 112);

        Assert.InRange(baseOut[1].R, 64, 74);
        Assert.InRange(medOut[1].R, 100, 128);
        Assert.InRange(fullOut[1].R, 142, 175);
    }

    [Fact]
    public void KeepsPureBlackAndBelowThresholdOff_WithSmoothDarkRolloff()
    {
        var neutralFull = CreateNeutral();
        neutralFull.RelativeBrightness = 1.0f;
        var outNeutral = new Rgb[1];
        new ColorProcessor().Process([Rgb.Black], outNeutral, neutralFull, DeviceColorAdjust.Neutral, 0.033);
        Assert.Equal(Rgb.Black, outNeutral[0]);

        var defaultFull = new ColorSettings { SmoothingMs = 0, RelativeBrightness = 1.0f };
        var darkOut = new Rgb[4];
        new ColorProcessor().Process(
            [Rgb.Black, new Rgb(9, 6, 4), new Rgb(12, 8, 5), new Rgb(15, 10, 5)],
            darkOut,
            defaultFull,
            DeviceColorAdjust.Neutral,
            0.033);

        Assert.Equal(Rgb.Black, darkOut[0]);
        Assert.Equal(Rgb.Black, darkOut[1]); // Below BlackThreshold=10 stays completely off.
        Assert.InRange(darkOut[2].Max, 0, 5); // Near-threshold noise does not pop to bright output.
        Assert.InRange(darkOut[3].Max, 1, 15); // Dark fade lifts gently instead of jumping.
    }

    [Fact]
    public void IsMonotonicInStrengthAndInput_AndSanitizesInvalidValues()
    {
        // Monotonic in RelativeBrightness strength.
        Rgb[] probes = [new Rgb(40, 25, 15), new Rgb(80, 50, 30), new Rgb(128, 80, 40)];
        foreach (var probe in probes)
        {
            var prevMax = 0;
            var firstMax = 0;
            for (var step = 0; step <= 10; step++)
            {
                var settings = new ColorSettings { SmoothingMs = 0, RelativeBrightness = step / 10f };
                var output = new Rgb[1];
                new ColorProcessor().Process([probe], output, settings, DeviceColorAdjust.Neutral, 0.033);
                if (step == 0)
                {
                    firstMax = output[0].Max;
                }
                else
                {
                    Assert.True(output[0].Max >= prevMax, $"Expected monotonic rise for {probe} at step {step}: {output[0].Max} < {prevMax}");
                }

                prevMax = output[0].Max;
            }

            Assert.True(prevMax > firstMax, $"Expected strict lift for {probe} from rb=0 to rb=1");
        }

        // Monotonic across all 0..255 input levels for neutral and default settings.
        foreach (var (bt, gamma) in new[] { (0, 1.0), (10, 1.2) })
        {
            foreach (var rb in new[] { 0.5f, 1.0f })
            {
                var settings = CreateNeutral();
                settings.BlackThreshold = bt;
                settings.Gamma = gamma;
                settings.RelativeBrightness = rb;
                var processor = new ColorProcessor();
                var output = new Rgb[1];
                byte prev = 0;
                for (var v = 0; v <= 255; v++)
                {
                    processor.Process([new Rgb((byte)v, (byte)v, (byte)v)], output, settings, DeviceColorAdjust.Neutral, 0.033);
                    Assert.True(output[0].R >= prev, $"Non-monotonic at v={v} (bt={bt}, gamma={gamma}, rb={rb}): {output[0].R} < {prev}");
                    prev = output[0].R;
                }

                Assert.Equal(255, prev);
            }
        }

        // Invalid values (NaN, Infinity, negative, >1) are safely clamped/sanitized.
        var sample = new Rgb(80, 50, 30);
        var sampleLinear = new Vector3((float)Srgb.ToLinear(sample.R), (float)Srgb.ToLinear(sample.G), (float)Srgb.ToLinear(sample.B));
        var sampleBlackScale = ColorProcessor.SoftKneeBlackScale((double)sample.Max, 0);
        var zero = ColorProcessor.CorrectLinear(sampleLinear, sampleBlackScale, 1f, 1f, Vector3.One, 0f);
        var one = ColorProcessor.CorrectLinear(sampleLinear, sampleBlackScale, 1f, 1f, Vector3.One, 1f);
        Assert.Equal(zero, ColorProcessor.CorrectLinear(sampleLinear, sampleBlackScale, 1f, 1f, Vector3.One, float.NaN));
        Assert.Equal(zero, ColorProcessor.CorrectLinear(sampleLinear, sampleBlackScale, 1f, 1f, Vector3.One, float.PositiveInfinity));
        Assert.Equal(zero, ColorProcessor.CorrectLinear(sampleLinear, sampleBlackScale, 1f, 1f, Vector3.One, -0.5f));
        Assert.Equal(one, ColorProcessor.CorrectLinear(sampleLinear, sampleBlackScale, 1f, 1f, Vector3.One, 2.5f));
    }

    [Fact]
    public void RespectsWhiteBalanceAndMasterBrightnessCeiling()
    {
        // Master brightness stays a strict ceiling even at RelativeBrightness = 1.0.
        var capped = CreateNeutral();
        capped.Brightness = 0.5;
        capped.RelativeBrightness = 1.0f;
        var capOut = new Rgb[2];
        new ColorProcessor().Process([new Rgb(80, 50, 30), Rgb.White], capOut, capped, DeviceColorAdjust.Neutral, 0.033);
        Assert.InRange(capOut[0].Max, 65, 95);
        Assert.Equal(new Rgb(128, 128, 128), capOut[1]);

        // White-balance gain calibration on a full-brightness primary is NOT undone by RelativeBrightness.
        var fullBoost = CreateNeutral();
        fullBoost.RelativeBrightness = 1.0f;
        var blueGainAdjust = new DeviceColorAdjust(1, 1, 1, 0.5);
        var wbOut = new Rgb[2];
        new ColorProcessor().Process([new Rgb(0, 0, 255), new Rgb(0, 0, 80)], wbOut, fullBoost, blueGainAdjust, 0.033);
        Assert.Equal(new Rgb(0, 0, 128), wbOut[0]);
        Assert.InRange(wbOut[1].B, 65, 90); // Dim blue boosted proportionally without breaking BlueGain.

        // Warm Kelvin white balance stays warm when lifting dim grey.
        var warmSettings = CreateNeutral();
        warmSettings.RelativeBrightness = 0.75f;
        var warmOut = new Rgb[1];
        new ColorProcessor().Process([new Rgb(80, 80, 80)], warmOut, warmSettings, new DeviceColorAdjust(1, 1, 1, 1, 3500, 1.0f), 0.033);
        Assert.True(warmOut[0].R > 125);
        Assert.True(warmOut[0].R > warmOut[0].G && warmOut[0].G > warmOut[0].B);
    }

    [Fact]
    public void PerDeviceRelativeBrightness_CombinesWithGlobal_AndBackwardsCompatibleJson()
    {
        var cfg = new DeviceConfig();
        Assert.Equal(0.0f, cfg.RelativeBrightness);
        Assert.Equal(0.0f, cfg.ColorAdjust.RelativeBrightness);

        cfg.RelativeBrightness = 0.6f;
        var clone = cfg.Clone();
        Assert.Equal(0.6f, clone.RelativeBrightness);
        Assert.Equal(0.6f, clone.ColorAdjust.RelativeBrightness);

        var legacy = JsonSerializer.Deserialize<DeviceConfig>("{\"Name\":\"Bar\",\"Brightness\":0.9}")!;
        Assert.Equal(0.0f, legacy.RelativeBrightness);

        Assert.Equal(0.0f, ColorProcessor.CombineRelativeBrightness(0f, 0f), 5);
        Assert.Equal(0.5f, ColorProcessor.CombineRelativeBrightness(0.5f, 0f), 5);
        Assert.Equal(0.5f, ColorProcessor.CombineRelativeBrightness(0f, 0.5f), 5);
        Assert.Equal(0.75f, ColorProcessor.CombineRelativeBrightness(0.5f, 0.5f), 5);
        Assert.Equal(1.0f, ColorProcessor.CombineRelativeBrightness(1.0f, 0.5f), 5);
        Assert.Equal(0.4f, ColorProcessor.CombineRelativeBrightness(float.NaN, 0.4f), 5);

        // End-to-end equivalence: global 0.5 + device 0.5 == global 0.75 + device 0.0.
        var probe = new Rgb(60, 40, 20);
        var sHalf = CreateNeutral();
        sHalf.RelativeBrightness = 0.5f;
        var sThreeQuarter = CreateNeutral();
        sThreeQuarter.RelativeBrightness = 0.75f;
        var outCombined = new Rgb[1];
        var outGlobalOnly = new Rgb[1];
        new ColorProcessor().Process([probe], outCombined, sHalf, new DeviceColorAdjust(1, 1, 1, 1, 6500, 1.0f, 0.5f), 0.033);
        new ColorProcessor().Process([probe], outGlobalOnly, sThreeQuarter, DeviceColorAdjust.Neutral, 0.033);
        Assert.Equal(outGlobalOnly[0], outCombined[0]);
    }
}

public class ReactionSpeedScaleTests
{
    [Fact]
    public void ReactionSpeed_MapsEndpointsDefaultAndRoundTrips()
    {
        Assert.Equal(0, ReactionSpeedScale.ToSmoothingMs(100));
        Assert.Equal(500, ReactionSpeedScale.ToSmoothingMs(0));
        Assert.Equal(0, ReactionSpeedScale.ToSmoothingMs(150));
        Assert.Equal(500, ReactionSpeedScale.ToSmoothingMs(-20));

        // The 90 ms default reads as "Balanced".
        var fromDefault = ReactionSpeedScale.FromSmoothingMs(new ColorSettings().SmoothingMs);
        Assert.InRange(fromDefault, 55, 60);
        Assert.Equal("Balanced", ReactionSpeedScale.Describe(fromDefault));

        var previous = double.PositiveInfinity;
        for (var s = 0; s <= 100; s += 5)
        {
            var ms = ReactionSpeedScale.ToSmoothingMs(s);
            Assert.True(ms < previous, $"smoothing must fall as speed rises (speed {s}: {ms} ms)");
            previous = ms;
        }

        for (var s = 0; s < 100; s++)
        {
            Assert.True(Math.Abs(ReactionSpeedScale.FromSmoothingMs(ReactionSpeedScale.ToSmoothingMs(s)) - s) < 0.5, $"round trip at {s}");
        }

        Assert.Equal(0, ReactionSpeedScale.FromSmoothingMs(2000));
        Assert.Equal(100, ReactionSpeedScale.FromSmoothingMs(0));
        Assert.Equal(100, ReactionSpeedScale.FromSmoothingMs(double.NaN));
        Assert.Equal(100, ReactionSpeedScale.FromSmoothingMs(-5));
        Assert.Equal(0, ReactionSpeedScale.ToSmoothingMs(double.NaN));

        Assert.Equal("Calm", ReactionSpeedScale.Describe(0));
        Assert.Equal("Calm", ReactionSpeedScale.Describe(29.9));
        Assert.Equal("Balanced", ReactionSpeedScale.Describe(30));
        Assert.Equal("Fast", ReactionSpeedScale.Describe(65));
        Assert.Equal("Instant", ReactionSpeedScale.Describe(90));
        Assert.Equal("Instant", ReactionSpeedScale.Describe(100));
    }

    [Fact]
    public void IdentifyPattern_BlinksWholeLightWhite_AndIsTheLastPattern()
    {
        Assert.Equal(TestPattern.Identify, Enum.GetValues<TestPattern>().Max());

        var segments = new Rgb[5];
        TestPatterns.Fill(TestPattern.Identify, segments, 0);
        Assert.All(segments, c => Assert.Equal(Rgb.White, c));

        TestPatterns.Fill(TestPattern.Identify, segments, 0.3);
        Assert.All(segments, c => Assert.Equal(Rgb.Black, c));

        TestPatterns.Fill(TestPattern.Identify, segments, 0.55);
        Assert.All(segments, c => Assert.Equal(Rgb.White, c));
    }
}

public class ColorScienceUpgradeTests
{
    [Fact]
    public void OkLab_ToSrgb_ProjectsOutOfGamutAtConstantHueAndCleanEndpoints()
    {
        Assert.Equal(Vector3.Zero, OkLab.ToSrgb(new Vector3(0f, 0.3f, -0.2f)));
        Assert.Equal(Vector3.Zero, OkLab.ToSrgb(new Vector3(-0.1f, 0.1f, 0.1f)));
        Assert.Equal(Vector3.One, OkLab.ToSrgb(new Vector3(1f, 0.3f, -0.2f)));
        Assert.Equal(Vector3.One, OkLab.ToSrgb(new Vector3(1.2f, 0.1f, 0.1f)));

        // Oversaturated orange-red: projection must stay in [0, 1] and preserve OKLab hue angle atan2(b, a).
        var oversat = new Vector3(0.65f, 0.35f, 0.25f);
        var srgb = OkLab.ToSrgb(oversat);
        Assert.InRange(srgb.X, 0f, 1f);
        Assert.InRange(srgb.Y, 0f, 1f);
        Assert.InRange(srgb.Z, 0f, 1f);

        var projectedLab = OkLab.FromSrgb(srgb);
        var expectedHue = MathF.Atan2(oversat.Z, oversat.Y);
        var actualHue = MathF.Atan2(projectedLab.Z, projectedLab.Y);
        Assert.InRange(MathF.Abs(actualHue - expectedHue), 0f, 0.01f);
        Assert.InRange(MathF.Abs(projectedLab.X - oversat.X), 0f, 0.01f);
    }

    [Fact]
    public void CriticallyDampedBlend_PerAxisOmega_StepsEachAxisIndependently()
    {
        var state = Vector3.Zero;
        var vel = Vector3.Zero;
        var target = new Vector3(1f, 1f, 1f);
        var omega = new Vector3(4f, 10f, 20f);

        CriticallyDampedBlend.Step(ref state, ref vel, target, 0.05f, omega, clampToUnit: false);

        Assert.True(state.X < state.Y && state.Y < state.Z, $"Expected X < Y < Z, got {state}");
        Assert.InRange(state.X, 0.01f, 0.99f);
        Assert.InRange(state.Z, state.Y, 1.0f);
    }

    [Fact]
    public void WhiteBalance_IsInvariantAcrossGammaChanges()
    {
        var wbLinear = CoreTestHelpers.ToLinearGains(3500);
        var midGrey = new Rgb(128, 128, 128);

        var midGreyLinear = new Vector3((float)Srgb.ToLinear(midGrey.R), (float)Srgb.ToLinear(midGrey.G), (float)Srgb.ToLinear(midGrey.B));
        var blackScale = ColorProcessor.SoftKneeBlackScale((double)midGrey.Max, 0);
        var c1 = ColorProcessor.CorrectLinear(midGreyLinear, blackScale, 1.0f, 1.0f, wbLinear, 0f);
        var c2 = ColorProcessor.CorrectLinear(midGreyLinear, blackScale, 1.0f, 2.2f, wbLinear, 0f);

        // Linear RGB channel ratios of a calibrated grey must match the white-balance gains regardless of Gamma.
        var lin1 = new Vector3((float)Srgb.ToLinearUnit(c1.X), (float)Srgb.ToLinearUnit(c1.Y), (float)Srgb.ToLinearUnit(c1.Z));
        var lin2 = new Vector3((float)Srgb.ToLinearUnit(c2.X), (float)Srgb.ToLinearUnit(c2.Y), (float)Srgb.ToLinearUnit(c2.Z));

        Assert.Equal(wbLinear.Y / wbLinear.X, lin1.Y / lin1.X, 3);
        Assert.Equal(wbLinear.Z / wbLinear.X, lin1.Z / lin1.X, 3);
        Assert.Equal(lin1.Y / lin1.X, lin2.Y / lin2.X, 3);
        Assert.Equal(lin1.Z / lin1.X, lin2.Z / lin2.X, 3);
    }

    [Fact]
    public void ProcessLinear_PreservesSub8BitPrecisionAndDithersDarkGradients()
    {
        var settings = new ColorSettings
        {
            Saturation = 1.0,
            Gamma = 1.0,
            Brightness = 1.0,
            BlackThreshold = 0,
            SmoothingMs = 0,
        };

        var input = new Vector3[24];
        for (var i = 0; i < input.Length; i++)
        {
            // Constant fractional dim level (~1.48/255 sRGB) plus pure black at index 0.
            input[i] = i == 0 ? Vector3.Zero : new Vector3(0.00045f);
        }

        var undithered = new Rgb[24];
        var dithered = new Rgb[24];
        new ColorProcessor().ProcessLinear(input, undithered, settings, DeviceColorAdjust.Neutral, 0.033, spatialDither: false);
        new ColorProcessor().ProcessLinear(input, dithered, settings, DeviceColorAdjust.Neutral, 0.033, spatialDither: true);

        Assert.Equal(Rgb.Black, dithered[0]);
        Assert.Contains(dithered, c => c.R == 1);
        Assert.Contains(dithered, c => c.R == 2);
        // Dithering breaks up flat quantized steps by diffusing sub-step error across neighbors.
        Assert.NotEqual(undithered, dithered);
    }

    [Fact]
    public void SpatialBlend_SmoothsNeighborsInOkLabWithoutChangingUniformColors()
    {
        var uniform = new Vector3[] { new(0.4f, 0.2f, 0.1f), new(0.4f, 0.2f, 0.1f), new(0.4f, 0.2f, 0.1f) };
        var expected = uniform.ToArray();
        ColorProcessor.SpatialBlend(uniform, 0, uniform.Length, 1.0f);
        for (var i = 0; i < uniform.Length; i++)
        {
            Assert.True(Vector3.Distance(expected[i], uniform[i]) < 1e-4f);
        }

        // An isolated bright impulse in the middle spreads gently to its neighbors.
        var spike = new Vector3[] { Vector3.Zero, Vector3.One, Vector3.Zero };
        ColorProcessor.SpatialBlend(spike, 0, spike.Length, 1.0f);
        Assert.True(spike[0].X > 0f && spike[2].X > 0f);
        Assert.True(spike[1].X < 1f && spike[1].X > spike[0].X);
    }

    [Fact]
    public void ColorSettings_NewPropertiesHaveExpectedDefaultsAndClone()
    {
        var defaults = new ColorSettings();
        Assert.Equal(0.35f, defaults.ChromaWeight);
        Assert.Equal(0.25f, defaults.SpatialBlend);
        Assert.Equal(0.02f, defaults.EdgeInset);
        Assert.True(defaults.EyeComfortDamping);

        defaults.ChromaWeight = 0.8f;
        defaults.SpatialBlend = 0.5f;
        defaults.EdgeInset = 0.05f;
        defaults.EyeComfortDamping = false;
        var clone = defaults.Clone();
        Assert.Equal(0.8f, clone.ChromaWeight);
        Assert.Equal(0.5f, clone.SpatialBlend);
        Assert.Equal(0.05f, clone.EdgeInset);
        Assert.False(clone.EyeComfortDamping);
    }

    [Fact]
    public void ColorSettings_ResetAdvancedDefaults_ResetsOnlyAdvancedFieldsAndPreservesLiveSyncFields()
    {
        var defaults = new ColorSettings();
        var settings = new ColorSettings
        {
            // Live sync fields (must be preserved)
            SyncMode = SyncMode.All,
            Brightness = 0.65,
            RelativeBrightness = 0.45f,
            Saturation = 1.75,
            SmoothingMs = 240,
            Transition = TransitionStyle.Blend,
            BlendDeadband = 0.08f,

            // Advanced tuning fields (must be reset)
            Gamma = 2.1,
            BlackThreshold = 42,
            MinBrightness = 0.18f,
            FastChangeThreshold = 55,
            ChromaWeight = 0.85f,
            SpatialBlend = 0.70f,
            EdgeInset = 0.08f,
            AdaptiveSmoothing = false,
            EyeComfortDamping = false,
        };

        settings.ResetAdvancedDefaults();

        // Advanced tuning fields restored to defaults.
        Assert.Equal(defaults.Gamma, settings.Gamma);
        Assert.Equal(defaults.BlackThreshold, settings.BlackThreshold);
        Assert.Equal(defaults.MinBrightness, settings.MinBrightness);
        Assert.Equal(defaults.FastChangeThreshold, settings.FastChangeThreshold);
        Assert.Equal(defaults.ChromaWeight, settings.ChromaWeight);
        Assert.Equal(defaults.SpatialBlend, settings.SpatialBlend);
        Assert.Equal(defaults.EdgeInset, settings.EdgeInset);
        Assert.Equal(defaults.AdaptiveSmoothing, settings.AdaptiveSmoothing);
        Assert.Equal(defaults.EyeComfortDamping, settings.EyeComfortDamping);

        // Live sync fields remain intact.
        Assert.Equal(SyncMode.All, settings.SyncMode);
        Assert.Equal(0.65, settings.Brightness);
        Assert.Equal(0.45f, settings.RelativeBrightness);
        Assert.Equal(1.75, settings.Saturation);
        Assert.Equal(240, settings.SmoothingMs);
        Assert.Equal(TransitionStyle.Blend, settings.Transition);
        Assert.Equal(0.08f, settings.BlendDeadband);

        // JSON serialization stays compatible.
        var json = System.Text.Json.JsonSerializer.Serialize(settings);
        var roundTripped = System.Text.Json.JsonSerializer.Deserialize<ColorSettings>(json);
        Assert.NotNull(roundTripped);
        Assert.Equal(settings.Gamma, roundTripped.Gamma);
        Assert.Equal(settings.Saturation, roundTripped.Saturation);
        Assert.Equal(settings.BlendDeadband, roundTripped.BlendDeadband);
    }

    [Fact]
    public void SyncPresets_ApplyAndDetectAllPresetsAndCustom()
    {
        Assert.Equal(4, SyncPresets.All.Count);

        foreach (var preset in SyncPresets.All)
        {
            var settings = new ColorSettings();
            SyncPresets.Apply(settings, preset.Kind);
            Assert.Equal(preset.Kind, SyncPresets.Detect(settings));
        }

        var custom = new ColorSettings();
        SyncPresets.Apply(custom, SyncPresetKind.Movie);
        custom.Saturation = 1.99;
        Assert.Equal(SyncPresetKind.Custom, SyncPresets.Detect(custom));

        // Applying Custom is a no-op.
        SyncPresets.Apply(custom, SyncPresetKind.Custom);
        Assert.Equal(1.99, custom.Saturation);
    }

    [Fact]
    public void SyncPresets_Detect_AllocatesZeroBytesPerCall()
    {
        var samples = new ColorSettings[SyncPresets.All.Count + 1];
        for (var i = 0; i < SyncPresets.All.Count; i++)
        {
            var settings = new ColorSettings();
            SyncPresets.Apply(settings, SyncPresets.All[i].Kind);
            samples[i] = settings;
        }

        var custom = new ColorSettings();
        SyncPresets.Apply(custom, SyncPresetKind.Movie);
        custom.Saturation = 1.77;
        samples[^1] = custom;

        // Warm up JIT and static type initialization.
        foreach (var sample in samples)
        {
            _ = SyncPresets.Detect(sample);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        SyncPresetKind last = SyncPresetKind.Custom;
        for (var i = 0; i < 750; i++)
        {
            last = SyncPresets.Detect(samples[i % samples.Length]);
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(SyncPresetKind.Custom, last);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void Correct_PureBlueAtDefaultSaturation_HasZeroGreenChannel()
    {
        var blue = new Rgb(0, 0, 255);
        var blueLinear = new Vector3((float)Srgb.ToLinear(blue.R), (float)Srgb.ToLinear(blue.G), (float)Srgb.ToLinear(blue.B));
        var result = ColorProcessor.CorrectLinear(
            blueLinear,
            ColorProcessor.SoftKneeBlackScale((double)blue.Max, 0),
            saturation: 1.25f,
            gamma: 1.0f,
            Vector3.One,
            0f);

        Assert.Equal(0f, result.X, 4);
        Assert.Equal(0f, result.Y, 4);
        Assert.Equal(1f, result.Z, 4);
    }

    [Fact]
    public void SpatialBlend_PureBlueGradient_KeepsGreenChannelZero()
    {
        var segments = new Vector3[]
        {
            new(0f, 0f, (float)Srgb.ToLinear(255)),
            new(0f, 0f, (float)Srgb.ToLinear(180)),
            new(0f, 0f, (float)Srgb.ToLinear(128)),
        };

        ColorProcessor.SpatialBlend(segments, 0, segments.Length, strength: 0.25f);

        for (var i = 0; i < segments.Length; i++)
        {
            var gByte = (int)MathF.Round((float)Srgb.FromLinearUnit(segments[i].Y) * 255f);
            Assert.True(gByte == 0, $"Segment {i} injected green channel: linear={segments[i]}, gByte={gByte}");
            Assert.True(segments[i].Z > 0f, $"Segment {i} lost blue channel: linear={segments[i]}");
        }
    }

    [Fact]
    public void BlendMode_FadePureBlueToBlack_KeepsGreenZeroOnEveryFrame()
    {
        var processor = new ColorProcessor();
        var settings = new ColorSettings
        {
            Transition = TransitionStyle.Blend,
            SmoothingMs = 200,
            Saturation = 1.25,
            Gamma = 1.0,
            Brightness = 1.0,
            BlackThreshold = 0,
            SpatialBlend = 0f,
            EyeComfortDamping = false,
        };

        var blue = new Rgb[] { new(0, 0, 255) };
        var black = new Rgb[] { new(0, 0, 0) };
        var output = new Rgb[1];

        // Prime processor with pure blue.
        processor.Process(blue, output, settings, DeviceColorAdjust.Neutral, 1.0 / 60.0);
        Assert.Equal(new Rgb(0, 0, 255), output[0]);

        // Fade to black across 120 frames at 60 FPS; frame 1 and every intermediate frame must have G == 0.
        var sawIntermediate = false;
        for (var frame = 1; frame <= 120; frame++)
        {
            processor.Process(black, output, settings, DeviceColorAdjust.Neutral, 1.0 / 60.0);
            Assert.True(output[0].G == 0, $"Frame {frame} injected green: {output[0]}");
            Assert.True(output[0].R == 0, $"Frame {frame} injected red: {output[0]}");
            if (output[0].B is > 0 and < 255)
            {
                sawIntermediate = true;
            }
        }

        Assert.True(sawIntermediate, "Expected intermediate blue fade frames between #0000FF and #000000.");
        Assert.Equal(Rgb.Black, output[0]);
    }

    [Fact]
    public void Correct_AllPrimariesAndSecondaries_StayWithinOneSrgbStepUnderSaturation()
    {
        var primariesAndSecondaries = new Rgb[]
        {
            new(255, 0, 0),     // Red
            new(0, 255, 0),     // Green
            new(0, 0, 255),     // Blue
            new(0, 255, 255),   // Cyan
            new(255, 0, 255),   // Magenta
            new(255, 255, 0),   // Yellow
        };

        var saturations = new[] { 1.0f, 1.15f, 1.25f, 1.35f, 1.5f, 2.0f };

        foreach (var color in primariesAndSecondaries)
        {
            foreach (var sat in saturations)
            {
                var linear = new Vector3((float)Srgb.ToLinear(color.R), (float)Srgb.ToLinear(color.G), (float)Srgb.ToLinear(color.B));
                var blackScale = ColorProcessor.SoftKneeBlackScale((double)color.Max, 0);
                var corrected = ColorProcessor.CorrectLinear(linear, blackScale, saturation: sat, gamma: 1.0f, Vector3.One, 0f);
                var r = (int)MathF.Round(corrected.X * 255f);
                var g = (int)MathF.Round(corrected.Y * 255f);
                var b = (int)MathF.Round(corrected.Z * 255f);

                Assert.True(
                    Math.Abs(r - color.R) <= 1 && Math.Abs(g - color.G) <= 1 && Math.Abs(b - color.B) <= 1,
                    $"Color {color} shifted at saturation {sat}: got ({r}, {g}, {b}) from {corrected}");
            }
        }
    }

    [Fact]
    public void OkLab_ToLinearGamut_ExhaustiveBoundaryPreservesHueLightnessAndEndpoints()
    {
        // Near-zero chroma returns neutral grey (L^3, L^3, L^3) without NaN/division by zero.
        var nearNeutral = OkLab.ToLinearGamut(new Vector3(0.5f, 1e-8f, -1e-8f));
        Assert.Equal(0.125f, nearNeutral.X, 4);
        Assert.Equal(0.125f, nearNeutral.Y, 4);
        Assert.Equal(0.125f, nearNeutral.Z, 4);

        // Exhaustive sweep across 72 hue angles (5° steps) and lightness levels below and above L_cusp.
        var lightnesses = new[] { 0.15f, 0.35f, 0.50f, 0.70f, 0.85f, 0.95f };
        for (var deg = 0; deg < 360; deg += 5)
        {
            var rad = deg * (MathF.PI / 180f);
            var cos = MathF.Cos(rad);
            var sin = MathF.Sin(rad);

            foreach (var l in lightnesses)
            {
                // Push chroma far outside sRGB gamut to exercise both lower and upper boundary branches.
                var outOfGamut = new Vector3(l, 0.5f * cos, 0.5f * sin);
                var linear = OkLab.ToLinearGamut(outOfGamut);

                Assert.True(float.IsFinite(linear.X) && float.IsFinite(linear.Y) && float.IsFinite(linear.Z));
                Assert.InRange(linear.X, 0f, 1f);
                Assert.InRange(linear.Y, 0f, 1f);
                Assert.InRange(linear.Z, 0f, 1f);

                // Must lie on the gamut boundary (at least one channel near 0 or 1).
                var minCh = MathF.Min(linear.X, MathF.Min(linear.Y, linear.Z));
                var maxCh = MathF.Max(linear.X, MathF.Max(linear.Y, linear.Z));
                Assert.True(
                    minCh <= 1e-3f || maxCh >= 1f - 1e-3f,
                    $"Projected color not on boundary for L={l}, deg={deg}: linear={linear}");

                // Must preserve lightness and hue angle.
                var projectedLab = OkLab.FromLinear(linear);
                Assert.InRange(MathF.Abs(projectedLab.X - l), 0f, 0.005f);

                var actualHue = MathF.Atan2(projectedLab.Z, projectedLab.Y);
                var hueDiff = MathF.Abs(MathF.Atan2(MathF.Sin(actualHue - rad), MathF.Cos(actualHue - rad)));
                Assert.True(
                    hueDiff < 0.01f,
                    $"Hue shifted for L={l}, deg={deg}: expected={rad:F4}, actual={actualHue:F4}, diff={hueDiff:F4}");
            }
        }
    }

    [Fact]
    public void Srgb_FloatUnitOverloads_MatchDoubleAndPreserveEdges()
    {
        // Exact endpoints and invalid inputs.
        Assert.Equal(0f, Srgb.ToLinearUnit(0f));
        Assert.Equal(0f, Srgb.ToLinearUnit(-0.5f));
        Assert.Equal(0f, Srgb.ToLinearUnit(float.NaN));
        Assert.Equal(1f, Srgb.ToLinearUnit(1f));

        Assert.Equal(0f, Srgb.FromLinearUnit(0f));
        Assert.Equal(0f, Srgb.FromLinearUnit(-0.5f));
        Assert.Equal(0f, Srgb.FromLinearUnit(float.NaN));
        Assert.Equal(1f, Srgb.FromLinearUnit(1f));
        Assert.Equal(1f, Srgb.FromLinearUnit(2.5f));

        // Exact linear segments near black (preserves sub-8-bit precision for spatial dithering).
        foreach (var darkSrgb in new[] { 1e-5f, 0.001f, 0.02f, 0.04045f })
        {
            Assert.Equal(darkSrgb / 12.92f, Srgb.ToLinearUnit(darkSrgb));
        }

        foreach (var darkLin in new[] { 1e-6f, 0.00045f, 0.0015f, 0.0031308f })
        {
            Assert.Equal(12.92f * darkLin, Srgb.FromLinearUnit(darkLin));
        }

        // Gains above 1.0f must not be clamped.
        foreach (var gain in new[] { 1.1f, 1.5f, 2.0f, 4.0f })
        {
            var expected = (float)Srgb.ToLinearUnit((double)gain);
            var actual = Srgb.ToLinearUnit(gain);
            Assert.True(actual > 1f, $"Expected > 1 for gain {gain}, got {actual}");
            Assert.InRange(MathF.Abs(actual - expected), 0f, 1e-5f * expected);
        }

        // Dense sweep across [0, 1].
        for (var i = 0; i <= 1000; i++)
        {
            var v = i / 1000f;
            var expectedLin = (float)Srgb.ToLinearUnit((double)v);
            var actualLin = Srgb.ToLinearUnit(v);
            Assert.InRange(MathF.Abs(actualLin - expectedLin), 0f, 1e-6f);

            var expectedSrgb = (float)Srgb.FromLinearUnit((double)v);
            var actualSrgb = Srgb.FromLinearUnit(v);
            Assert.InRange(MathF.Abs(actualSrgb - expectedSrgb), 0f, 1e-6f);
        }
    }

    [Fact]
    public void CriticallyDampedBlend_EqualYZOmega_MatchesIndependentAxes()
    {
        var state = new Vector3(0.2f, -0.15f, 0.12f);
        var vel = new Vector3(0.4f, -0.3f, 0.25f);
        var target = new Vector3(0.85f, 0.18f, -0.09f);
        const float dt = 1f / 60f;
        const float omegaX = 6.5f;
        const float omegaAb = 11.2f;

        CriticallyDampedBlend.Step(ref state, ref vel, target, dt, new Vector3(omegaX, omegaAb, omegaAb), clampToUnit: false);

        // Compare against stepping each axis independently via the scalar overload.
        var sx = new Vector3(0.2f, 0f, 0f);
        var vx = new Vector3(0.4f, 0f, 0f);
        CriticallyDampedBlend.Step(ref sx, ref vx, new Vector3(0.85f, 0f, 0f), dt, omegaX, clampToUnit: false);

        var syz = new Vector3(0f, -0.15f, 0.12f);
        var vyz = new Vector3(0f, -0.3f, 0.25f);
        CriticallyDampedBlend.Step(ref syz, ref vyz, new Vector3(0f, 0.18f, -0.09f), dt, omegaAb, clampToUnit: false);

        Assert.Equal(sx.X, state.X, 6);
        Assert.Equal(syz.Y, state.Y, 6);
        Assert.Equal(syz.Z, state.Z, 6);
        Assert.Equal(vx.X, vel.X, 6);
        Assert.Equal(vyz.Y, vel.Y, 6);
        Assert.Equal(vyz.Z, vel.Z, 6);
    }

    [Fact]
    public void ProcessLinear_OptimizedMatchesReference_AcrossPresetsAndWhiteBalance()
    {
        var movie = new ColorSettings();
        SyncPresets.Apply(movie, SyncPresetKind.Movie);

        var movieDimmed = movie.Clone();
        movieDimmed.Brightness = 0.7;

        var responsive = new ColorSettings
        {
            Transition = TransitionStyle.Responsive,
            AdaptiveSmoothing = true,
            SmoothingMs = 90,
            Saturation = 1.25,
            Gamma = 1.2,
            RelativeBrightness = 0.25f,
            BlackThreshold = 10,
            MinBrightness = 0f,
        };

        var ambient = new ColorSettings
        {
            Saturation = 1.0,
            Gamma = 1.0,
            Brightness = 1.0,
            BlackThreshold = 0,
            MinBrightness = 0f,
            RelativeBrightness = 0f,
            Transition = TransitionStyle.Blend,
            SmoothingMs = 180,
            BlendDeadband = 0f,
            EyeComfortDamping = false,
        };

        var warmAdjust = new DeviceColorAdjust(1.0, 1.0, 0.95, 0.85, 3500, 1.0f, 0.0f);
        var presets = new (string Name, ColorSettings Settings)[]
        {
            ("Movie", movie),
            ("MovieDimmed", movieDimmed),
            ("Responsive", responsive),
            ("Ambient", ambient),
        };
        var adjusts = new (string Name, DeviceColorAdjust Adjust)[]
        {
            ("Neutral", DeviceColorAdjust.Neutral),
            ("Warm3500K", warmAdjust),
        };

        const int segments = 32;
        const double dt = 1.0 / 60.0;
        var frames = BuildParityTrajectory(segments);

        foreach (var (presetName, settings) in presets)
        {
            foreach (var (adjustName, adjust) in adjusts)
            {
                var optimized = new ColorProcessor();
                var reference = new ReferenceColorProcessor();
                var optOut = new Rgb[segments];
                var refOut = new Rgb[segments];

                for (var f = 0; f < frames.Length; f++)
                {
                    optimized.ProcessLinear(frames[f], optOut, settings, adjust, dt, spatialDither: false);
                    reference.ProcessLinear(frames[f], refOut, settings, adjust, dt);

                    for (var i = 0; i < segments; i++)
                    {
                        var dr = Math.Abs(optOut[i].R - refOut[i].R);
                        var dg = Math.Abs(optOut[i].G - refOut[i].G);
                        var db = Math.Abs(optOut[i].B - refOut[i].B);
                        Assert.True(
                            dr <= 1 && dg <= 1 && db <= 1,
                            $"{presetName}/{adjustName} frame {f} seg {i}: opt={optOut[i]} ref={refOut[i]} (delta={dr},{dg},{db})");
                    }
                }

                // After trailing stationary frames, both processors must report identical settlement.
                Assert.Equal(reference.IsSettled, optimized.IsSettled);
            }
        }
    }

    private static Vector3[][] BuildParityTrajectory(int segments)
    {
        var rng = new Random(1337);
        var frames = new Vector3[75][];

        // Frame 0: dark / knee / midtone / primary mix.
        frames[0] = new Vector3[segments];
        for (var i = 0; i < segments; i++)
        {
            frames[0][i] = i switch
            {
                0 => Vector3.Zero,
                1 => new Vector3(0.0005f, 0.0005f, 0.0005f),
                2 => new Vector3(0.004f, 0.002f, 0.001f),
                3 => new Vector3(0.01f, 0.01f, 0.01f),
                4 => new Vector3(1f, 0f, 0f),
                5 => new Vector3(0f, 1f, 0f),
                6 => new Vector3(0f, 0f, 1f),
                _ => new Vector3((float)rng.NextDouble() * 0.25f, (float)rng.NextDouble() * 0.25f, (float)rng.NextDouble() * 0.25f),
            };
        }

        // Frames 1..10: sudden bright flash (exercises EyeComfortDamping upward luminance spike).
        for (var f = 1; f <= 10; f++)
        {
            frames[f] = new Vector3[segments];
            for (var i = 0; i < segments; i++)
            {
                frames[f][i] = new Vector3(0.95f, 0.85f, 0.75f);
            }
        }

        // Frames 11..25: drop to saturated dim colours then fade toward neutral dark (exercises EyeComfortDamping chroma coupling).
        for (var f = 11; f <= 25; f++)
        {
            frames[f] = new Vector3[segments];
            var t = (f - 11) / 14f;
            for (var i = 0; i < segments; i++)
            {
                var r = ((1f - t) * 0.9f) + (t * 0.02f);
                var g = ((1f - t) * 0.1f) + (t * 0.02f);
                var b = ((1f - t) * 0.05f) + (t * 0.02f);
                frames[f][i] = new Vector3(r, g, b);
            }
        }

        // Frames 26..40: tiny gradual pan (exercises leaky deadband while moving).
        for (var f = 26; f <= 40; f++)
        {
            frames[f] = new Vector3[segments];
            var delta = (f - 25) * 0.002f;
            for (var i = 0; i < segments; i++)
            {
                frames[f][i] = new Vector3(0.15f + delta, 0.25f + (delta * 0.5f), 0.35f - (delta * 0.3f));
            }
        }

        // Frames 41..74: hold steady to verify exact arrival and settlement parity.
        for (var f = 41; f < frames.Length; f++)
        {
            frames[f] = frames[40];
        }

        return frames;
    }

    /// <summary>
    /// Unoptimized reference implementation of ColorProcessor.ProcessLinear using double-precision Srgb
    /// round-trips and direct decoupled-ratio Blend / OKLab One-Euro math, used for 0-1 LSB regression parity verification.
    /// </summary>
    private sealed class ReferenceColorProcessor
    {
        private Vector3[] _state = [];
        private Vector3[] _dxState = [];
        private Vector3[] _respLab = [];
        private bool[] _hasState = [];
        private bool[] _hasRespLab = [];
        private float[] _bL = [], _bLc = [], _bA = [], _bB = [], _bC = [];
        private float[] _vL = [], _vLc = [], _vA = [], _vB = [], _vC = [];
        private Vector3[] _committed = [];
        private Vector3[] _committedLab = [];
        private bool[] _hasLab = [];
        private bool[] _blendMoving = [];
        private bool _wasBlend;

        public bool IsSettled { get; private set; }

        public void ProcessLinear(ReadOnlySpan<Vector3> linearInput, Span<Rgb> output, ColorSettings settings, DeviceColorAdjust adjust, double dtSeconds)
        {
            if (_state.Length != linearInput.Length)
            {
                _state = new Vector3[linearInput.Length];
                _dxState = new Vector3[linearInput.Length];
                _respLab = new Vector3[linearInput.Length];
                _hasState = new bool[linearInput.Length];
                _hasRespLab = new bool[linearInput.Length];
                _bL = new float[linearInput.Length];
                _bLc = new float[linearInput.Length];
                _bA = new float[linearInput.Length];
                _bB = new float[linearInput.Length];
                _bC = new float[linearInput.Length];
                _vL = new float[linearInput.Length];
                _vLc = new float[linearInput.Length];
                _vA = new float[linearInput.Length];
                _vB = new float[linearInput.Length];
                _vC = new float[linearInput.Length];
                _committed = new Vector3[linearInput.Length];
                _committedLab = new Vector3[linearInput.Length];
                _hasLab = new bool[linearInput.Length];
                _blendMoving = new bool[linearInput.Length];
                IsSettled = false;
            }

            var globalGamma = double.IsFinite(settings.Gamma) ? Math.Clamp(settings.Gamma, 0.2, 5.0) : 1.0;
            var deviceGamma = float.IsFinite(adjust.Gamma) && adjust.Gamma > 0f ? Math.Clamp(adjust.Gamma, 0.5f, 3.0f) : 1.0f;
            var effectiveGamma = (float)Math.Clamp(globalGamma * deviceGamma, 0.2, 6.0);
            var saturation = (float)(double.IsFinite(settings.Saturation) ? Math.Clamp(settings.Saturation, 0.0, 4.0) : 1.0);
            var vibrance = float.IsFinite(settings.Vibrance) ? Math.Clamp(settings.Vibrance, 0f, 1f) : 0f;
            var rawBrightness = settings.Brightness * adjust.Brightness;
            var brightness = (float)(double.IsFinite(rawBrightness) ? Math.Clamp(rawBrightness, 0.0, 1.0) : 1.0);
            var minBrightness = float.IsFinite(settings.MinBrightness) ? Math.Clamp(settings.MinBrightness, 0f, 0.25f) : 0f;
            var effectiveFloor = brightness > 0f ? MathF.Min(minBrightness, brightness) : 0f;
            var effectiveRelativeBrightness = ColorProcessor.CombineRelativeBrightness(settings.RelativeBrightness, adjust.RelativeBrightness);

            var kelvin = adjust.ColorTemperatureK > 0
                ? Math.Clamp(adjust.ColorTemperatureK, ColorTemperature.MinKelvin, ColorTemperature.MaxKelvin)
                : ColorTemperature.NeutralKelvin;
            var kelvinGains = ColorTemperature.ToRgbGains(kelvin);
            var wbSrgb = new Vector3(
                kelvinGains.X * (float)Math.Clamp(adjust.RedGain, 0.0, 4.0),
                kelvinGains.Y * (float)Math.Clamp(adjust.GreenGain, 0.0, 4.0),
                kelvinGains.Z * (float)Math.Clamp(adjust.BlueGain, 0.0, 4.0));
            var wbLinear = new Vector3(
                (float)Srgb.ToLinearUnit((double)wbSrgb.X),
                (float)Srgb.ToLinearUnit((double)wbSrgb.Y),
                (float)Srgb.ToLinearUnit((double)wbSrgb.Z));

            var wbClamped = Vector3.Clamp(wbSrgb, Vector3.Zero, Vector3.One);
            var floorTint = wbClamped * effectiveFloor;
            var scaleX = MathF.Min(brightness * wbClamped.X, 1f);
            var scaleY = MathF.Min(brightness * wbClamped.Y, 1f);
            var scaleZ = MathF.Min(brightness * wbClamped.Z, 1f);

            var tau = double.IsFinite(settings.SmoothingMs) ? settings.SmoothingMs / 1000.0 : 0.0;
            var smoothingEnabled = tau > 0 && dtSeconds > 0 && double.IsFinite(dtSeconds);
            var emaAlpha = smoothingEnabled ? (float)(1.0 - Math.Exp(-dtSeconds / tau)) : 1f;
            var minCutoffHz = smoothingEnabled ? OneEuroFilter.MinCutoffFromTau((float)tau) : float.PositiveInfinity;
            var velocityScale = brightness > 1e-4f ? 1f / brightness : 1f;
            var okLabVelScale = velocityScale;
            var fastThreshold = Math.Clamp(settings.FastChangeThreshold, 1, 256) / 255f;
            var blend = settings.Transition == TransitionStyle.Blend;
            var blendOmega = smoothingEnabled ? CriticallyDampedBlend.OmegaFromTau((float)tau) : float.PositiveInfinity;
            var deadband = float.IsFinite(settings.BlendDeadband) ? Math.Clamp(settings.BlendDeadband, 0f, ColorSettings.MaxBlendDeadband) : 0f;
            if (blend != _wasBlend)
            {
                Array.Clear(_dxState);
                Array.Clear(_hasRespLab);
                Array.Clear(_hasLab);
                Array.Clear(_blendMoving);
                _wasBlend = blend;
            }

            var allSettled = true;
            for (var i = 0; i < linearInput.Length; i++)
            {
                var lin = Vector3.Clamp(linearInput[i], Vector3.Zero, Vector3.One);
                var maxLin = MathF.Max(lin.X, MathF.Max(lin.Y, lin.Z));
                var maxSrgb255 = Srgb.FromLinearUnit((double)maxLin) * 255.0;
                var blackScale = ColorProcessor.SoftKneeBlackScale(maxSrgb255, settings.BlackThreshold);
                var corrected = blackScale > 0.0
                    ? ReferenceCorrectLinear(lin, blackScale, saturation, vibrance, effectiveGamma, wbLinear, effectiveRelativeBrightness)
                    : Vector3.Zero;
                var target = corrected * brightness;

                if (effectiveFloor > 0f)
                {
                    var maxC = MathF.Max(target.X, MathF.Max(target.Y, target.Z));
                    if (maxC < effectiveFloor)
                    {
                        target = maxC <= 1e-6f ? floorTint : Vector3.Lerp(floorTint, target * (effectiveFloor / maxC), maxC / effectiveFloor);
                    }
                }

                target = Vector3.Clamp(target, Vector3.Zero, Vector3.One);
                var snapped = false;
                var settleTarget = target;

                if (!_hasState[i] || !smoothingEnabled)
                {
                    _state[i] = target;
                    _dxState[i] = Vector3.Zero;
                    _hasState[i] = true;
                    _hasRespLab[i] = false;
                    _hasLab[i] = false;
                    _blendMoving[i] = false;
                    snapped = true;
                }
                else if (blend)
                {
                    settleTarget = ReferenceBlendStep(i, target, deadband, (float)dtSeconds, blendOmega, settings.EyeComfortDamping);
                }
                else
                {
                    var delta = target - _state[i];
                    var maxNormDelta = MathF.Max(
                        scaleX > 1e-4f ? MathF.Abs(delta.X) / scaleX : 0f,
                        MathF.Max(scaleY > 1e-4f ? MathF.Abs(delta.Y) / scaleY : 0f, scaleZ > 1e-4f ? MathF.Abs(delta.Z) / scaleZ : 0f));

                    if (maxNormDelta >= fastThreshold)
                    {
                        _state[i] = target;
                        _dxState[i] = Vector3.Zero;
                        _hasRespLab[i] = false;
                        snapped = true;
                    }
                    else if (settings.AdaptiveSmoothing)
                    {
                        if (!_hasRespLab[i])
                        {
                            _respLab[i] = OkLab.FromSrgb(_state[i]);
                            _dxState[i] = Vector3.Zero;
                            _hasRespLab[i] = true;
                        }

                        var targetLab = OkLab.FromSrgb(target);
                        OneEuroFilter.StepOkLab(ref _respLab[i], ref _dxState[i], targetLab, (float)dtSeconds, minCutoffHz, OneEuroFilter.DefaultOkLabBeta * okLabVelScale);
                        if (OkLab.Distance(_respLab[i], targetLab) < 2e-4f && _dxState[i].LengthSquared() < 1e-6f)
                        {
                            _respLab[i] = targetLab;
                            _dxState[i] = Vector3.Zero;
                            _state[i] = target;
                        }
                        else
                        {
                            _state[i] = OkLab.ToSrgb(_respLab[i]);
                        }
                    }
                    else
                    {
                        _state[i] += delta * emaAlpha;
                        _dxState[i] = Vector3.Zero;
                    }
                }

                var s = _state[i];
                var quantized = Rgb.FromUnit(s.X, s.Y, s.Z);
                output[i] = quantized;

                if (!snapped && allSettled)
                {
                    var rem = settleTarget - s;
                    if (blend)
                    {
                        var velSq = (_vL[i] * _vL[i]) + (_vLc[i] * _vLc[i]) + (_vA[i] * _vA[i]) + (_vB[i] * _vB[i]) + (_vC[i] * _vC[i]);
                        var converged = velSq < 1e-8f && (rem.X * rem.X) < 1e-8f && (rem.Y * rem.Y) < 1e-8f && (rem.Z * rem.Z) < 1e-8f;
                        if (!converged || quantized != Rgb.FromUnit(settleTarget.X, settleTarget.Y, settleTarget.Z))
                        {
                            allSettled = false;
                        }
                    }
                    else
                    {
                        var dx = _dxState[i];
                        var converged = (rem.X * rem.X) + (dx.X * dx.X) < 1e-8f &&
                                        (rem.Y * rem.Y) + (dx.Y * dx.Y) < 1e-8f &&
                                        (rem.Z * rem.Z) + (dx.Z * dx.Z) < 1e-8f;
                        if (!converged || quantized != Rgb.FromUnit(settleTarget.X, settleTarget.Y, settleTarget.Z))
                        {
                            allSettled = false;
                        }
                    }
                }
            }

            IsSettled = allSettled;
        }

        private static Vector3 ReferenceCorrectLinear(Vector3 linearRgb, double blackScale, float saturation, float vibrance, float gamma, Vector3 whiteBalanceLinear, float relativeBrightness)
        {
            var rgb = Vector3.Clamp(linearRgb, Vector3.Zero, Vector3.One) * (float)blackScale;
            if (saturation < 1f - 1e-5f)
            {
                var luma = (0.2126f * rgb.X) + (0.7152f * rgb.Y) + (0.0722f * rgb.Z);
                rgb = Vector3.Clamp(new Vector3(luma + ((rgb.X - luma) * saturation), luma + ((rgb.Y - luma) * saturation), luma + ((rgb.Z - luma) * saturation)), Vector3.Zero, Vector3.One);
            }

            var chromaBoost = 0.60f * vibrance;
            if (saturation > 1f + 1e-5f || (chromaBoost > 1e-5f && saturation > 1e-5f))
            {
                var maxCh = MathF.Max(rgb.X, MathF.Max(rgb.Y, rgb.Z));
                var minCh = MathF.Min(rgb.X, MathF.Min(rgb.Y, rgb.Z));
                if (maxCh - minCh > 1e-6f)
                {
                    var lab = OkLab.FromLinear(rgb);
                    var ch = MathF.Sqrt((lab.Y * lab.Y) + (lab.Z * lab.Z));
                    if (ch > 1e-4f)
                    {
                        var t = Math.Clamp((ch - 0.015f) / 0.035f, 0f, 1f);
                        var ss = t * t * (3f - (2f * t));
                        var q = MathF.Max(1f, saturation) * (1f + (ss * chromaBoost));
                        if (q > 1f + 1e-5f)
                        {
                            var cMax = OkLab.FindMaxChroma(lab.X, lab.Y / ch, lab.Z / ch);
                            if (cMax > 1e-5f)
                            {
                                var r = MathF.Min(1f, ch / cMax);
                                var rOut = (q * r) / (1f + ((q - 1f) * r));
                                var scale = (rOut * cMax) / ch;
                                rgb = OkLab.ToLinearGamut(new Vector3(lab.X, lab.Y * scale, lab.Z * scale));
                            }
                        }
                    }
                }
            }

            var c = new Vector3((float)Srgb.FromLinearUnit((double)rgb.X), (float)Srgb.FromLinearUnit((double)rgb.Y), (float)Srgb.FromLinearUnit((double)rgb.Z));
            var srgbPre = MathF.Max(c.X, MathF.Max(c.Y, c.Z));
            if (MathF.Abs(gamma - 1f) > 0.001f)
            {
                c = new Vector3(MathF.Pow(c.X, gamma), MathF.Pow(c.Y, gamma), MathF.Pow(c.Z, gamma));
            }

            var boost = float.IsFinite(relativeBrightness) ? Math.Clamp(relativeBrightness, 0f, 1f) : 0f;
            if (boost > 0f && srgbPre > 1e-6f)
            {
                var curMax = MathF.Max(c.X, MathF.Max(c.Y, c.Z));
                var vPost = MathF.Abs(gamma - 1f) > 0.001f ? MathF.Pow(srgbPre, gamma) : srgbPre;
                if (curMax > 1e-6f && vPost > 1e-6f)
                {
                    var t = Math.Clamp(srgbPre / 0.25f, 0f, 1f);
                    var rolloff = t * t * (3f - (2f * t));
                    var vVivid = MathF.Pow(srgbPre, 0.44f);
                    var vTarget = vPost + (boost * rolloff * (MathF.Max(vVivid, vPost) - vPost));
                    var gain = vTarget / vPost;
                    if (curMax * gain > 1f)
                    {
                        gain = 1f / curMax;
                    }

                    c = Vector3.Clamp(c * gain, Vector3.Zero, Vector3.One);
                }
            }

            if (whiteBalanceLinear != Vector3.One)
            {
                var lin = new Vector3((float)Srgb.ToLinearUnit((double)c.X), (float)Srgb.ToLinearUnit((double)c.Y), (float)Srgb.ToLinearUnit((double)c.Z));
                lin = Vector3.Clamp(lin * whiteBalanceLinear, Vector3.Zero, Vector3.One);
                c = new Vector3((float)Srgb.FromLinearUnit((double)lin.X), (float)Srgb.FromLinearUnit((double)lin.Y), (float)Srgb.FromLinearUnit((double)lin.Z));
            }

            return c;
        }

        private Vector3 ReferenceBlendStep(int i, Vector3 target, float deadband, float dt, float omega, bool eyeComfortDamping)
        {
            var targetLab = OkLab.FromLinear(new Vector3(
                (float)Srgb.ToLinearUnit((double)Math.Clamp(target.X, 0f, 1f)),
                (float)Srgb.ToLinearUnit((double)Math.Clamp(target.Y, 0f, 1f)),
                (float)Srgb.ToLinearUnit((double)Math.Clamp(target.Z, 0f, 1f))));
            if (!_hasLab[i])
            {
                var curLab = OkLab.FromLinear(new Vector3(
                    (float)Srgb.ToLinearUnit((double)Math.Clamp(_state[i].X, 0f, 1f)),
                    (float)Srgb.ToLinearUnit((double)Math.Clamp(_state[i].Y, 0f, 1f)),
                    (float)Srgb.ToLinearUnit((double)Math.Clamp(_state[i].Z, 0f, 1f))));
                _bL[i] = _bLc[i] = curLab.X;
                _bA[i] = curLab.Y;
                _bB[i] = curLab.Z;
                _bC[i] = MathF.Sqrt((curLab.Y * curLab.Y) + (curLab.Z * curLab.Z));
                _vL[i] = _vLc[i] = _vA[i] = _vB[i] = _vC[i] = 0f;
                _committed[i] = _state[i];
                _committedLab[i] = curLab;
                _hasLab[i] = true;
                _blendMoving[i] = false;
            }

            var dist = OkLab.Distance(targetLab, _committedLab[i]);
            if (!_blendMoving[i])
            {
                if (dist > deadband)
                {
                    _blendMoving[i] = true;
                    _committed[i] = target;
                    _committedLab[i] = targetLab;
                }
            }
            else
            {
                var activeDeadband = 0.25f * deadband;
                if (dist > activeDeadband)
                {
                    _committed[i] = target;
                    _committedLab[i] = targetLab;
                }
                else if (dt > 0f)
                {
                    var leak = 1f - MathF.Exp(-dt * 4f);
                    _committedLab[i] = Vector3.Lerp(_committedLab[i], targetLab, leak);
                    _committed[i] = Vector3.Lerp(_committed[i], target, leak);
                }
            }

            var committedLab = _committedLab[i];
            var targetC = MathF.Sqrt((committedLab.Y * committedLab.Y) + (committedLab.Z * committedLab.Z));
            var omegaL = omega;
            var omegaAb = omega;
            if (eyeComfortDamping && float.IsFinite(omega))
            {
                var deltaL = committedLab.X - _bL[i];
                omegaL = deltaL >= 0f ? 0.72f * omega : 0.80f * omega;
                if (deltaL > 0.35f)
                {
                    omegaL *= Math.Clamp(1f - ((deltaL - 0.35f) * 0.35f), 0.85f, 1f);
                }

                omegaAb = 1.25f * omega;
            }

            StepAxis(ref _bL[i], ref _vL[i], committedLab.X, dt, omegaL);
            StepAxis(ref _bLc[i], ref _vLc[i], committedLab.X, dt, omegaAb);
            StepAxis(ref _bA[i], ref _vA[i], committedLab.Y, dt, omegaAb);
            StepAxis(ref _bB[i], ref _vB[i], committedLab.Z, dt, omegaAb);
            StepAxis(ref _bC[i], ref _vC[i], targetC, dt, omegaAb);

            Vector3 outLab;
            var c = MathF.Sqrt((_bA[i] * _bA[i]) + (_bB[i] * _bB[i]));
            if (_bLc[i] < 1e-4f || c < 1e-6f)
            {
                outLab = new Vector3(_bL[i], 0f, 0f);
            }
            else
            {
                var rho = MathF.Min(1f, c / MathF.Max(_bC[i], c));
                var t = Math.Clamp((rho - 0.08f) / 0.22f, 0f, 1f);
                var keep = t * t * (3f - (2f * t));
                var gain = (1f + (keep * ((1f / rho) - 1f))) * (_bL[i] / _bLc[i]);
                outLab = new Vector3(_bL[i], _bA[i] * gain, _bB[i] * gain);
            }

            var velSq = (_vL[i] * _vL[i]) + (_vLc[i] * _vLc[i]) + (_vA[i] * _vA[i]) + (_vB[i] * _vB[i]) + (_vC[i] * _vC[i]);
            if (OkLab.Distance(outLab, committedLab) < 2e-4f && MathF.Abs(_bLc[i] - committedLab.X) < 2e-4f && velSq < 1e-6f)
            {
                _bL[i] = _bLc[i] = committedLab.X;
                _bA[i] = committedLab.Y;
                _bB[i] = committedLab.Z;
                _bC[i] = targetC;
                _vL[i] = _vLc[i] = _vA[i] = _vB[i] = _vC[i] = 0f;
                _state[i] = _committed[i];
                _blendMoving[i] = false;
            }
            else
            {
                var linear = OkLab.ToLinearGamut(outLab);
                _state[i] = new Vector3(
                    (float)Srgb.FromLinearUnit((double)linear.X),
                    (float)Srgb.FromLinearUnit((double)linear.Y),
                    (float)Srgb.FromLinearUnit((double)linear.Z));
            }

            return _committed[i];
        }

        private static void StepAxis(ref float state, ref float velocity, float target, float dtSeconds, float omega)
        {
            if (!float.IsFinite(omega) || omega <= 0f)
            {
                state = target;
                velocity = 0f;
                return;
            }

            var offset = state - target;
            if (MathF.Abs(offset) > 1e-7f && (-velocity / offset) > omega)
            {
                velocity = -omega * offset;
            }

            var drive = (velocity + (offset * omega)) * dtSeconds;
            var decay = MathF.Exp(-omega * dtSeconds);
            state = target + ((offset + drive) * decay);
            velocity = (velocity - (drive * omega)) * decay;
        }
    }
}

[Collection("CpuBenchmarks")]
public class ColorPipelineDeduplicationTests
{
    private static readonly DeviceColorAdjust TestAdjust = new(
        Brightness: 0.9,
        RedGain: 1.0,
        GreenGain: 0.92,
        BlueGain: 0.85,
        ColorTemperatureK: 4800,
        Gamma: 1.15f,
        RelativeBrightness: 0.35f);

    private static ColorSettings MakeSettings(TransitionStyle transition, bool adaptive, bool eyeComfort = true) => new()
    {
        Saturation = 1.3,
        Gamma = 1.2,
        Brightness = 0.85,
        BlackThreshold = 10,
        MinBrightness = 0.04f,
        RelativeBrightness = 0.25f,
        Transition = transition,
        SmoothingMs = 120,
        AdaptiveSmoothing = adaptive,
        FastChangeThreshold = 200,
        BlendDeadband = 0.01f,
        EyeComfortDamping = eyeComfort,
    };

    [Theory]
    [InlineData(TransitionStyle.Responsive, true, false, false)]
    [InlineData(TransitionStyle.Responsive, false, false, false)]
    [InlineData(TransitionStyle.Blend, true, true, false)]
    [InlineData(TransitionStyle.Blend, true, false, false)]
    [InlineData(TransitionStyle.Responsive, true, false, true)]
    [InlineData(TransitionStyle.Blend, true, true, true)]
    [InlineData(TransitionStyle.Responsive, false, false, true)]
    public void ProcessUniformLinear_MatchesFullSpanProcessLinearBitExact(
        TransitionStyle transition,
        bool adaptive,
        bool eyeComfort,
        bool spatialDither)
    {
        const int channels = 64;
        var settings = MakeSettings(transition, adaptive, eyeComfort);
        var uniformProc = new ColorProcessor();
        var fullProc = new ColorProcessor();
        var uniformOut = new Rgb[channels];
        var fullOut = new Rgb[channels];
        var fullInput = new Vector3[channels];

        Vector3[] sequence =
        [
            new(0.0005f, 0.00045f, 0.0004f), // Dim fractional level that exercises spatial dithering
            new(0.08f, 0.04f, 0.02f),
            new(0.18f, 0.09f, 0.05f),
            new(0.65f, 0.35f, 0.15f),
            new(0.66f, 0.36f, 0.16f),
            new(0.02f, 0.10f, 0.45f),
            Vector3.Zero,
        ];

        for (var step = 0; step < sequence.Length; step++)
        {
            var color = sequence[step];
            Array.Fill(fullInput, color);

            for (var frame = 0; frame < 20; frame++)
            {
                uniformProc.ProcessUniformLinear(color, uniformOut, settings, TestAdjust, 1.0 / 60.0, spatialDither);
                fullProc.ProcessLinear(fullInput, fullOut, settings, TestAdjust, 1.0 / 60.0, spatialDither);

                Assert.Equal(fullOut, uniformOut);
                Assert.Equal(fullProc.IsSettled, uniformProc.IsSettled);
            }
        }
    }

    [Theory]
    [InlineData(TransitionStyle.Responsive, true)]
    [InlineData(TransitionStyle.Responsive, false)]
    [InlineData(TransitionStyle.Blend, true)]
    public void ProcessUniformLinear_ConvergesFromPartModeWithBitExactParity(TransitionStyle transition, bool adaptive)
    {
        const int channels = 32;
        var settings = MakeSettings(transition, adaptive);
        settings.BlendDeadband = 0f;
        var uniformProc = new ColorProcessor();
        var fullProc = new ColorProcessor();
        var uniformOut = new Rgb[channels];
        var fullOut = new Rgb[channels];
        var partInput = new Vector3[channels];
        var uniformInput = new Vector3[channels];

        for (var i = 0; i < channels; i++)
        {
            var t = i / (float)(channels - 1);
            partInput[i] = new Vector3(t, 0.5f * (1f - t), 0.25f + (0.5f * t));
        }

        // Prime both processors in SyncMode.Part with distinct per-segment colours.
        for (var frame = 0; frame < 5; frame++)
        {
            uniformProc.ProcessLinear(partInput, uniformOut, settings, TestAdjust, 1.0 / 60.0, spatialDither: true);
            fullProc.ProcessLinear(partInput, fullOut, settings, TestAdjust, 1.0 / 60.0, spatialDither: true);
            Assert.Equal(fullOut, uniformOut);
        }

        // Switch to SyncMode.All (uniform target) and verify convergence frame-by-frame until settled.
        var targetColor = new Vector3(0.25f, 0.55f, 0.15f);
        Array.Fill(uniformInput, targetColor);
        var sawIntermediateDifference = false;

        for (var frame = 0; frame < 150; frame++)
        {
            uniformProc.ProcessUniformLinear(targetColor, uniformOut, settings, TestAdjust, 1.0 / 60.0, spatialDither: true);
            fullProc.ProcessLinear(uniformInput, fullOut, settings, TestAdjust, 1.0 / 60.0, spatialDither: true);

            Assert.Equal(fullOut, uniformOut);
            Assert.Equal(fullProc.IsSettled, uniformProc.IsSettled);

            if (uniformOut[0] != uniformOut[channels - 1])
            {
                sawIntermediateDifference = true;
            }
        }

        Assert.True(sawIntermediateDifference, "Expected smooth per-segment convergence before reaching uniform state.");
        Assert.True(uniformProc.IsSettled);
    }

    [Theory]
    [InlineData(TransitionStyle.Responsive, true)]
    [InlineData(TransitionStyle.Responsive, false)]
    [InlineData(TransitionStyle.Blend, true)]
    public void ProcessLinear_AfterProcessUniformLinear_BroadcastsStateForSmoothContinuity(TransitionStyle transition, bool adaptive)
    {
        const int channels = 24;
        var settings = MakeSettings(transition, adaptive);
        var proc = new ColorProcessor();
        var refProc = new ColorProcessor();
        var actualOut = new Rgb[channels];
        var refOut = new Rgb[channels];
        var uniformInput = new Vector3[channels];
        var partInput = new Vector3[channels];

        var initial = new Vector3(0.45f, 0.20f, 0.60f);
        Array.Fill(uniformInput, initial);

        // Run several uniform frames (including mid-transition so velocity / OKLab state is active).
        var second = new Vector3(0.50f, 0.30f, 0.40f);
        proc.ProcessUniformLinear(initial, actualOut, settings, TestAdjust, 1.0 / 60.0);
        refProc.ProcessLinear(uniformInput, refOut, settings, TestAdjust, 1.0 / 60.0);
        Assert.Equal(refOut, actualOut);

        Array.Fill(uniformInput, second);
        for (var frame = 0; frame < 4; frame++)
        {
            proc.ProcessUniformLinear(second, actualOut, settings, TestAdjust, 1.0 / 60.0);
            refProc.ProcessLinear(uniformInput, refOut, settings, TestAdjust, 1.0 / 60.0);
            Assert.Equal(refOut, actualOut);
        }

        // Switch to SyncMode.Part with distinct per-segment inputs.
        for (var i = 0; i < channels; i++)
        {
            var t = i / (float)(channels - 1);
            partInput[i] = new Vector3(0.15f + (0.6f * t), 0.4f, 0.7f - (0.5f * t));
        }

        for (var frame = 0; frame < 30; frame++)
        {
            proc.ProcessLinear(partInput, actualOut, settings, TestAdjust, 1.0 / 60.0);
            refProc.ProcessLinear(partInput, refOut, settings, TestAdjust, 1.0 / 60.0);

            Assert.Equal(refOut, actualOut);
            Assert.Equal(refProc.IsSettled, proc.IsSettled);
        }
    }

    [Theory]
    [InlineData(TransitionStyle.Responsive, true)]
    [InlineData(TransitionStyle.Blend, true)]
    public void ProcessLinear_WithGroupLeaders_SkipsNonLeadersAndResumesSmoothlyOnUngroup(TransitionStyle transition, bool adaptive)
    {
        const int channels = 12;
        var settings = MakeSettings(transition, adaptive);
        var groups = new List<SegmentGroup>
        {
            new() { Start = 0, Count = 4 },           // Range group: 0..3 (leader 0)
            new() { Members = [4, 7, 10] },           // Non-contiguous member group (leader 4)
        };
        var leaders = SegmentGroups.Leaders(channels, groups)!;

        var groupedProc = new ColorProcessor();
        var refProc = new ColorProcessor();
        var groupedOut = new Rgb[channels];
        var refOut = new Rgb[channels];

        // Build grouped linear input where every member has its leader's colour.
        var input1 = new Vector3[channels];
        var input2 = new Vector3[channels];
        for (var i = 0; i < channels; i++)
        {
            var l = leaders[i];
            input1[i] = new Vector3(0.1f + (0.05f * l), 0.3f, 0.8f - (0.04f * l));
            input2[i] = new Vector3(0.2f + (0.04f * l), 0.5f, 0.4f + (0.03f * l));
        }

        // Prime and step while grouped.
        groupedProc.ProcessLinear(input1, groupedOut, settings, TestAdjust, 1.0 / 60.0, spatialDither: false, leaders);
        refProc.ProcessLinear(input1, refOut, settings, TestAdjust, 1.0 / 60.0, spatialDither: false);
        Assert.Equal(refOut, groupedOut);

        for (var frame = 0; frame < 8; frame++)
        {
            groupedProc.ProcessLinear(input2, groupedOut, settings, TestAdjust, 1.0 / 60.0, spatialDither: false, leaders);
            refProc.ProcessLinear(input2, refOut, settings, TestAdjust, 1.0 / 60.0, spatialDither: false);
            Assert.Equal(refOut, groupedOut);
            Assert.Equal(refProc.IsSettled, groupedProc.IsSettled);
        }

        // Ungroup and feed distinct per-segment targets: non-leaders must resume smoothly from leader state.
        var ungroupedInput = new Vector3[channels];
        for (var i = 0; i < channels; i++)
        {
            ungroupedInput[i] = new Vector3(0.05f * i, 0.7f - (0.05f * i), 0.2f + (0.05f * i));
        }

        for (var frame = 0; frame < 25; frame++)
        {
            groupedProc.ProcessLinear(ungroupedInput, groupedOut, settings, TestAdjust, 1.0 / 60.0, spatialDither: false);
            refProc.ProcessLinear(ungroupedInput, refOut, settings, TestAdjust, 1.0 / 60.0, spatialDither: false);
            Assert.Equal(refOut, groupedOut);
            Assert.Equal(refProc.IsSettled, groupedProc.IsSettled);
        }
    }

    [Fact]
    public void ProcessLinear_GroupLeaders_HandlesForwardAndOutOfBoundsLeadersSafely()
    {
        var settings = MakeSettings(TransitionStyle.Responsive, adaptive: true);
        settings.SmoothingMs = 0;

        // Forward (non-monotonic) leader: segments 0 and 1 point to leader 2.
        var input = new Vector3[]
        {
            new(0.1f, 0.0f, 0.0f),
            new(0.0f, 0.1f, 0.0f),
            new(0.2f, 0.6f, 0.8f),
            new(0.9f, 0.2f, 0.1f),
        };
        int[] forwardLeaders = [2, 2, 2, 3];
        var output = new Rgb[4];

        var proc = new ColorProcessor();
        proc.ProcessLinear(input, output, settings, DeviceColorAdjust.Neutral, 1.0 / 60.0, spatialDither: false, forwardLeaders);

        Assert.Equal(output[2], output[0]);
        Assert.Equal(output[2], output[1]);
        Assert.NotEqual(output[2], output[3]);

        // Out-of-bounds and cyclic leaders must not throw and must process safely as self-leaders.
        int[] invalidLeaders = [-1, 99, 3, 2];
        var fallbackOut = new Rgb[4];
        var refOut = new Rgb[4];
        new ColorProcessor().ProcessLinear(input, fallbackOut, settings, DeviceColorAdjust.Neutral, 1.0 / 60.0, spatialDither: false, invalidLeaders);
        new ColorProcessor().ProcessLinear(input, refOut, settings, DeviceColorAdjust.Neutral, 1.0 / 60.0, spatialDither: false);
        Assert.Equal(refOut, fallbackOut);
    }

    [Fact]
    public void UniformAndGrouped255Segments_OutperformFullSpanProcessLinear()
    {
        const int channels = 255;
        var settings = MakeSettings(TransitionStyle.Blend, adaptive: true);

        var uniformColor = new Vector3(0.4f, 0.25f, 0.6f);
        var fullInput = new Vector3[channels];
        Array.Fill(fullInput, uniformColor);
        var output = new Rgb[channels];

        // 4 groups across 255 segments (leaders at 0, 64, 128, 192).
        var leaders = new int[channels];
        for (var i = 0; i < channels; i++)
        {
            leaders[i] = (i / 64) * 64;
        }

        var fullProc = new ColorProcessor();
        var uniformProc = new ColorProcessor();
        var groupedProc = new ColorProcessor();

        // Warmup JIT and steady-state paths.
        for (var i = 0; i < 20; i++)
        {
            fullProc.ProcessLinear(fullInput, output, settings, TestAdjust, 1.0 / 60.0, spatialDither: true);
            uniformProc.ProcessUniformLinear(uniformColor, output, settings, TestAdjust, 1.0 / 60.0, spatialDither: true);
            groupedProc.ProcessLinear(fullInput, output, settings, TestAdjust, 1.0 / 60.0, spatialDither: true, leaders);
        }

        // Measure the thread's own CPU time so preemption on a busy CI runner doesn't distort ratios.
        // Scale batch size until full-span work spans multiple Windows GetThreadTimes quanta (>= 200 ms).
        var batch = 2000;
        TimeSpan full;
        while (true)
        {
            full = MeasureCpu(batch, () => fullProc.ProcessLinear(fullInput, output, settings, TestAdjust, 1.0 / 60.0, spatialDither: true));
            if (full >= TimeSpan.FromMilliseconds(200) || batch >= 256_000)
            {
                break;
            }

            batch *= 2;
        }

        var uniform = MeasureCpu(batch, () => uniformProc.ProcessUniformLinear(uniformColor, output, settings, TestAdjust, 1.0 / 60.0, spatialDither: true));
        var grouped = MeasureCpu(batch, () => groupedProc.ProcessLinear(fullInput, output, settings, TestAdjust, 1.0 / 60.0, spatialDither: true, leaders));

        static TimeSpan MeasureCpu(int count, Action process)
        {
            var start = ThreadCpuTime.Now;
            for (var i = 0; i < count; i++)
            {
                process();
            }

            return ThreadCpuTime.Now - start;
        }

        Assert.True(full > TimeSpan.Zero, "Expected measurable full-span thread CPU time.");
        Assert.True(
            uniform < full / 4,
            $"Expected uniform 255-segment CPU time ({uniform.TotalMilliseconds:F1} ms / {batch} calls) to be >4x faster than full-span ({full.TotalMilliseconds:F1} ms).");
        Assert.True(
            grouped < full / 3,
            $"Expected grouped 255-segment CPU time ({grouped.TotalMilliseconds:F1} ms / {batch} calls) to be >3x faster than full-span ({full.TotalMilliseconds:F1} ms).");
    }
}
