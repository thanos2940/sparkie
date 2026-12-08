using System.Diagnostics;
using Sparkie.Core.Color;

namespace Sparkie.Core.Capture;

public enum TestPatternKind
{
    Rainbow,
    Edges,
}

/// <summary>Synthetic "screen" used to test lights and layouts without capturing anything.</summary>
public sealed class TestPatternCapture : IScreenCapture
{
    private readonly TestPatternKind _kind;
    private readonly int _width;
    private readonly int _height;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly byte[][] _buffers;
    private long _sequence;

    public TestPatternCapture(TestPatternKind kind, int width = 160, int height = 90)
    {
        _kind = kind;
        _width = width;
        _height = height;
        _buffers = [new byte[width * height * 4], new byte[width * height * 4]];
    }

    public string Description => _kind == TestPatternKind.Edges ? "Test pattern · coloured edges" : "Test pattern · rainbow";

    /// <summary>Overrides the clock (seconds) for deterministic tests.</summary>
    public double? FixedTime { get; set; }

    public ScreenFrame? CaptureFrame(int timeoutMs)
    {
        var t = FixedTime ?? _clock.Elapsed.TotalSeconds;
        var pixels = _buffers[_sequence & 1];
        if (_kind == TestPatternKind.Edges)
        {
            RenderEdges(pixels, t);
        }
        else
        {
            RenderRainbow(pixels, t);
        }

        return new ScreenFrame(_width, _height, pixels, ++_sequence);
    }

    public void Dispose()
    {
    }

    /// <summary>Position (0..1 normalised x,y) of the white dot that circles the screen clockwise every 6 s.</summary>
    public static (double X, double Y) CometPosition(double t)
    {
        var p = (t / 6.0) % 1.0 * 4.0; // 0..4 along the perimeter: top, right, bottom, left
        return (int)p switch
        {
            0 => (p, 0.0),
            1 => (1.0, p - 1),
            2 => (1 - (p - 2), 1.0),
            _ => (0.0, 1 - (p - 3)),
        };
    }

    private void RenderRainbow(byte[] pixels, double t)
    {
        for (var x = 0; x < _width; x++)
        {
            var top = Rgb.FromHsv((x / (double)_width) + (t * 0.08), 1, 1);
            var bottom = Rgb.FromHsv((x / (double)_width) + (t * 0.08) + 0.5, 1, 1);
            for (var y = 0; y < _height; y++)
            {
                var c = y < _height / 2 ? top : bottom;
                Put(pixels, x, y, c);
            }
        }
    }

    private void RenderEdges(byte[] pixels, double t)
    {
        var (cx, cy) = CometPosition(t);
        for (var y = 0; y < _height; y++)
        {
            for (var x = 0; x < _width; x++)
            {
                var nx = (x + 0.5) / _width;
                var ny = (y + 0.5) / _height;

                // Distance to each edge, measured in "screen heights" so corners split diagonally.
                var aspect = _width / (double)_height;
                var dl = nx * aspect;
                var dr = (1 - nx) * aspect;
                var dt = ny;
                var db = 1 - ny;
                var min = Math.Min(Math.Min(dl, dr), Math.Min(dt, db));
                var c = min == dl ? new Rgb(255, 0, 0)
                    : min == dt ? new Rgb(0, 255, 0)
                    : min == dr ? new Rgb(0, 0, 255)
                    : new Rgb(255, 200, 0);

                var dx = (nx - cx) * aspect;
                var dy = ny - cy;
                if ((dx * dx) + (dy * dy) < 0.012)
                {
                    c = Rgb.White;
                }

                Put(pixels, x, y, c);
            }
        }
    }

    private void Put(byte[] pixels, int x, int y, Rgb c)
    {
        var i = ((y * _width) + x) * 4;
        pixels[i] = c.B;
        pixels[i + 1] = c.G;
        pixels[i + 2] = c.R;
        pixels[i + 3] = 255;
    }
}
