using Avalonia.Media;
using Avalonia.Media.Immutable;
using Sparkie.Core.Color;

namespace Sparkie.App.Controls;

/// <summary>
/// Solid colour brushes kept between renders so 30 Hz preview and strip controls do not allocate a fresh brush for
/// every segment on every frame.
/// </summary>
internal sealed class BrushCache
{
    private const int MaxEntries = 512;

    private readonly Dictionary<uint, ImmutableSolidColorBrush> _entries = [];

    /// <summary>A cached immutable brush for the given ARGB colour.</summary>
    public ImmutableSolidColorBrush Get(byte a, byte r, byte g, byte b)
    {
        var key = ((uint)a << 24) | ((uint)r << 16) | ((uint)g << 8) | b;
        if (!_entries.TryGetValue(key, out var brush))
        {
            if (_entries.Count >= MaxEntries)
            {
                _entries.Clear();
            }

            brush = new ImmutableSolidColorBrush(Color.FromArgb(a, r, g, b));
            _entries[key] = brush;
        }

        return brush;
    }

    /// <summary>A cached opaque immutable brush for <paramref name="color"/>.</summary>
    public ImmutableSolidColorBrush Get(Rgb color) => Get(0xFF, color.R, color.G, color.B);
}
