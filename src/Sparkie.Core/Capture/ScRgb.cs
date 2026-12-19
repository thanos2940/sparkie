using Sparkie.Core.Color;

namespace Sparkie.Core.Capture;

/// <summary>
/// Converts an HDR desktop to the 8-bit sRGB the rest of Sparkie works in. With HDR on, Windows composes the desktop
/// in scRGB: linear light in 16-bit floats, where 1.0 is 80 nits and SDR content is shown at the "SDR content
/// brightness" level. Dividing by that level maps SDR white to full brightness, so ordinary content comes out the
/// colours it has in SDR instead of washed out. Brighter HDR highlights are scaled down to full brightness without
/// changing their hue, and colours outside the sRGB gamut are clipped.
/// </summary>
public static class ScRgb
{
    /// <summary>The scRGB value of SDR white when Windows can't say: 200 nits, inside Windows' 80 to 480 range.</summary>
    public const float DefaultSdrWhite = 2.5f;

    /// <summary>Converts RGBA half-float pixels to BGRA bytes. <paramref name="sdrWhite"/> is SDR white in scRGB units (nits / 80).</summary>
    public static void ToBgra(ReadOnlySpan<Half> rgba, Span<byte> bgra, float sdrWhite) =>
        ToBgra(rgba, bgra, sdrWhite, softShoulder: false);

    /// <summary>
    /// Converts RGBA half-float pixels to BGRA bytes. When <paramref name="softShoulder"/> is true, applies a smooth
    /// hue-preserving highlight shoulder above 0.85 so HDR specular highlights stay distinct from SDR white.
    /// </summary>
    public static void ToBgra(ReadOnlySpan<Half> rgba, Span<byte> bgra, float sdrWhite, bool softShoulder)
    {
        var scale = 1f / Math.Max(sdrWhite, 0.01f);
        var pixels = Math.Min(rgba.Length, bgra.Length) / 4;
        for (var i = 0; i < pixels; i++)
        {
            var s = i * 4;
            var r = Positive((float)rgba[s] * scale);
            var g = Positive((float)rgba[s + 1] * scale);
            var b = Positive((float)rgba[s + 2] * scale);
            var peak = Math.Max(r, Math.Max(g, b));
            if (softShoulder)
            {
                const float knee = 0.85f;
                if (peak > knee)
                {
                    var excess = peak - knee;
                    var compressed = knee + (0.15f * excess / (excess + 0.35f));
                    var k = compressed / peak;
                    r *= k;
                    g *= k;
                    b *= k;
                }
            }
            else if (peak > 1f)
            {
                var k = 1f / peak;
                r *= k;
                g *= k;
                b *= k;
            }

            bgra[s] = Srgb.FromLinearFast(b);
            bgra[s + 1] = Srgb.FromLinearFast(g);
            bgra[s + 2] = Srgb.FromLinearFast(r);
            bgra[s + 3] = 255;
        }
    }

    private static float Positive(float v) => v > 0f ? Math.Min(v, (float)Half.MaxValue) : 0f;
}
