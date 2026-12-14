using System.Globalization;
using Avalonia.Media;

namespace Sparkie.App.Controls;

/// <summary>
/// Label text laid out once and kept between renders. The previews redraw up to 30 times a second while the lights
/// sync, and their labels (segment numbers) rarely change, so shaping every label on every frame is wasted work.
/// </summary>
internal sealed class TextLayoutCache
{
    /// <summary>Entries kept before the cache starts over (labels are short; a few hundred cover any light).</summary>
    private const int MaxEntries = 768;

    private static readonly string[] Numbers = Enumerable.Range(0, 512).Select(i => i.ToString(CultureInfo.InvariantCulture)).ToArray();

    private readonly Dictionary<(string Text, int QuarterPoints, IBrush Brush), FormattedText> _entries = [];
    private readonly Typeface _typeface;

    public TextLayoutCache(Typeface typeface) => _typeface = typeface;

    /// <summary><paramref name="value"/> as text, without allocating for the numbers segment labels use.</summary>
    public static string Number(int value) =>
        (uint)value < (uint)Numbers.Length ? Numbers[value] : value.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// <paramref name="text"/> laid out at <paramref name="size"/> (rounded to a quarter point) in <paramref name="brush"/>,
    /// which must be a shared brush rather than one made for each render.
    /// </summary>
    public FormattedText Get(string text, double size, IBrush brush)
    {
        var quarter = (int)Math.Round(Math.Clamp(double.IsFinite(size) ? size : 10, 1, 200) * 4);
        var key = (text, quarter, brush);
        if (!_entries.TryGetValue(key, out var formatted))
        {
            if (_entries.Count >= MaxEntries)
            {
                _entries.Clear();
            }

            formatted = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _typeface, quarter / 4.0, brush);
            _entries[key] = formatted;
        }

        return formatted;
    }
}
