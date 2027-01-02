using System.Globalization;

namespace Sparkie.Core.Telemetry;

/// <summary>
/// Turns Windows' per-process GPU engine counters into one load figure, the way Task Manager does: usage is added up
/// across processes for each engine (3D, copy, video decode…), and the busiest engine of one graphics card is the load.
/// Adding engines or cards together would report an almost idle PC as fully loaded.
/// </summary>
internal sealed class GpuEngineLoad
{
    private EngineUsage[] _engines = new EngineUsage[32];
    private int _count;

    public void Reset() => _count = 0;

    /// <param name="instance">Counter instance, e.g. <c>pid_1234_luid_0x00000000_0x0000C2E4_phys_0_eng_3_engtype_3D</c>.</param>
    /// <param name="percent">Usage of that engine by that process.</param>
    /// <returns>False when the instance or its value can't be used.</returns>
    public bool Add(ReadOnlySpan<char> instance, double percent)
    {
        if (!double.IsFinite(percent) || !TryParse(instance, out var luid, out var physical, out var engine))
        {
            return false;
        }

        percent = Math.Max(0.0, percent);
        for (var i = 0; i < _count; i++)
        {
            ref var usage = ref _engines[i];
            if (usage.Luid == luid && usage.Physical == physical && usage.Engine == engine)
            {
                usage.Percent += percent;
                return true;
            }
        }

        if (_count == _engines.Length)
        {
            Array.Resize(ref _engines, _engines.Length * 2);
        }

        _engines[_count++] = new EngineUsage { Luid = luid, Physical = physical, Engine = engine, Percent = percent };
        return true;
    }

    /// <summary>
    /// Load (0..100) of the busiest engine on <paramref name="preferredLuid"/>, or on any graphics card when that one
    /// isn't listed. Null when nothing was added.
    /// </summary>
    public double? GetBusiest(long? preferredLuid)
    {
        var preferred = -1.0;
        var any = -1.0;
        for (var i = 0; i < _count; i++)
        {
            ref readonly var usage = ref _engines[i];
            any = Math.Max(any, usage.Percent);
            if (usage.Luid == preferredLuid)
            {
                preferred = Math.Max(preferred, usage.Percent);
            }
        }

        var busiest = preferred >= 0 ? preferred : any;
        return busiest >= 0 ? Math.Min(busiest, 100.0) : null;
    }

    public static long CombineLuid(int highPart, uint lowPart) => ((long)highPart << 32) | lowPart;

    private static bool TryParse(ReadOnlySpan<char> instance, out long luid, out int physical, out int engine)
    {
        luid = 0;
        physical = 0;
        engine = 0;
        return TryTakeAfter(ref instance, "luid_0x", out var high)
            && uint.TryParse(high, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var highPart)
            && TryTakeAfter(ref instance, "0x", out var low)
            && uint.TryParse(low, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var lowPart)
            && TryTakeAfter(ref instance, "phys_", out var phys)
            && int.TryParse(phys, NumberStyles.None, CultureInfo.InvariantCulture, out physical)
            && TryTakeAfter(ref instance, "eng_", out var eng)
            && int.TryParse(eng, NumberStyles.None, CultureInfo.InvariantCulture, out engine)
            && Combine(highPart, lowPart, out luid);
    }

    private static bool Combine(uint high, uint low, out long luid)
    {
        luid = CombineLuid(unchecked((int)high), low);
        return true;
    }

    /// <summary>Takes the text between <paramref name="marker"/> and the next underscore, and moves past it.</summary>
    private static bool TryTakeAfter(ref ReadOnlySpan<char> text, ReadOnlySpan<char> marker, out ReadOnlySpan<char> value)
    {
        value = default;
        var start = text.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
        {
            return false;
        }

        text = text[(start + marker.Length)..];
        var end = text.IndexOf('_');
        value = end < 0 ? text : text[..end];
        text = end < 0 ? default : text[(end + 1)..];
        return !value.IsEmpty;
    }

    private struct EngineUsage
    {
        public long Luid;
        public int Physical;
        public int Engine;
        public double Percent;
    }
}

/// <summary>Status codes that come with each formatted Windows performance counter value.</summary>
internal static class PdhCounterStatus
{
    public const uint ValidData = 0;
    public const uint NewData = 1;

    /// <summary>Windows reports <see cref="NewData"/> for a good value whose instance has changed since the last read.</summary>
    public static bool IsUsable(uint status) => status is ValidData or NewData;
}
