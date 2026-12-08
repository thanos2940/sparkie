using System.Text;
using System.Text.RegularExpressions;
using Sparkie.Core.Devices;

namespace Sparkie.Core.Cloud;

/// <summary>What Sparkie knows about a light that can identify it in Govee's list.</summary>
/// <param name="DeviceId">Govee device id, which Wi-Fi lights report on the LAN.</param>
/// <param name="BleAddress">Bluetooth address.</param>
/// <param name="Sku">Model number.</param>
/// <param name="BleName">Bluetooth name such as "ihoment_H6008_E14F", whose last four characters end the light's address.</param>
public readonly record struct LightIdentity(string? DeviceId, string? BleAddress, string? Sku, string? BleName = null);

/// <summary>Matches names from the Govee Home app to the lights Sparkie sees.</summary>
public static partial class GoveeNameMatcher
{
    /// <summary>
    /// The Govee Home name of each light, or null. Matches, from the most to the least certain: the same device id (Wi-Fi
    /// lights); a device id that contains the light's Bluetooth address (true of many models); the same model with a
    /// device id containing the last two bytes of the Bluetooth address (the four characters that end names like
    /// ihoment_H6008_E14F); and the only light of a model with the only name for that model. The first two identify a
    /// light, so a light added over both Wi-Fi and Bluetooth gets its name twice; the guesses only use names left over.
    /// </summary>
    public static string?[] Match(IReadOnlyList<GoveeName> names, IReadOnlyList<LightIdentity> lights)
    {
        ArgumentNullException.ThrowIfNull(names);
        ArgumentNullException.ThrowIfNull(lights);
        var result = new string?[lights.Count];
        var used = new bool[names.Count];
        var ids = names.Select(n => Hex(n.DeviceId)).ToArray();

        // The same device id, or one that contains the whole Bluetooth address.
        for (var i = 0; i < lights.Count; i++)
        {
            var device = Hex(lights[i].DeviceId);
            var address = Hex(lights[i].BleAddress);
            var match = Single(names.Count, n =>
                ids[n].Length > 0 &&
                ((device.Length > 0 && ids[n] == device) || (address.Length == 12 && ContainsBytes(ids[n], address))));
            if (match >= 0)
            {
                result[i] = names[match].Name;
                used[match] = true;
            }
        }

        // The same model, with a device id containing the address's last two bytes.
        for (var i = 0; i < lights.Count; i++)
        {
            if (result[i] is not null || Tail(lights[i]) is not { } tail)
            {
                continue;
            }

            var sku = lights[i].Sku;
            var match = Single(names.Count, n => !used[n] && SameSku(names[n].Sku, sku) && ContainsBytes(ids[n], tail));
            if (match >= 0)
            {
                result[i] = names[match].Name;
                used[match] = true;
            }
        }

        // The only light of a model, and the only name left for it.
        foreach (var model in lights.Select(l => l.Sku).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var unnamed = Enumerable.Range(0, lights.Count).Where(i => result[i] is null && SameSku(lights[i].Sku, model)).ToList();
            var models = Enumerable.Range(0, lights.Count).Count(i => SameSku(lights[i].Sku, model));
            var left = Enumerable.Range(0, names.Count).Where(n => !used[n] && SameSku(names[n].Sku, model)).ToList();
            var listed = names.Count(n => SameSku(n.Sku, model));
            if (unnamed.Count == 1 && models == 1 && left.Count == 1 && listed == 1)
            {
                result[unnamed[0]] = names[left[0]].Name;
                used[left[0]] = true;
            }
        }

        return result;
    }

    /// <summary>
    /// The last four characters of a Bluetooth address or device id ("E14F"), which tell lights of one model apart the
    /// way the Govee app's Bluetooth names do. Empty when there is nothing to go on.
    /// </summary>
    public static string ShortId(string? addressOrId)
    {
        var hex = Hex(addressOrId);
        return hex.Length >= 8 ? hex[^4..] : string.Empty;
    }

    /// <summary>
    /// True for names nobody chose: Bluetooth names (ihoment_H6008_E14F), "Govee H6008", a model's catalogue name and
    /// the names Sparkie gives (with or without a short id like " (E14F)"). Names from the Govee Home app replace
    /// these, but never a name typed in Sparkie.
    /// </summary>
    public static bool LooksAutomatic(string? name, string? sku)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return true;
        }

        var text = ShortIdSuffix().Replace(name.Trim(), string.Empty);
        if (BluetoothName().IsMatch(text) || DefaultName().IsMatch(text))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(sku))
        {
            return false;
        }

        sku = sku.Trim();
        return text.Equals(sku, StringComparison.OrdinalIgnoreCase) ||
            text.Equals($"Govee {sku}", StringComparison.OrdinalIgnoreCase) ||
            (ModelCatalog.Find(sku)?.Name is { } model && text.Equals(model, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The hex digits of an address or id, upper case ("A4C138..."); empty when it has other letters.</summary>
    internal static string Hex(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var hex = new StringBuilder(text.Length);
        foreach (var c in text.Trim())
        {
            if (Uri.IsHexDigit(c))
            {
                hex.Append(char.ToUpperInvariant(c));
            }
            else if (c is not (':' or '-' or ' '))
            {
                // Not an address or id (an IP address, say).
                return string.Empty;
            }
        }

        return hex.Length % 2 == 0 ? hex.ToString() : string.Empty;
    }

    /// <summary>Whether whole bytes of <paramref name="id"/> spell <paramref name="part"/> (both as hex digits).</summary>
    private static bool ContainsBytes(string id, string part)
    {
        if (part.Length == 0)
        {
            return false;
        }

        for (var at = id.IndexOf(part, StringComparison.Ordinal); at >= 0; at = id.IndexOf(part, at + 1, StringComparison.Ordinal))
        {
            if (at % 2 == 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The last two bytes of the light's Bluetooth address, or of its Bluetooth name.</summary>
    private static string? Tail(LightIdentity light)
    {
        var address = Hex(light.BleAddress);
        if (address.Length == 12)
        {
            return address[^4..];
        }

        var match = light.BleName is null ? null : BluetoothName().Match(light.BleName.Trim());
        return match is { Success: true } ? match.Groups["tail"].Value.ToUpperInvariant() : null;
    }

    private static bool SameSku(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b) && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>The one index that matches, or -1 when none or several do.</summary>
    private static int Single(int count, Func<int, bool> matches)
    {
        var found = -1;
        for (var i = 0; i < count; i++)
        {
            if (matches(i))
            {
                if (found >= 0)
                {
                    return -1;
                }

                found = i;
            }
        }

        return found;
    }

    /// <summary>Names Govee lights advertise over Bluetooth: ihoment_H6008_E14F, Govee_H617C_6B18, GBK_H6127_1A2B.</summary>
    [GeneratedRegex(@"^(ihoment|govee|gbk|minger|gvh)[_ -]?h?[0-9][0-9a-z]{3,4}[_ -](?<tail>[0-9a-f]{4})$", RegexOptions.IgnoreCase)]
    private static partial Regex BluetoothName();

    /// <summary>Names Sparkie gives lights added by hand.</summary>
    [GeneratedRegex(@"^Light \d+$", RegexOptions.IgnoreCase)]
    private static partial Regex DefaultName();

    /// <summary>The short id Sparkie adds to tell lights of one model apart: " (E14F)".</summary>
    [GeneratedRegex(@"\s*\([0-9a-f]{4}\)$", RegexOptions.IgnoreCase)]
    private static partial Regex ShortIdSuffix();
}
