namespace Sparkie.Core.Color;

/// <summary>
/// The sRGB transfer curve. Screens store colours gamma-encoded, but light adds up linearly, so averages are taken
/// in linear light and encoded back afterwards: half black and half white mixes to 188, not 128.
/// </summary>
public static class Srgb
{
    private const int EncodeTableSize = 16384;
    private static readonly double[] DecodeTable = BuildDecodeTable();
    private static readonly byte[] EncodeTable = BuildEncodeTable();

    /// <summary>Linear light (0 to 1) for each 8-bit sRGB value.</summary>
    public static ReadOnlySpan<double> LinearTable => DecodeTable;

    public static double ToLinear(byte value) => DecodeTable[value];

    /// <summary>Encodes linear light (clamped to 0..1) as an 8-bit sRGB value.</summary>
    public static byte FromLinear(double linear)
    {
        if (!(linear > 0))
        {
            return 0;
        }

        if (linear >= 1)
        {
            return 255;
        }

        var encoded = linear <= 0.0031308 ? 12.92 * linear : (1.055 * Math.Pow(linear, 1 / 2.4)) - 0.055;
        return (byte)Math.Round(encoded * 255, MidpointRounding.AwayFromZero);
    }

    /// <summary>Table-based <see cref="FromLinear"/> for per-pixel work; never more than one step away from it.</summary>
    public static byte FromLinearFast(float linear)
    {
        if (!(linear > 0f))
        {
            return 0;
        }

        return linear >= 1f ? (byte)255 : EncodeTable[(int)((linear * (EncodeTableSize - 1)) + 0.5f)];
    }

    private static double[] BuildDecodeTable()
    {
        var table = new double[256];
        for (var i = 0; i < table.Length; i++)
        {
            var v = i / 255.0;
            table[i] = v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        }

        return table;
    }

    private static byte[] BuildEncodeTable()
    {
        var table = new byte[EncodeTableSize];
        for (var i = 0; i < table.Length; i++)
        {
            table[i] = FromLinear(i / (double)(EncodeTableSize - 1));
        }

        return table;
    }
}
