using Sparkie.Core.Capture;
using Sparkie.Core.Color;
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

public class ZoneSamplerTests
{
    [Fact]
    public void Average_OfHalves()
    {
        var frame = Frames.Split(16, 8, new Rgb(255, 0, 0), new Rgb(0, 0, 255));
        Assert.Equal(new Rgb(255, 0, 0), ZoneSampler.Average(frame, new RectN(0, 0, 0.5, 1)));
        Assert.Equal(new Rgb(0, 0, 255), ZoneSampler.Average(frame, new RectN(0.5, 0, 0.5, 1)));
        Assert.Equal(new Rgb(128, 0, 128), ZoneSampler.Average(frame, RectN.Full));
    }

    [Fact]
    public void TinyZone_StillSamplesOnePixel()
    {
        var frame = Frames.Split(16, 8, new Rgb(255, 0, 0), new Rgb(0, 0, 255));
        Assert.Equal(new Rgb(0, 0, 255), ZoneSampler.Average(frame, new RectN(0.99, 0.5, 0.0001, 0.0001)));
    }
}

public class LayoutTests
{
    [Fact]
    public void LeftEdge_IsVertical_TopToBottomUnlessReversed()
    {
        var run = new SegmentRun { Count = 4, Edge = EdgePreset.Left, Depth = 0.1 };
        Assert.Equal(new RectN(0, 0, 0.1, 0.25), run.ZoneAt(0));
        Assert.Equal(new RectN(0, 0.75, 0.1, 0.25), run.ZoneAt(3));
        run.Reverse = true;
        Assert.Equal(new RectN(0, 0.75, 0.1, 0.25), run.ZoneAt(0));
    }

    [Fact]
    public void TopEdge_RespectsFromTo()
    {
        var run = new SegmentRun { Count = 2, Edge = EdgePreset.Top, From = 0.5, To = 1, Depth = 0.2 };
        Assert.Equal(new RectN(0.5, 0, 0.25, 0.2), run.ZoneAt(0));
        Assert.Equal(new RectN(0.75, 0, 0.25, 0.2), run.ZoneAt(1));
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
    public void Within_MapsIntoContentArea()
    {
        var content = new RectN(0, 0.1, 1, 0.8);
        Assert.Equal(new RectN(0, 0.1, 0.5, 0.4), new RectN(0, 0, 0.5, 0.5).Within(content));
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
