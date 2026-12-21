using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
    private const int NoMatch = -1;
    private const int Ambiguous = -2;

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
        if (names.Count == 0 || lights.Count == 0)
        {
            return result;
        }

        var used = new bool[names.Count];
        var ids = new string[names.Count];
        var byExactId = new Dictionary<string, int>(names.Count, StringComparer.Ordinal);
        var byBleWindow = new Dictionary<string, int>(names.Count, StringComparer.Ordinal);

        for (var n = 0; n < names.Count; n++)
        {
            var id = Hex(names[n].DeviceId);
            ids[n] = id;
            if (id.Length == 0)
            {
                continue;
            }

            AddUniqueIndex(byExactId, id, n);
            for (var offset = 0; offset <= id.Length - 12; offset += 2)
            {
                AddUniqueIndex(byBleWindow, id.Substring(offset, 12), n);
            }
        }

        // Pass 1: The same device id, or one that contains the whole Bluetooth address.
        var bleAddresses = new string[lights.Count];
        var unnamedCount = lights.Count;
        for (var i = 0; i < lights.Count; i++)
        {
            var device = Hex(lights[i].DeviceId);
            var address = Hex(lights[i].BleAddress);
            bleAddresses[i] = address;

            var exactMatch = device.Length > 0 && byExactId.TryGetValue(device, out var exactIdx) ? exactIdx : NoMatch;
            var bleMatch = address.Length == 12 && byBleWindow.TryGetValue(address, out var bleIdx) ? bleIdx : NoMatch;
            var match = CombineUnique(exactMatch, bleMatch);
            if (match >= 0)
            {
                result[i] = names[match].Name;
                used[match] = true;
                unnamedCount--;
            }
        }

        if (unnamedCount == 0)
        {
            return result;
        }

        // Pass 2: The same model, with a device id containing the address's last two bytes.
        var bySkuAndTail = new Dictionary<(string Sku, string Tail), List<int>>(SkuTailComparer.Instance);
        for (var n = 0; n < names.Count; n++)
        {
            if (used[n])
            {
                continue;
            }

            var sku = names[n].Sku;
            var id = ids[n];
            if (string.IsNullOrWhiteSpace(sku) || id.Length < 4)
            {
                continue;
            }

            var trimmedSku = sku.Trim();
            for (var offset = 0; offset <= id.Length - 4; offset += 2)
            {
                var key = (trimmedSku, id.Substring(offset, 4));
                if (!bySkuAndTail.TryGetValue(key, out var bucket))
                {
                    bucket = [n];
                    bySkuAndTail[key] = bucket;
                }
                else if (bucket[^1] != n)
                {
                    bucket.Add(n);
                }
            }
        }

        for (var i = 0; i < lights.Count; i++)
        {
            if (result[i] is not null)
            {
                continue;
            }

            var sku = lights[i].Sku;
            if (string.IsNullOrWhiteSpace(sku) || Tail(lights[i], bleAddresses[i]) is not { } tail)
            {
                continue;
            }

            if (!bySkuAndTail.TryGetValue((sku.Trim(), tail), out var bucket))
            {
                continue;
            }

            var match = SingleUnused(bucket, used);
            if (match >= 0)
            {
                result[i] = names[match].Name;
                used[match] = true;
                unnamedCount--;
            }
        }

        if (unnamedCount == 0)
        {
            return result;
        }

        // Pass 3: The only light of a model, and the only name left for it.
        var skuStats = new Dictionary<string, SkuStats>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < lights.Count; i++)
        {
            var sku = lights[i].Sku;
            if (string.IsNullOrWhiteSpace(sku))
            {
                continue;
            }

            ref var stats = ref CollectionsMarshal.GetValueRefOrAddDefault(skuStats, sku.Trim(), out _);
            stats.TotalLights++;
            if (result[i] is null)
            {
                stats.UnnamedLights++;
                stats.LastUnnamedLightIndex = i;
            }
        }

        for (var n = 0; n < names.Count; n++)
        {
            var sku = names[n].Sku;
            if (string.IsNullOrWhiteSpace(sku))
            {
                continue;
            }

            ref var stats = ref CollectionsMarshal.GetValueRefOrNullRef(skuStats, sku.Trim());
            if (Unsafe.IsNullRef(ref stats))
            {
                continue;
            }

            stats.TotalNames++;
            if (!used[n])
            {
                stats.UnusedNames++;
                stats.LastUnusedNameIndex = n;
            }
        }

        foreach (var stats in skuStats.Values)
        {
            if (stats.UnnamedLights == 1 && stats.TotalLights == 1 && stats.UnusedNames == 1 && stats.TotalNames == 1)
            {
                result[stats.LastUnnamedLightIndex] = names[stats.LastUnusedNameIndex].Name;
                used[stats.LastUnusedNameIndex] = true;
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

    private static void AddUniqueIndex(Dictionary<string, int> index, string key, int nameIndex)
    {
        if (!index.TryGetValue(key, out var existing))
        {
            index[key] = nameIndex;
        }
        else if (existing != nameIndex)
        {
            index[key] = Ambiguous;
        }
    }

    private static int CombineUnique(int first, int second)
    {
        if (first == Ambiguous || second == Ambiguous)
        {
            return NoMatch;
        }

        if (first >= 0 && second >= 0)
        {
            return first == second ? first : NoMatch;
        }

        return first >= 0 ? first : second;
    }

    private static int SingleUnused(List<int> bucket, bool[] used)
    {
        var found = NoMatch;
        foreach (var index in bucket)
        {
            if (used[index])
            {
                continue;
            }

            if (found >= 0)
            {
                return NoMatch;
            }

            found = index;
        }

        return found;
    }

    /// <summary>The last two bytes of the light's Bluetooth address, or of its Bluetooth name.</summary>
    private static string? Tail(LightIdentity light, string normalizedBleAddress)
    {
        if (normalizedBleAddress.Length == 12)
        {
            return normalizedBleAddress[^4..];
        }

        var match = light.BleName is null ? null : BluetoothName().Match(light.BleName.Trim());
        return match is { Success: true } ? match.Groups["tail"].Value.ToUpperInvariant() : null;
    }

    private struct SkuStats
    {
        public int TotalLights;
        public int UnnamedLights;
        public int LastUnnamedLightIndex;
        public int TotalNames;
        public int UnusedNames;
        public int LastUnusedNameIndex;
    }

    private sealed class SkuTailComparer : IEqualityComparer<(string Sku, string Tail)>
    {
        public static readonly SkuTailComparer Instance = new();

        public bool Equals((string Sku, string Tail) x, (string Sku, string Tail) y) =>
            StringComparer.OrdinalIgnoreCase.Equals(x.Sku, y.Sku) &&
            StringComparer.Ordinal.Equals(x.Tail, y.Tail);

        public int GetHashCode((string Sku, string Tail) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Sku),
                StringComparer.Ordinal.GetHashCode(obj.Tail));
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
