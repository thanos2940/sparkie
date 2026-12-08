using System.Globalization;
using System.Text;

namespace Sparkie.Core.Ble;

/// <summary>Parses and formats 48-bit Bluetooth device addresses ("A4:C1:38:12:34:56").</summary>
public static class BleAddress
{
    public static bool TryParse(string? text, out ulong address)
    {
        address = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var hex = new StringBuilder(12);
        foreach (var c in text.Trim())
        {
            if (Uri.IsHexDigit(c))
            {
                hex.Append(c);
            }
            else if (c is not (':' or '-' or '.' or ' '))
            {
                return false;
            }
        }

        return hex.Length == 12 &&
            ulong.TryParse(hex.ToString(), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out address);
    }

    public static string Format(ulong address)
    {
        Span<char> text = stackalloc char[17];
        for (var i = 0; i < 6; i++)
        {
            var b = (byte)(address >> (8 * (5 - i)));
            text[i * 3] = "0123456789ABCDEF"[b >> 4];
            text[(i * 3) + 1] = "0123456789ABCDEF"[b & 0xF];
            if (i < 5)
            {
                text[(i * 3) + 2] = ':';
            }
        }

        return new string(text);
    }

    /// <summary>Canonical upper-case colon form, or the trimmed input when it isn't an address.</summary>
    public static string Normalize(string? text) =>
        TryParse(text, out var address) ? Format(address) : (text ?? string.Empty).Trim();
}
