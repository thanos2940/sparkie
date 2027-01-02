using System.Collections.Concurrent;

namespace Sparkie.Core.Ble;

/// <summary>
/// Shared in-process memory of each Bluetooth light's last proven safe message rate and connection interval,
/// keyed by normalized Bluetooth address so recreating a <see cref="BleLightOutput"/> (e.g. sync toggle or
/// non-mode setting edit) preserves the learnt ceiling instead of re-triggering rate-induced drop loops.
/// </summary>
internal sealed class BleRateMemory
{
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

    public bool TryGet(string address, out double rate, out double? intervalMs)
    {
        var key = BleAddress.Normalize(address);
        if (key.Length > 0 && _entries.TryGetValue(key, out var entry))
        {
            rate = entry.Rate;
            intervalMs = entry.IntervalMs;
            return true;
        }

        rate = 0;
        intervalMs = null;
        return false;
    }

    public void Remember(string address, double rate, double? intervalMs)
    {
        var key = BleAddress.Normalize(address);
        if (key.Length == 0 || !double.IsFinite(rate) || rate <= 0)
        {
            return;
        }

        _entries[key] = new Entry(rate, intervalMs is > 0 ? intervalMs : null);
    }

    public void Clear(string address)
    {
        var key = BleAddress.Normalize(address);
        if (key.Length > 0)
        {
            _entries.TryRemove(key, out _);
        }
    }

    private readonly record struct Entry(double Rate, double? IntervalMs);
}
