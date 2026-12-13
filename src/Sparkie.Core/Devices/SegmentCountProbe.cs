using Sparkie.Core.Color;

namespace Sparkie.Core.Devices;

/// <summary>
/// Finds how many segments a light really has by asking yes/no questions: one segment is lit at a time and the user
/// says whether they can see it. Segment <c>k</c> lights up only when the light has more than <c>k</c> segments
/// (Bluetooth and ptReal segment masks ignore bits past the end), so each answer halves what is left to check.
/// The likely count (the model's known count, else the current setting) is checked first, which usually settles it
/// in two questions; otherwise a binary search needs about log2(limit) more.
/// </summary>
public sealed class SegmentCountProbe
{
    /// <summary>Count to try first when nothing better is known: the most common count for Govee RGBIC lights.</summary>
    public const int DefaultGuess = 15;

    private readonly List<(int Index, bool Lit)> _answers = [];

    public SegmentCountProbe(int upperBound, int? guess = null)
    {
        UpperBound = Math.Max(1, upperBound);
        Guess = Math.Clamp(guess ?? DefaultGuess, 1, UpperBound);
    }

    /// <summary>The most segments the protocol can address separately; the answer is never above this.</summary>
    public int UpperBound { get; }

    /// <summary>The count checked first.</summary>
    public int Guess { get; }

    /// <summary>Fewest segments the light can still have (segment 1 always exists).</summary>
    public int Low
    {
        get
        {
            var (low, _) = Range();
            return low;
        }
    }

    /// <summary>Most segments the light can still have.</summary>
    public int High
    {
        get
        {
            var (_, high) = Range();
            return high;
        }
    }

    public bool IsComplete => Low == High;

    /// <summary>The light's segment count once every question needed was answered.</summary>
    public int? Result => IsComplete ? Low : null;

    /// <summary>
    /// Every probed segment up to the protocol's limit was seen. Either the light really has that many segments, or
    /// it spreads whatever it is sent across itself (Wi-Fi DreamView lights may), so a single segment can't be told apart.
    /// </summary>
    public bool ReachedUpperBound => IsComplete && Low == UpperBound && UpperBound > 1 && _answers.Count > 0 && _answers.All(a => a.Lit);

    public int QuestionsAnswered => _answers.Count;

    /// <summary>At most this many more questions are needed.</summary>
    public int QuestionsLeft => IsComplete ? 0 : (int)Math.Ceiling(Math.Log2(High - Low + 1));

    public bool CanUndo => _answers.Count > 0;

    /// <summary>0-based segment to light for the next question, or null when the count is known.</summary>
    public int? ProbeIndex
    {
        get
        {
            var (low, high) = Range();
            if (low == high)
            {
                return null;
            }

            // A probe k is useful while it is unknown whether segment k exists: low <= k <= high - 1.
            foreach (var candidate in new[] { Guess - 1, Guess })
            {
                if (candidate >= low && candidate <= high - 1 && !_answers.Any(a => a.Index == candidate))
                {
                    return candidate;
                }
            }

            // Split what is left in half: lit leaves [k + 1, high], dark leaves [low, k].
            return low + ((high - low - 1) / 2);
        }
    }

    /// <summary>Records whether the segment at <see cref="ProbeIndex"/> was seen lit.</summary>
    public void Answer(bool lit)
    {
        if (ProbeIndex is int index)
        {
            _answers.Add((index, lit));
        }
    }

    /// <summary>Takes back the last answer (a misclick).</summary>
    public void Undo()
    {
        if (_answers.Count > 0)
        {
            _answers.RemoveAt(_answers.Count - 1);
        }
    }

    /// <summary>True when the light has several segments the protocol colours separately, so there is something to count.</summary>
    public static bool CanProbe(DeviceConfig device) => device is not null && device.SegmentChannelLimit > 1;

    /// <summary>A probe for <paramref name="device"/>, guessing the model's known count (else its current count) first.</summary>
    public static SegmentCountProbe For(DeviceConfig device)
    {
        ArgumentNullException.ThrowIfNull(device);
        var limit = Math.Max(1, device.SegmentChannelLimit);
        var info = ModelCatalog.Find(device.Sku);
        int? known = device.Transport == TransportKind.Ble && info?.BleSegments is int ble ? ble : info?.Segments;
        int? guess = known is > 1 ? known : device.SegmentCount > 1 ? device.SegmentCount : null;
        return new SegmentCountProbe(limit, guess);
    }

    /// <summary>
    /// A copy of <paramref name="device"/> that sends a colour for every segment the protocol can address, so a probe
    /// frame also turns off whatever the light's real segments showed before.
    /// </summary>
    public static DeviceConfig ProbeDevice(DeviceConfig device)
    {
        ArgumentNullException.ThrowIfNull(device);
        var copy = device.Clone();
        copy.SegmentCount = Math.Max(1, device.SegmentChannelLimit);
        copy.Groups = [];
        return copy;
    }

    /// <summary>
    /// The frame for one question: segment <paramref name="index"/> white, segment 1 dim red as a reference that the
    /// light is listening, everything else off.
    /// </summary>
    public static Rgb[] Frame(int index, int length)
    {
        var frame = new Rgb[Math.Max(1, length)];
        frame[0] = ReferenceRed;
        if ((uint)index < (uint)frame.Length)
        {
            frame[index] = Rgb.White;
        }

        return frame;
    }

    /// <summary>The frame shown once the count is known: segment 1 red and the last segment green, the rest off.</summary>
    public static Rgb[] ResultFrame(int count, int length)
    {
        var frame = new Rgb[Math.Max(1, length)];
        var last = Math.Clamp(count, 1, frame.Length) - 1;
        frame[last] = new Rgb(0, 255, 0);
        frame[0] = new Rgb(255, 0, 0);
        return frame;
    }

    private static readonly Rgb ReferenceRed = new(160, 0, 0);

    private (int Low, int High) Range()
    {
        var low = 1;
        var high = UpperBound;
        foreach (var (index, lit) in _answers)
        {
            if (lit)
            {
                low = Math.Max(low, index + 1);
            }
            else
            {
                high = Math.Min(high, index);
            }
        }

        // Contradictory answers (only possible with a confused user) keep the latest knowledge consistent.
        return low <= high ? (low, high) : (high, high);
    }
}
