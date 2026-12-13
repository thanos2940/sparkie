using Sparkie.Core.Layout;

namespace Sparkie.Core.Capture;

/// <summary>
/// Finds black bars around video content and returns the content area. Shrinking the area
/// (bars appearing) must be stable for a while; growing it (content back in the bars) is immediate.
/// </summary>
public sealed class LetterboxDetector
{
    private RectN _current = RectN.Full;
    private RectN _candidate = RectN.Full;
    private int _candidateFrames;

    /// <summary>Brightest channel value still considered "black".</summary>
    public int BlackLevel { get; set; } = 16;

    /// <summary>Largest bar size per side, as a fraction of the frame.</summary>
    public double MaxBarFraction { get; set; } = 0.3;

    /// <summary>Bars smaller than this fraction are ignored.</summary>
    public double MinBarFraction { get; set; } = 0.02;

    public int StableFrames { get; set; } = 20;

    public RectN Current => _current;

    public void Reset()
    {
        _current = _candidate = RectN.Full;
        _candidateFrames = 0;
    }

    public RectN Update(ScreenFrame frame)
    {
        var w = frame.Width;
        var h = frame.Height;
        var maxRows = (int)(h * MaxBarFraction);
        var maxCols = (int)(w * MaxBarFraction);

        var top = 0;
        while (top < maxRows && RowIsBlack(frame, top))
        {
            top++;
        }

        var hasTopBar = top / (double)h >= MinBarFraction;
        var bottom = 0;
        while (bottom < maxRows && RowIsBlack(frame, h - 1 - bottom, outerQuartersOnly: hasTopBar))
        {
            bottom++;
        }

        var left = 0;
        while (left < maxCols && ColumnIsBlack(frame, left))
        {
            left++;
        }

        var right = 0;
        while (right < maxCols && ColumnIsBlack(frame, w - 1 - right))
        {
            right++;
        }

        // Entirely dark frame (fade to black): keep whatever we had.
        if (top >= maxRows && bottom >= maxRows)
        {
            return _current;
        }

        // Symmetric crop: subtitles often live in the bottom bar.
        var vertical = Math.Min(top, bottom) / (double)h;
        var horizontal = Math.Min(left, right) / (double)w;
        if (vertical < MinBarFraction)
        {
            vertical = 0;
        }

        if (horizontal < MinBarFraction)
        {
            horizontal = 0;
        }

        var candidate = new RectN(horizontal, vertical, 1 - (2 * horizontal), 1 - (2 * vertical));
        if (Close(candidate, _current))
        {
            _candidateFrames = 0;
            return _current;
        }

        var grows = candidate.W >= _current.W - 1e-9 && candidate.H >= _current.H - 1e-9;
        if (grows)
        {
            _current = candidate;
            _candidateFrames = 0;
            return _current;
        }

        if (Close(candidate, _candidate))
        {
            _candidateFrames++;
        }
        else
        {
            _candidate = candidate;
            _candidateFrames = 1;
        }

        if (_candidateFrames >= StableFrames)
        {
            _current = _candidate;
            _candidateFrames = 0;
        }

        return _current;
    }

    private static bool Close(RectN a, RectN b) =>
        Math.Abs(a.X - b.X) < 0.01 && Math.Abs(a.Y - b.Y) < 0.01 && Math.Abs(a.W - b.W) < 0.02 && Math.Abs(a.H - b.H) < 0.02;

    private bool RowIsBlack(ScreenFrame frame, int y, bool outerQuartersOnly = false)
    {
        var p = frame.Bgra;
        var rowStart = y * frame.Stride;
        if (outerQuartersOnly && frame.Width >= 8)
        {
            var quarter = frame.Width / 4;
            var maxOutliers = (quarter * 2) / 10;
            var outliers = 0;
            for (var x = 0; x < quarter; x++)
            {
                var i = rowStart + (x * 4);
                if (p[i] > BlackLevel || p[i + 1] > BlackLevel || p[i + 2] > BlackLevel)
                {
                    if (++outliers > maxOutliers)
                    {
                        return false;
                    }
                }
            }

            for (var x = frame.Width - quarter; x < frame.Width; x++)
            {
                var i = rowStart + (x * 4);
                if (p[i] > BlackLevel || p[i + 1] > BlackLevel || p[i + 2] > BlackLevel)
                {
                    if (++outliers > maxOutliers)
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        var fullOutliers = 0;
        var fullMaxOutliers = frame.Width / 10;
        for (int x = 0, i = rowStart; x < frame.Width; x++, i += 4)
        {
            if (p[i] > BlackLevel || p[i + 1] > BlackLevel || p[i + 2] > BlackLevel)
            {
                if (++fullOutliers > fullMaxOutliers)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private bool ColumnIsBlack(ScreenFrame frame, int x)
    {
        var p = frame.Bgra;
        var outliers = 0;
        var maxOutliers = frame.Height / 10;
        for (var y = 0; y < frame.Height; y++)
        {
            var i = (y * frame.Stride) + (x * 4);
            if (p[i] > BlackLevel || p[i + 1] > BlackLevel || p[i + 2] > BlackLevel)
            {
                if (++outliers > maxOutliers)
                {
                    return false;
                }
            }
        }

        return true;
    }
}
