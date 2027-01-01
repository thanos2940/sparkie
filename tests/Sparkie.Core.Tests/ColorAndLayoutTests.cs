using System.Numerics;
using Sparkie.Core.Capture;
using Sparkie.Core.Color;
using Sparkie.Core.Devices;
using Sparkie.Core.Layout;
using Xunit;

namespace Sparkie.Core.Tests;

public class ColorProcessorTests
{
    private static readonly ColorSettings Neutral = new() { Saturation = 1, Gamma = 1, Brightness = 1, BlackThreshold = 0, SmoothingMs = 0 };

    [Fact]
    public void NeutralSettings_PassColoursThrough()
    {
        var p = new ColorProcessor();
        var output = new Rgb[2];
        p.Process([new Rgb(10, 128, 250), Rgb.White], output, Neutral, DeviceColorAdjust.Neutral, 0.033);
        Assert.Equal(new Rgb(10, 128, 250), output[0]);
        Assert.Equal(Rgb.White, output[1]);
    }

    [Fact]
    public void BlackThreshold_TurnsDimZonesOff()
    {
        var settings = Neutral.Clone();
        settings.BlackThreshold = 20;
        var output = new Rgb[1];
        new ColorProcessor().Process([new Rgb(19, 5, 5)], output, settings, DeviceColorAdjust.Neutral, 0.033);
        Assert.Equal(Rgb.Black, output[0]);
    }

    [Fact]
    public void Saturation_PushesChannelsApartButKeepsGreysGrey()
    {
        var settings = Neutral.Clone();
        settings.Saturation = 2;
        var output = new Rgb[2];
        new ColorProcessor().Process([new Rgb(200, 100, 100), new Rgb(120, 120, 120)], output, settings, DeviceColorAdjust.Neutral, 0.033);
        Assert.True(output[0].R - output[0].G > 100);
        Assert.Equal(new Rgb(120, 120, 120), output[1]);
    }

    [Fact]
    public void DeviceGains_ScaleChannels()
    {
        var output = new Rgb[1];
        new ColorProcessor().Process([Rgb.White], output, Neutral, new DeviceColorAdjust(0.5, 1, 0.5, 0), 0.033);
        Assert.Equal(new Rgb(128, 64, 0), output[0]);
    }

    [Fact]
    public void Smoothing_ConvergesGradually_AndBigJumpsAreImmediate()
    {
        var settings = Neutral.Clone();
        settings.SmoothingMs = 100;
        settings.FastChangeThreshold = 200;
        var p = new ColorProcessor();
        var output = new Rgb[1];
        p.Process([new Rgb(0, 0, 0)], output, settings, DeviceColorAdjust.Neutral, 0.033);
        p.Process([new Rgb(100, 0, 0)], output, settings, DeviceColorAdjust.Neutral, 0.033);
        Assert.InRange(output[0].R, 20, 40); // 1 - e^(-0.33) ~ 28%
        for (var i = 0; i < 30; i++)
        {
            p.Process([new Rgb(100, 0, 0)], output, settings, DeviceColorAdjust.Neutral, 0.033);
        }

        Assert.InRange(output[0].R, 99, 100);

        p.Process([Rgb.White], output, settings, DeviceColorAdjust.Neutral, 0.033);
        Assert.Equal(Rgb.White, output[0]);
    }
}

public class FrameSamplerTests
{
    [Fact]
    public void Average_OfHalves_MixesInLinearLight()
    {
        var frame = Frames.Split(16, 8, new Rgb(255, 0, 0), new Rgb(0, 0, 255));
        Assert.Equal(new Rgb(255, 0, 0), Average(frame, new RectN(0, 0, 0.5, 1)));
        Assert.Equal(new Rgb(0, 0, 255), Average(frame, new RectN(0.5, 0, 0.5, 1)));

        // Half the light of each is 188 in sRGB; averaging the stored values would give a too-dark 128.
        Assert.Equal(new Rgb(188, 0, 188), Average(frame, RectN.Full));
    }

    [Fact]
    public void TinyZone_StillSamplesOnePixel()
    {
        var frame = Frames.Split(16, 8, new Rgb(255, 0, 0), new Rgb(0, 0, 255));
        Assert.Equal(new Rgb(0, 0, 255), Average(frame, new RectN(0.99, 0.5, 0.0001, 0.0001)));
        Assert.Equal(new Rgb(255, 0, 0), Average(frame, new RectN(-0.5, 0.5, 0, 0)));
    }

    [Fact]
    public void UniformArea_KeepsItsExactColour()
    {
        var c = new Rgb(37, 150, 220);
        var frame = Frames.Solid(10, 6, c);
        Assert.Equal(c, Average(frame, new RectN(0.13, 0.27, 0.41, 0.33)));
        Assert.Equal(c, Average(frame, RectN.Full));
    }

    [Fact]
    public void PartlyCoveredPixels_CountByTheAreaCovered()
    {
        // Black, white, black, black.
        var frame = Frames.Build(4, 1, (x, _) => x == 1 ? Rgb.White : Rgb.Black);
        Assert.Equal(Rgb.White, Average(frame, new RectN(0.25, 0, 0.25, 1)));

        // Half of pixel 0 and half of pixel 1: half the light of white.
        Assert.Equal(new Rgb(188, 188, 188), Average(frame, new RectN(0.125, 0, 0.25, 1)));

        // The last quarter of pixel 1 and three quarters of pixel 2.
        Assert.Equal(Srgb.FromLinear(0.25), Average(frame, new RectN(1.75 / 4, 0, 0.25, 1)).R);
    }

    [Fact]
    public void ZoneSlidingByFractionsOfAPixel_BrightensSmoothly()
    {
        var frame = Frames.Build(8, 2, (x, _) => x >= 4 ? Rgb.White : Rgb.Black);
        var sampler = Load(frame);
        for (var step = 0; step <= 10; step++)
        {
            // A one-pixel-wide zone moving from pixel 3 (black) onto pixel 4 (white) in tenths of a pixel.
            var light = sampler.Sum(new RectN((3 + (step / 10.0)) / 8, 0, 1 / 8.0, 1));
            Assert.Equal(step / 10.0, light.R / light.Area, 9);
        }
    }

    [Fact]
    public void LightOfNeighbouringZones_AddsUpToTheirUnion()
    {
        var frame = Frames.Build(16, 9, (x, y) => Rgb.FromHsv(x / 16.0, 1, (y + 1) / 9.0));
        var sampler = Load(frame);
        var both = sampler.Sum(new RectN(0.1, 0.2, 0.55, 0.5));
        var sum = sampler.Sum(new RectN(0.1, 0.2, 0.3, 0.5)) + sampler.Sum(new RectN(0.4, 0.2, 0.25, 0.5));
        Assert.Equal(both.R, sum.R, 9);
        Assert.Equal(both.G, sum.G, 9);
        Assert.Equal(both.B, sum.B, 9);
        Assert.Equal(both.Area, sum.Area, 9);
    }

    [Fact]
    public void LoadingANewFrame_ReplacesTheOldOne()
    {
        var sampler = Load(Frames.Solid(12, 7, new Rgb(250, 10, 10)));
        sampler.Load(Frames.Split(12, 7, new Rgb(0, 200, 0), new Rgb(0, 0, 90)));
        Assert.Equal(new Rgb(0, 200, 0), sampler.Average(new RectN(0, 0, 0.5, 1)));
        Assert.Equal(new Rgb(0, 0, 90), sampler.Average(new RectN(0.5, 0, 0.5, 1)));
    }

    [Fact]
    public void SumLinear_ChromaWeighting_BoostsSaturatedAccent_WithoutBlowingUpBrightness()
    {
        var frame = Frames.Build(10, 1, (x, _) => x < 8 ? new Rgb(80, 80, 80) : new Rgb(255, 0, 0));
        var sampler = Load(frame);

        var unweighted = sampler.SumLinear(RectN.Full, chromaWeight: 0f);
        var weighted = sampler.SumLinear(RectN.Full, chromaWeight: 1f);

        Assert.True(weighted.X > unweighted.X);
        Assert.True(weighted.Y < unweighted.Y);

        var unweightedLuma = (0.2126f * unweighted.X) + (0.7152f * unweighted.Y) + (0.0722f * unweighted.Z);
        var weightedLuma = (0.2126f * weighted.X) + (0.7152f * weighted.Y) + (0.0722f * weighted.Z);
        Assert.Equal(unweightedLuma, weightedLuma, 4);
    }

    [Fact]
    public void SumLinear_NeutralGreyAndWhite_RemainsExactIdentity()
    {
        var frame = Frames.Split(16, 4, new Rgb(120, 120, 120), Rgb.White);
        var sampler = Load(frame);

        var unweighted = sampler.SumLinear(RectN.Full, chromaWeight: 0f);
        var weighted = sampler.SumLinear(RectN.Full, chromaWeight: 1f);

        Assert.Equal(unweighted.X, weighted.X, 6);
        Assert.Equal(unweighted.Y, weighted.Y, 6);
        Assert.Equal(unweighted.Z, weighted.Z, 6);
    }

    [Fact]
    public void SumLinear_BrightnessNormalizedSaturation_PrefersDimSaturatedAccentOverPalePastel()
    {
        // Half pale pastel blue-white (bright, low saturation) vs half deep saturated red (dimmer, 100% saturation).
        // Unnormalized linear chroma gave pastel (220,220,255) chroma 0.284 > deep red (130,0,0) chroma 0.223;
        // brightness-normalized saturation sat = chroma / (max + 0.05) gives deep red sat=0.817 vs pastel sat=0.271.
        var pastelBlue = new Rgb(220, 220, 255);
        var deepRed = new Rgb(130, 0, 0);
        var frame = Frames.Split(16, 4, pastelBlue, deepRed);
        var sampler = Load(frame);

        var unweighted = sampler.SumLinear(RectN.Full, chromaWeight: 0f);
        var weighted = sampler.SumLinear(RectN.Full, chromaWeight: 1f);

        // Deep saturated red gets >2x the weight of the pale pastel, pulling R/B decisively toward red
        // while still conserving zone luma.
        Assert.True(weighted.X / weighted.Z > unweighted.X / unweighted.Z, $"Expected red/blue ratio to rise: {unweighted} -> {weighted}");
        Assert.True(weighted.X > unweighted.X, $"Expected red channel to increase: {unweighted} -> {weighted}");
        Assert.True(weighted.Z < unweighted.Z, $"Expected pale-pastel blue channel to decrease: {unweighted} -> {weighted}");

        var unweightedLuma = (0.2126f * unweighted.X) + (0.7152f * unweighted.Y) + (0.0722f * unweighted.Z);
        var weightedLuma = (0.2126f * weighted.X) + (0.7152f * weighted.Y) + (0.0722f * weighted.Z);
        Assert.Equal(unweightedLuma, weightedLuma, 4);
    }

    [Fact]
    public void WeightedTable_IsBuiltLazilyOnlyWhenChromaWeightIsPositive()
    {
        var frameA = Frames.Split(16, 8, new Rgb(255, 0, 0), new Rgb(80, 80, 80));
        var frameB = Frames.Split(16, 8, new Rgb(0, 0, 255), new Rgb(80, 80, 80));
        var sampler = new FrameSampler();

        sampler.Load(frameA);
        Assert.False(sampler.IsWeightedTableBuilt);
        Assert.Equal(0, sampler.WeightedTableCapacity);

        _ = sampler.SumLinear(RectN.Full, chromaWeight: 0f);
        Assert.False(sampler.IsWeightedTableBuilt);
        Assert.Equal(0, sampler.WeightedTableCapacity);

        var weightedA = sampler.SumLinear(RectN.Full, chromaWeight: 0.5f);
        Assert.True(sampler.IsWeightedTableBuilt);
        Assert.True(sampler.WeightedTableCapacity > 0);
        Assert.True(weightedA.X > weightedA.Z);

        // Loading a new frame invalidates the weighted table without rebuilding it eagerly.
        sampler.Load(frameB);
        Assert.False(sampler.IsWeightedTableBuilt);
        _ = sampler.SumLinear(RectN.Full, chromaWeight: 0f);
        Assert.False(sampler.IsWeightedTableBuilt);

        var weightedB = sampler.SumLinear(RectN.Full, chromaWeight: 0.5f);
        Assert.True(sampler.IsWeightedTableBuilt);
        Assert.True(weightedB.Z > weightedB.X);
    }

    private static FrameSampler Load(ScreenFrame frame)
    {
        var sampler = new FrameSampler();
        sampler.Load(frame);
        return sampler;
    }

    private static Rgb Average(ScreenFrame frame, RectN zone) => Load(frame).Average(zone);
}

public class SrgbTests
{
    [Fact]
    public void EveryByte_SurvivesARoundTripThroughLinearLight()
    {
        for (var i = 0; i < 256; i++)
        {
            Assert.Equal((byte)i, Srgb.FromLinear(Srgb.ToLinear((byte)i)));
            Assert.Equal((byte)i, Srgb.FromLinearFast((float)Srgb.ToLinear((byte)i)));
        }
    }

    [Fact]
    public void OutOfRangeValues_AreClamped()
    {
        Assert.Equal(0, Srgb.FromLinear(-1));
        Assert.Equal(0, Srgb.FromLinear(double.NaN));
        Assert.Equal(255, Srgb.FromLinear(3));
        Assert.Equal(0, Srgb.FromLinearFast(float.NaN));
        Assert.Equal(255, Srgb.FromLinearFast(7f));

        Assert.Equal(0f, Srgb.ToLinearUnit(0f));
        Assert.Equal(1f, Srgb.ToLinearUnit(1f));
        Assert.Equal(0f, Srgb.ToLinearUnit(-0.5f));
        Assert.Equal(0f, Srgb.ToLinearUnit(float.NaN));
        Assert.Equal(0f, Srgb.ToLinearUnit(float.NegativeInfinity));
        Assert.Equal(MathF.Pow((1.5f + 0.055f) / 1.055f, 2.4f), Srgb.ToLinearUnit(1.5f), 6);

        Assert.Equal(0f, Srgb.FromLinearUnit(0f));
        Assert.Equal(1f, Srgb.FromLinearUnit(1f));
        Assert.Equal(0f, Srgb.FromLinearUnit(-0.5f));
        Assert.Equal(0f, Srgb.FromLinearUnit(float.NaN));
        Assert.Equal(0f, Srgb.FromLinearUnit(float.NegativeInfinity));
        Assert.Equal(1f, Srgb.FromLinearUnit(1.5f));
        Assert.Equal(1f, Srgb.FromLinearUnit(float.PositiveInfinity));
    }

    [Fact]
    public void UnitFloatLuts_MatchReferencePowWithin2eMinus6Across10000Samples()
    {
        const int samples = 10_000;
        const float maxAllowedError = 2e-6f;
        var maxToLinearErr = 0f;
        var maxFromLinearErr = 0f;
        var prevToLinear = -1f;
        var prevFromLinear = -1f;

        for (var i = 0; i <= samples; i++)
        {
            var x = (float)(i / (double)samples);

            var actualTo = Srgb.ToLinearUnit(x);
            var refTo = x <= 0.04045f ? x / 12.92f : MathF.Pow((x + 0.055f) / 1.055f, 2.4f);
            var toErr = MathF.Abs(actualTo - refTo);
            if (toErr > maxToLinearErr)
            {
                maxToLinearErr = toErr;
            }

            Assert.True(actualTo >= prevToLinear, $"ToLinearUnit must be monotonic at x={x}: {prevToLinear} -> {actualTo}");
            prevToLinear = actualTo;

            var actualFrom = Srgb.FromLinearUnit(x);
            var refFrom = x <= 0.0031308f ? 12.92f * x : (1.055f * MathF.Pow(x, 1f / 2.4f)) - 0.055f;
            var fromErr = MathF.Abs(actualFrom - refFrom);
            if (fromErr > maxFromLinearErr)
            {
                maxFromLinearErr = fromErr;
            }

            Assert.True(actualFrom >= prevFromLinear, $"FromLinearUnit must be monotonic at x={x}: {prevFromLinear} -> {actualFrom}");
            prevFromLinear = actualFrom;
        }

        // Also densely probe the high-curvature region immediately above the sRGB linear toe (0.0031308..0.02).
        for (var i = 0; i <= 1000; i++)
        {
            var x = 0.0031308f + ((0.02f - 0.0031308f) * i / 1000f);
            var actualFrom = Srgb.FromLinearUnit(x);
            var refFrom = (1.055f * MathF.Pow(x, 1f / 2.4f)) - 0.055f;
            var fromErr = MathF.Abs(actualFrom - refFrom);
            if (fromErr > maxFromLinearErr)
            {
                maxFromLinearErr = fromErr;
            }
        }

        Assert.True(maxToLinearErr < maxAllowedError, $"ToLinearUnit max error {maxToLinearErr:E3} exceeded {maxAllowedError:E3}.");
        Assert.True(maxFromLinearErr < maxAllowedError, $"FromLinearUnit max error {maxFromLinearErr:E3} exceeded {maxAllowedError:E3}.");
    }
}

public class ScRgbTests
{
    private const float SdrWhite = 3f; // 240 nits

    [Fact]
    public void SdrWhite_BecomesFullWhite_AndMidGreyKeepsItsSdrValue()
    {
        var sdrWhite = Convert(SdrWhite, SdrWhite, SdrWhite);
        Assert.Equal(sdrWhite.R, sdrWhite.G);
        Assert.Equal(sdrWhite.G, sdrWhite.B);
        // K = 0.88 C1 rational shoulder maps 1.0 SDR white to 0.94 linear -> sRGB 248.
        Assert.Equal(new Rgb(248, 248, 248), sdrWhite);

        // Half of SDR white is below the 0.88 soft-shoulder knee and is 188 in SDR, so it stays 188 here too.
        Assert.Equal(new Rgb(188, 188, 188), Convert(SdrWhite / 2, SdrWhite / 2, SdrWhite / 2));
        Assert.Equal(Rgb.Black, Convert(0, 0, 0));
    }

    [Fact]
    public void BrightHighlights_KeepTheirHue()
    {
        // Twice as bright as SDR white, orange: below the 3x specular white-mix knee, channels scale uniformly (exact 2:1 R:G).
        var orange = Convert(2 * SdrWhite, SdrWhite, 0);
        Assert.Equal(new Rgb(254, 187, 0), orange);
        Assert.Equal(0.5, Srgb.ToLinear(orange.G) / Srgb.ToLinear(orange.R), 2);
    }

    [Fact]
    public void ColoursOutsideSrgb_CompressTowardWhiteWithPeakPreserved()
    {
        // Wide-gamut negative scRGB channels (-0.2, SdrWhite, -0.1) use peak-preserving min-shift instead of hard zero clamp:
        // green peak stays at full SDR white (248), red is 0, and blue lifts slightly to preserve wide-gamut green hue.
        var wideGreen = Convert(-0.2f, SdrWhite, -0.1f);
        Assert.Equal(0, wideGreen.R);
        Assert.Equal(248, wideGreen.G);
        Assert.InRange(wideGreen.B, 40, 56);
    }

    [Fact]
    public void Alpha_IsOpaque()
    {
        var bgra = new byte[4];
        ScRgb.ToBgra([(Half)0.5f, (Half)0.5f, (Half)0.5f, (Half)0f], bgra, SdrWhite);
        Assert.Equal(255, bgra[3]);
    }

    [Fact]
    public void SoftShoulder_PreservesBelowKnee_AndKeepsSpecularHighlightsDistinct()
    {
        Assert.Equal(
            new Rgb(Srgb.FromLinearFast(0.5f), Srgb.FromLinearFast(0.25f), 0),
            Convert(0.5f * SdrWhite, 0.25f * SdrWhite, 0f));

        var sdrWhite = Convert(SdrWhite, SdrWhite, SdrWhite);
        var brightHdr = Convert(2f * SdrWhite, 2f * SdrWhite, 2f * SdrWhite);
        var specularHdr = Convert(10f * SdrWhite, 10f * SdrWhite, 10f * SdrWhite);

        Assert.True(sdrWhite.R < brightHdr.R);
        Assert.True(brightHdr.R < specularHdr.R);

        var orangeHdr = Convert(2f * SdrWhite, SdrWhite, 0f);
        Assert.True(orangeHdr.R > orangeHdr.G && orangeHdr.G > orangeHdr.B);
    }

    [Fact]
    public void PositiveInfinity_MapsToPeakBrightness_AndPreservesDominantHue()
    {
        Assert.Equal(Rgb.White, ConvertHalf(Half.PositiveInfinity, Half.PositiveInfinity, Half.PositiveInfinity));

        // Extreme specular (+Inf -> 125.0 = 10,000 nits) saturates peak to 255 and gently mixes specular white while keeping red strictly dominant.
        var extremeRed = ConvertHalf(Half.PositiveInfinity, (Half)1f, (Half)0f);
        Assert.Equal(255, extremeRed.R);
        Assert.True(extremeRed.R > extremeRed.G && extremeRed.G >= extremeRed.B);

        var extremeYellow = ConvertHalf(Half.PositiveInfinity, Half.PositiveInfinity, (Half)0f);
        Assert.Equal(255, extremeYellow.R);
        Assert.Equal(255, extremeYellow.G);
        Assert.True(extremeYellow.B < 255);
    }

    [Fact]
    public void NegativeInfinityAndNaN_MapToZero()
    {
        Assert.Equal(Rgb.Black, ConvertHalf(Half.NegativeInfinity, Half.NaN, Half.NegativeInfinity));
        Assert.Equal(Convert(0f, SdrWhite, 0f), ConvertHalf(Half.NaN, (Half)SdrWhite, Half.NegativeInfinity));
    }

    private static Rgb Convert(float r, float g, float b) => ConvertHalf((Half)r, (Half)g, (Half)b);

    private static Rgb ConvertHalf(Half r, Half g, Half b)
    {
        var bgra = new byte[4];
        ScRgb.ToBgra([r, g, b, (Half)1f], bgra, SdrWhite);
        return new Rgb(bgra[2], bgra[1], bgra[0]);
    }
}

public class LayoutTests
{
    [Fact]
    public void LeftEdge_IsVertical_TopToBottomUnlessReversed()
    {
        var run = new SegmentRun { Count = 4, Edge = EdgePreset.Left, Depth = 0.1 };
        Assert.Equal(new RectN(0, 0, 0.1, 0.25), run.ZoneAt(0, overlap: 0, edgeInset: 0));
        Assert.Equal(new RectN(0, 0.75, 0.1, 0.25), run.ZoneAt(3, overlap: 0, edgeInset: 0));
        run.Reverse = true;
        Assert.Equal(new RectN(0, 0.75, 0.1, 0.25), run.ZoneAt(0, overlap: 0, edgeInset: 0));
    }

    [Fact]
    public void TopEdge_RespectsFromTo()
    {
        var run = new SegmentRun { Count = 2, Edge = EdgePreset.Top, From = 0.5, To = 1, Depth = 0.2 };
        Assert.Equal(new RectN(0.5, 0, 0.25, 0.2), run.ZoneAt(0, overlap: 0, edgeInset: 0));
        Assert.Equal(new RectN(0.75, 0, 0.25, 0.2), run.ZoneAt(1, overlap: 0, edgeInset: 0));
    }

    [Fact]
    public void BuildZones_LeavesUncoveredSegmentsNull()
    {
        var zones = LayoutBuilder.BuildZones(5, [new SegmentRun { Start = 1, Count = 2, Edge = EdgePreset.Right }]);
        Assert.Null(zones[0]);
        Assert.NotNull(zones[1]);
        Assert.NotNull(zones[2]);
        Assert.Null(zones[3]);
    }

    [Fact]
    public void Perimeter_ClockwiseFromBottomLeft_WalksUpLeftThenAcrossTop()
    {
        var runs = LayoutBuilder.Perimeter(left: 3, top: 5, right: 3, bottom: 0, StartCorner.BottomLeft, clockwise: true);
        Assert.Equal([EdgePreset.Left, EdgePreset.Top, EdgePreset.Right], runs.Select(r => r.Edge));
        Assert.Equal([0, 3, 8], runs.Select(r => r.Start));

        var zones = LayoutBuilder.BuildZones(11, runs);
        Assert.True(zones[0]!.Value.Y > zones[2]!.Value.Y, "left side goes upwards");
        Assert.True(zones[3]!.Value.X < zones[7]!.Value.X, "top goes left to right");
        Assert.True(zones[8]!.Value.Y < zones[10]!.Value.Y, "right side goes downwards");
    }

    [Fact]
    public void Perimeter_CounterClockwiseFromTopRight_WalksLeftAcrossTop()
    {
        var runs = LayoutBuilder.Perimeter(2, 4, 2, 4, StartCorner.TopRight, clockwise: false);
        Assert.Equal([EdgePreset.Top, EdgePreset.Left, EdgePreset.Bottom, EdgePreset.Right], runs.Select(r => r.Edge));
        var zones = LayoutBuilder.BuildZones(12, runs);
        Assert.True(zones[0]!.Value.X > zones[3]!.Value.X, "top goes right to left");
        Assert.True(zones[4]!.Value.Y < zones[5]!.Value.Y, "left side goes downwards");
        Assert.True(zones[6]!.Value.X < zones[9]!.Value.X, "bottom goes left to right");
        Assert.True(zones[10]!.Value.Y > zones[11]!.Value.Y, "right side goes upwards");
    }

    [Fact]
    public void Perimeter_FourSided_HasZeroCornerOverlap()
    {
        const double depth = 0.15;
        var runs = LayoutBuilder.Perimeter(left: 3, top: 5, right: 3, bottom: 4, StartCorner.BottomLeft, clockwise: true, depth: depth);

        foreach (var run in runs)
        {
            if (run.Edge is EdgePreset.Left or EdgePreset.Right)
            {
                Assert.Equal(depth, run.From, 6);
                Assert.Equal(1 - depth, run.To, 6);
            }
            else
            {
                Assert.Equal(0, run.From, 6);
                Assert.Equal(1, run.To, 6);
            }
        }

        var zones = LayoutBuilder.BuildZones(15, runs);
        AssertNoZoneOverlap(zones);
    }

    [Fact]
    public void Perimeter_ThreeSided_InsetsOnlyPresentHorizontalEndsAndHasZeroOverlap()
    {
        const double depth = 0.15;

        // Top present, bottom absent: vertical runs inset at top only (From = depth, To = 1).
        var noBottom = LayoutBuilder.Perimeter(left: 3, top: 5, right: 3, bottom: 0, StartCorner.BottomLeft, clockwise: true, depth: depth);
        foreach (var run in noBottom.Where(r => r.Edge is EdgePreset.Left or EdgePreset.Right))
        {
            Assert.Equal(depth, run.From, 6);
            Assert.Equal(1, run.To, 6);
        }

        AssertNoZoneOverlap(LayoutBuilder.BuildZones(11, noBottom));

        // Bottom present, top absent: vertical runs inset at bottom only (From = 0, To = 1 - depth).
        var noTop = LayoutBuilder.Perimeter(left: 3, top: 0, right: 3, bottom: 4, StartCorner.TopLeft, clockwise: false, depth: depth);
        foreach (var run in noTop.Where(r => r.Edge is EdgePreset.Left or EdgePreset.Right))
        {
            Assert.Equal(0, run.From, 6);
            Assert.Equal(1 - depth, run.To, 6);
        }

        AssertNoZoneOverlap(LayoutBuilder.BuildZones(10, noTop));
    }

    private static void AssertNoZoneOverlap(RectN?[] zones)
    {
        for (var i = 0; i < zones.Length; i++)
        {
            var a = zones[i]!.Value;
            for (var j = i + 1; j < zones.Length; j++)
            {
                var b = zones[j]!.Value;
                var overlapW = Math.Min(a.Right, b.Right) - Math.Max(a.X, b.X);
                var overlapH = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Y, b.Y);
                var area = Math.Max(0, overlapW) * Math.Max(0, overlapH);
                Assert.True(area < 1e-9, $"Zones {i} ({a}) and {j} ({b}) overlap with area {area}.");
            }
        }
    }

    [Fact]
    public void Within_MapsIntoContentArea()
    {
        var content = new RectN(0, 0.1, 1, 0.8);
        Assert.Equal(new RectN(0, 0.1, 0.5, 0.4), new RectN(0, 0, 0.5, 0.5).Within(content));
    }

    [Fact]
    public void ZoneAt_WithOverlapAndEdgeInset_InsetsScreenBordersAndExpandsSlices()
    {
        var run = new SegmentRun { Count = 4, Edge = EdgePreset.Top, Depth = 0.2 };
        Assert.Equal(new RectN(0, 0, 0.25, 0.2), run.ZoneAt(0, overlap: 0, edgeInset: 0));

        var z0 = run.ZoneAt(0, overlap: 0.25, edgeInset: 0.05);
        Assert.Equal(0.05, z0.X, 6);
        Assert.Equal(0.05, z0.Y, 6);
        Assert.Equal(0.28125, z0.W, 6);
        Assert.Equal(0.2, z0.H, 6);

        var z1 = run.ZoneAt(1, overlap: 0.25, edgeInset: 0.05);
        Assert.Equal(0.21875, z1.X, 6);
        Assert.Equal(0.3375, z1.W, 6);
    }

    [Fact]
    public void ZoneAt_WhenEdgeInsetMeetsOrExceedsDepth_ShiftsAllFourEdgesInward()
    {
        const double depth = 0.08;
        const double inset = 0.10;

        var left = new SegmentRun { Count = 1, Edge = EdgePreset.Left, Depth = depth }.ZoneAt(0, overlap: 0, edgeInset: inset);
        Assert.Equal(0.10, left.X, 6);
        Assert.Equal(0.08, left.W, 6);
        Assert.Equal(0.10, left.Y, 6);
        Assert.Equal(0.80, left.H, 6);

        var right = new SegmentRun { Count = 1, Edge = EdgePreset.Right, Depth = depth }.ZoneAt(0, overlap: 0, edgeInset: inset);
        Assert.Equal(0.82, right.X, 6);
        Assert.Equal(0.08, right.W, 6);
        Assert.Equal(0.90, right.Right, 6);
        Assert.Equal(0.10, right.Y, 6);
        Assert.Equal(0.80, right.H, 6);

        var top = new SegmentRun { Count = 1, Edge = EdgePreset.Top, Depth = depth }.ZoneAt(0, overlap: 0, edgeInset: inset);
        Assert.Equal(0.10, top.X, 6);
        Assert.Equal(0.80, top.W, 6);
        Assert.Equal(0.10, top.Y, 6);
        Assert.Equal(0.08, top.H, 6);

        var bottom = new SegmentRun { Count = 1, Edge = EdgePreset.Bottom, Depth = depth }.ZoneAt(0, overlap: 0, edgeInset: inset);
        Assert.Equal(0.10, bottom.X, 6);
        Assert.Equal(0.80, bottom.W, 6);
        Assert.Equal(0.82, bottom.Y, 6);
        Assert.Equal(0.08, bottom.H, 6);
        Assert.Equal(0.90, bottom.Bottom, 6);
    }

    [Fact]
    public void Perimeter_WithMaxEdgeInset_PreservesDefaultDepthInsideContentArea()
    {
        const double inset = 0.10;
        var runs = LayoutBuilder.Perimeter(left: 2, top: 2, right: 2, bottom: 2, StartCorner.BottomLeft, clockwise: true);
        var zones = LayoutBuilder.BuildZones(8, runs, overlap: 0, edgeInset: inset);

        // Left side: segments 0..1
        for (var i = 0; i < 2; i++)
        {
            var z = zones[i]!.Value;
            Assert.Equal(0.10, z.X, 6);
            Assert.Equal(0.15, z.W, 6);
            Assert.True(z.Y >= inset - 1e-9 && z.Bottom <= 1 - inset + 1e-9);
        }

        // Top side: segments 2..3
        for (var i = 2; i < 4; i++)
        {
            var z = zones[i]!.Value;
            Assert.Equal(0.10, z.Y, 6);
            Assert.Equal(0.15, z.H, 6);
            Assert.True(z.X >= inset - 1e-9 && z.Right <= 1 - inset + 1e-9);
        }

        // Right side: segments 4..5
        for (var i = 4; i < 6; i++)
        {
            var z = zones[i]!.Value;
            Assert.Equal(0.75, z.X, 6);
            Assert.Equal(0.15, z.W, 6);
            Assert.Equal(0.90, z.Right, 6);
            Assert.True(z.Y >= inset - 1e-9 && z.Bottom <= 1 - inset + 1e-9);
        }

        // Bottom side: segments 6..7
        for (var i = 6; i < 8; i++)
        {
            var z = zones[i]!.Value;
            Assert.Equal(0.75, z.Y, 6);
            Assert.Equal(0.15, z.H, 6);
            Assert.Equal(0.90, z.Bottom, 6);
            Assert.True(z.X >= inset - 1e-9 && z.Right <= 1 - inset + 1e-9);
        }
    }

    [Fact]
    public void ZoneAt_LargeDepthWithEdgeInset_ClampsToInsetContentSpan()
    {
        const double inset = 0.10;

        var left = new SegmentRun { Count = 1, Edge = EdgePreset.Left, Depth = 0.90 }.ZoneAt(0, overlap: 0, edgeInset: inset);
        Assert.Equal(0.10, left.X, 6);
        Assert.Equal(0.80, left.W, 6);
        Assert.Equal(0.90, left.Right, 6);

        var right = new SegmentRun { Count = 1, Edge = EdgePreset.Right, Depth = 0.90 }.ZoneAt(0, overlap: 0, edgeInset: inset);
        Assert.Equal(0.10, right.X, 6);
        Assert.Equal(0.80, right.W, 6);
        Assert.Equal(0.90, right.Right, 6);

        var top = new SegmentRun { Count = 1, Edge = EdgePreset.Top, Depth = 0.95 }.ZoneAt(0, overlap: 0, edgeInset: inset);
        Assert.Equal(0.10, top.Y, 6);
        Assert.Equal(0.80, top.H, 6);
        Assert.Equal(0.90, top.Bottom, 6);

        var bottom = new SegmentRun { Count = 1, Edge = EdgePreset.Bottom, Depth = 0.95 }.ZoneAt(0, overlap: 0, edgeInset: inset);
        Assert.Equal(0.10, bottom.Y, 6);
        Assert.Equal(0.80, bottom.H, 6);
        Assert.Equal(0.90, bottom.Bottom, 6);
    }

    [Fact]
    public void ZoneAt_CustomAndCenterRuns_HandleBorderTouchingDegenerateAndInteriorAreas()
    {
        const double inset = 0.10;

        // Narrow custom area touching left border shifts inward preserving width.
        var narrowLeft = new SegmentRun
        {
            Count = 1,
            Edge = EdgePreset.Custom,
            CustomArea = new RectN(0, 0.25, 0.05, 0.5),
        }.ZoneAt(0, overlap: 0, edgeInset: inset);
        Assert.Equal(0.10, narrowLeft.X, 6);
        Assert.Equal(0.05, narrowLeft.W, 6);
        Assert.Equal(0.25, narrowLeft.Y, 6);
        Assert.Equal(0.50, narrowLeft.H, 6);

        // Narrow custom area touching bottom-right corner shifts both axes inward.
        var narrowCorner = new SegmentRun
        {
            Count = 1,
            Edge = EdgePreset.Custom,
            CustomArea = new RectN(0.94, 0.95, 0.06, 0.05),
        }.ZoneAt(0, overlap: 0, edgeInset: inset);
        Assert.Equal(0.84, narrowCorner.X, 6);
        Assert.Equal(0.06, narrowCorner.W, 6);
        Assert.Equal(0.85, narrowCorner.Y, 6);
        Assert.Equal(0.05, narrowCorner.H, 6);

        // Degenerate zero-width custom area touching right border stays inside [inset, 1 - inset] with 0.001 span.
        var degenerateRight = new SegmentRun
        {
            Count = 1,
            Edge = EdgePreset.Custom,
            CustomArea = new RectN(1, 0.3, 0, 0.4),
        }.ZoneAt(0, overlap: 0, edgeInset: inset);
        Assert.Equal(0.899, degenerateRight.X, 6);
        Assert.Equal(0.001, degenerateRight.W, 6);
        Assert.Equal(0.90, degenerateRight.Right, 6);
        Assert.Equal(0.3, degenerateRight.Y, 6);
        Assert.Equal(0.4, degenerateRight.H, 6);

        // Interior Center and Custom runs remain unchanged.
        var center = new SegmentRun { Count = 1, Edge = EdgePreset.Center }.ZoneAt(0, overlap: 0, edgeInset: inset);
        Assert.Equal(new RectN(0.25, 0.25, 0.5, 0.5), center);

        var interior = new SegmentRun
        {
            Count = 1,
            Edge = EdgePreset.Custom,
            CustomArea = new RectN(0.2, 0.3, 0.4, 0.3),
        }.ZoneAt(0, overlap: 0, edgeInset: inset);
        Assert.Equal(0.2, interior.X, 6);
        Assert.Equal(0.3, interior.Y, 6);
        Assert.Equal(0.4, interior.W, 6);
        Assert.Equal(0.3, interior.H, 6);

        var fullScreen = new SegmentRun { Count = 1, Edge = EdgePreset.FullScreen }.ZoneAt(0, overlap: 0, edgeInset: inset);
        Assert.Equal(0.10, fullScreen.X, 6);
        Assert.Equal(0.10, fullScreen.Y, 6);
        Assert.Equal(0.80, fullScreen.W, 6);
        Assert.Equal(0.80, fullScreen.H, 6);
    }
}

public class LetterboxDetectorTests
{
    [Fact]
    public void DetectsStableBars_AndDropsThemImmediatelyWhenContentReturns()
    {
        var detector = new LetterboxDetector { StableFrames = 3 };
        var letterboxed = Frames.Letterboxed(32, 18, barRows: 3, new Rgb(200, 50, 50));
        Assert.Equal(RectN.Full, detector.Update(letterboxed));
        detector.Update(letterboxed);
        var content = detector.Update(letterboxed);
        Assert.Equal(3 / 18.0, content.Y, 3);
        Assert.Equal(12 / 18.0, content.H, 3);

        var full = Frames.Solid(32, 18, new Rgb(50, 200, 50));
        Assert.Equal(RectN.Full, detector.Update(full));
    }

    [Fact]
    public void AllBlackFrame_KeepsPreviousArea()
    {
        var detector = new LetterboxDetector();
        Assert.Equal(RectN.Full, detector.Update(Frames.Solid(32, 18, Rgb.Black)));
    }

    [Fact]
    public void BottomBarSubtitles_DoNotUncropLetterboxedContent()
    {
        var detector = new LetterboxDetector { StableFrames = 3 };
        var subtitled = Frames.Build(32, 18, (x, y) =>
        {
            if (y < 3)
            {
                return Rgb.Black;
            }

            if (y >= 15)
            {
                return x is >= 8 and < 24 ? Rgb.White : Rgb.Black;
            }

            return new Rgb(200, 50, 50);
        });

        detector.Update(subtitled);
        detector.Update(subtitled);
        var content = detector.Update(subtitled);
        Assert.Equal(3 / 18.0, content.Y, 3);
        Assert.Equal(12 / 18.0, content.H, 3);

        Assert.Equal(RectN.Full, detector.Update(Frames.Solid(32, 18, new Rgb(50, 200, 50))));
    }
}

internal static class Frames
{
    public static ScreenFrame Solid(int w, int h, Rgb c) => Build(w, h, (_, _) => c);

    public static ScreenFrame Split(int w, int h, Rgb left, Rgb right) => Build(w, h, (x, _) => x < w / 2 ? left : right);

    public static ScreenFrame Letterboxed(int w, int h, int barRows, Rgb c) => Build(w, h, (_, y) => y < barRows || y >= h - barRows ? Rgb.Black : c);

    public static ScreenFrame Build(int w, int h, Func<int, int, Rgb> pixel)
    {
        var data = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var c = pixel(x, y);
                var i = ((y * w) + x) * 4;
                data[i] = c.B;
                data[i + 1] = c.G;
                data[i + 2] = c.R;
                data[i + 3] = 255;
            }
        }

        return new ScreenFrame(w, h, data);
    }
}

public class SegmentGroupTests
{
    [Fact]
    public void Leaders_PointEachGroupedSegmentAtTheGroupsFirst()
    {
        var leaders = SegmentGroups.Leaders(8, [new SegmentGroup { Start = 1, Count = 3 }, new SegmentGroup { Start = 5, Count = 2 }]);
        Assert.NotNull(leaders);
        Assert.Equal([0, 1, 1, 1, 4, 5, 5, 7], leaders);
    }

    [Fact]
    public void Leaders_AreNull_WhenNothingIsReallyGrouped()
    {
        Assert.Null(SegmentGroups.Leaders(4, []));
        Assert.Null(SegmentGroups.Leaders(4, null));
        Assert.Null(SegmentGroups.Leaders(4, [new SegmentGroup { Start = 3, Count = 5 }])); // only segment 4 exists
        Assert.Null(SegmentGroups.Leaders(1, [new SegmentGroup { Start = 0, Count = 2 }]));
    }

    [Fact]
    public void Leaders_ClipGroupsToTheLight_AndSplitOverlapsSensibly()
    {
        var clipped = SegmentGroups.Leaders(4, [new SegmentGroup { Start = 2, Count = 9 }]);
        Assert.NotNull(clipped);
        Assert.Equal([0, 1, 2, 2], clipped);

        // A hand-edited file with overlapping groups: the later one wins, what is left of the earlier stays grouped.
        var leaders = SegmentGroups.Leaders(8, [new SegmentGroup { Start = 0, Count = 8 }, new SegmentGroup { Start = 3, Count = 2 }]);
        Assert.NotNull(leaders);
        Assert.Equal([0, 0, 0, 3, 3, 5, 5, 5], leaders);
    }

    [Fact]
    public void Leaders_WithExcludedMask_DetachesExcludedAndElectsFirstActiveLeader()
    {
        // Range group [0..3] with excluded leader 0 -> 0 detached, 1..3 led by 1.
        var rangeGroups = new[] { new SegmentGroup { Start = 0, Count = 4 } };
        var excludedLeader = SegmentGroups.Leaders(4, rangeGroups, [true, false, false, false]);
        Assert.NotNull(excludedLeader);
        Assert.Equal([0, 1, 1, 1], excludedLeader);

        // Two-argument overload remains unmasked for Layout UI previews.
        var unmasked = SegmentGroups.Leaders(4, rangeGroups);
        Assert.NotNull(unmasked);
        Assert.Equal([0, 0, 0, 0], unmasked);

        // Range group [0..3] with excluded interior members [1, 2] -> 0 and 3 remain grouped under 0.
        var excludedMiddle = SegmentGroups.Leaders(4, rangeGroups, [false, true, true, false]);
        Assert.NotNull(excludedMiddle);
        Assert.Equal([0, 1, 2, 0], excludedMiddle);

        // Member group {0, 2, 5} with excluded leader 0 -> 0 detached, 2 and 5 led by 2.
        var memberGroups = new[] { new SegmentGroup { Members = [0, 2, 5] } };
        var excludedMemberLeader = SegmentGroups.Leaders(6, memberGroups, [true, false, false, false, false, false]);
        Assert.NotNull(excludedMemberLeader);
        Assert.Equal([0, 1, 2, 3, 4, 2], excludedMemberLeader);

        // Overlapping range groups with exclusions keep each active stretch grouped under its first active member.
        var overlapping = new[] { new SegmentGroup { Start = 0, Count = 8 }, new SegmentGroup { Start = 3, Count = 2 } };
        var excludedOverlap = SegmentGroups.Leaders(8, overlapping, [true, false, false, false, false, true, false, false]);
        Assert.NotNull(excludedOverlap);
        Assert.Equal([0, 1, 1, 3, 3, 5, 6, 6], excludedOverlap);

        // Null or empty mask matches the unmasked overload.
        var nullMask = SegmentGroups.Leaders(4, rangeGroups, null);
        Assert.NotNull(nullMask);
        Assert.Equal([0, 0, 0, 0], nullMask);
        var emptyMask = SegmentGroups.Leaders(4, rangeGroups, []);
        Assert.NotNull(emptyMask);
        Assert.Equal([0, 0, 0, 0], emptyMask);
    }

    [Fact]
    public void Leaders_WithExcludedMask_ReturnsNull_WhenNoGroupHasTwoActiveMembers()
    {
        var rangeGroups = new[] { new SegmentGroup { Start = 0, Count = 4 } };
        Assert.Null(SegmentGroups.Leaders(4, rangeGroups, [true, true, true, false]));
        Assert.Null(SegmentGroups.Leaders(4, rangeGroups, [true, true, true, true]));

        var memberGroups = new[] { new SegmentGroup { Members = [0, 3] } };
        Assert.Null(SegmentGroups.Leaders(4, memberGroups, [true, false, false, false]));
    }

    [Fact]
    public void Combine_ReplacesGroupsItOverlaps_AndKeepsThemInOrder()
    {
        var groups = new List<SegmentGroup> { new() { Start = 6, Count = 2 }, new() { Start = 0, Count = 3 } };
        var replaced = SegmentGroups.Combine(groups, 2, 3);
        Assert.Equal(0, Assert.Single(replaced).Start);
        Assert.Equal([(2, 3), (6, 2)], groups.Select(g => (g.Start, g.Count)));
        Assert.Equal("Segments 3–5", SegmentGroups.Describe(groups[0]));
        Assert.Throws<ArgumentOutOfRangeException>(() => SegmentGroups.Combine(groups, 0, 1));
    }

    [Fact]
    public void TryParseRanges_HandlesHyphensDashesCaseInsensitiveToAndWhitespace()
    {
        Assert.True(SegmentGroups.TryParseRanges(" 1 - 3 , 5 to 6 ; 9 TO 8, 11..12, 14–15 ", 15, out var parsed, out var error));
        Assert.Equal(string.Empty, error);
        Assert.Equal([0, 1, 2, 4, 5, 7, 8, 10, 11, 13, 14], parsed);

        Assert.True(SegmentGroups.TryParseRanges("2 To 4", 6, out var mixedCase, out _));
        Assert.Equal([1, 2, 3], mixedCase);
    }

    [Fact]
    public void TryParseRanges_RejectsEmptyInvalidAndOutOfRangeInputs()
    {
        Assert.False(SegmentGroups.TryParseRanges("   ", 10, out var empty, out var emptyError));
        Assert.Empty(empty);
        Assert.Equal("Type segment numbers, like 1-6, 9.", emptyError);

        Assert.False(SegmentGroups.TryParseRanges("1-3, abc", 10, out var invalid, out var invalidError));
        Assert.Empty(invalid);
        Assert.Contains("abc", invalidError);

        Assert.False(SegmentGroups.TryParseRanges("1 to 11", 10, out var oob, out var oobError));
        Assert.Empty(oob);
        Assert.Equal("Segments go from 1 to 10.", oobError);

        Assert.False(SegmentGroups.TryParseRanges("2", 1, out _, out var singleError));
        Assert.Equal("This light has only segment 1.", singleError);
    }

    [Fact]
    public void ExcludedSegments_ResolveVisualZones_NullsExcluded_AndLayoutHistorySupportsUndoRedo()
    {
        var device = new DeviceConfig
        {
            SegmentCount = 4,
            Runs = [new SegmentRun { Start = 0, Count = 4, Edge = EdgePreset.Top }],
            SegmentRegions = [new SegmentRegionMapping { SegmentIndex = 1, Area = new RectN(0.2, 0.2, 0.5, 0.5) }],
            ExcludedSegments = [1, 3],
        };

        var zones = LayoutBuilder.ResolveVisualZones(device);
        Assert.Equal(4, zones.Length);
        Assert.NotNull(zones[0]);
        Assert.Null(zones[1]);
        Assert.NotNull(zones[2]);
        Assert.Null(zones[3]);

        // Single-channel device with segment 0 excluded resolves to [null].
        var single = new DeviceConfig
        {
            SegmentCount = 1,
            Runs = [new SegmentRun { Start = 0, Count = 1, Edge = EdgePreset.FullScreen }],
            ExcludedSegments = [0],
        };
        var singleZones = LayoutBuilder.ResolveVisualZones(single);
        Assert.Null(Assert.Single(singleZones));

        // LayoutHistory tracks ExcludedSegments across Undo and Redo.
        var history = new LayoutHistory();
        history.Reset(device);
        device.ExcludedSegments = [0, 1, 2];
        Assert.True(history.Observe(device));
        Assert.True(history.CanUndo);
        Assert.True(history.Undo(device));
        Assert.Equal([1, 3], device.ExcludedSegments);
        Assert.True(history.CanRedo);
        Assert.True(history.Redo(device));
        Assert.Equal([0, 1, 2], device.ExcludedSegments);
    }

    [Fact]
    public void ExcludedSegments_ResolvePlacementZones_RetainsExcludedGeometry_WhileResolveVisualZonesKeepsThemNull()
    {
        var customArea = new RectN(0.2, 0.2, 0.5, 0.5);
        var device = new DeviceConfig
        {
            SegmentCount = 5,
            // Segment 4 is genuinely unplaced (no run or region override covers it).
            Runs = [new SegmentRun { Start = 0, Count = 4, Edge = EdgePreset.Top }],
            SegmentRegions = [new SegmentRegionMapping { SegmentIndex = 1, Area = customArea }],
            ExcludedSegments = [1, 3],
        };

        var samplingZones = LayoutBuilder.ResolveVisualZones(device);
        var placementZones = LayoutBuilder.ResolvePlacementZones(device);

        Assert.Equal(5, samplingZones.Length);
        Assert.Equal(5, placementZones.Length);

        // Active segments match in both sampling and placement views.
        Assert.NotNull(samplingZones[0]);
        Assert.Equal(samplingZones[0], placementZones[0]);
        Assert.NotNull(samplingZones[2]);
        Assert.Equal(samplingZones[2], placementZones[2]);

        // Excluded segments stay null for sampling, but retain placement rectangles (including region overrides).
        Assert.Null(samplingZones[1]);
        Assert.Equal(customArea, placementZones[1]);
        Assert.Null(samplingZones[3]);
        Assert.NotNull(placementZones[3]);

        // Genuinely unplaced segment stays null in both.
        Assert.Null(samplingZones[4]);
        Assert.Null(placementZones[4]);

        // Single-segment device with segment 0 excluded: null for sampling, full-screen rect for placement.
        var single = new DeviceConfig
        {
            SegmentCount = 1,
            Runs = [new SegmentRun { Start = 0, Count = 1, Edge = EdgePreset.FullScreen }],
            ExcludedSegments = [0],
        };
        Assert.Null(Assert.Single(LayoutBuilder.ResolveVisualZones(single)));
        Assert.Equal(RectN.Full, Assert.Single(LayoutBuilder.ResolvePlacementZones(single)));

        // Single-segment override is preserved in placement zones even when excluded.
        single.SegmentRegions = [new SegmentRegionMapping { SegmentIndex = 0, Area = customArea }];
        Assert.Null(Assert.Single(LayoutBuilder.ResolveVisualZones(single)));
        Assert.Equal(customArea, Assert.Single(LayoutBuilder.ResolvePlacementZones(single)));
    }

    [Fact]
    public void PerimeterBottomGapSegments_ReturnsCenteredBottomIndices_AndHandlesEdgeCases()
    {
        var cwRuns = LayoutBuilder.Perimeter(left: 3, top: 5, right: 3, bottom: 4, StartCorner.BottomLeft, clockwise: true);
        // Bottom run starts at 3 + 5 + 3 = 11, count 4 -> indices 11, 12, 13, 14.
        Assert.Empty(LayoutBuilder.PerimeterBottomGapSegments(cwRuns, 0));
        Assert.Empty(LayoutBuilder.PerimeterBottomGapSegments(cwRuns, -2));
        Assert.Equal([12, 13], LayoutBuilder.PerimeterBottomGapSegments(cwRuns, 2));
        Assert.Equal([12], LayoutBuilder.PerimeterBottomGapSegments(cwRuns, 1));
        Assert.Equal([11, 12, 13, 14], LayoutBuilder.PerimeterBottomGapSegments(cwRuns, 10));

        var oddRuns = LayoutBuilder.Perimeter(left: 2, top: 4, right: 2, bottom: 5, StartCorner.BottomRight, clockwise: true);
        // Bottom run is first (Start = 0, Count = 5) -> centered 3 are 1, 2, 3; centered 1 is 2.
        Assert.Equal([2], LayoutBuilder.PerimeterBottomGapSegments(oddRuns, 1));
        Assert.Equal([1, 2, 3], LayoutBuilder.PerimeterBottomGapSegments(oddRuns, 3));

        var noBottom = LayoutBuilder.Perimeter(left: 3, top: 5, right: 3, bottom: 0, StartCorner.BottomLeft, clockwise: true);
        Assert.Empty(LayoutBuilder.PerimeterBottomGapSegments(noBottom, 2));
    }
}
