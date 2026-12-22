namespace Sparkie.Core.Ble;

/// <summary>
/// Decides whether Bluetooth links may ask for the fast connection mode. Windows warns that this mode reduces how many
/// connections the adapter can hold: with three lights, two fast ones starved the third until it dropped.
/// <para>
/// So a light counts from the moment it is found, before it connects, until a while after its connection ended. The
/// other links then don't switch to the fast mode just when a dropped light needs the radio to come back.
/// </para>
/// Not thread-safe.
/// </summary>
internal sealed class BleLinkSpeedPolicy
{
    /// <summary>With more lights than this, every link uses the balanced mode.</summary>
    public const int MaxFastLights = 2;

    /// <summary>How long a light still counts after its connection ended.</summary>
    public static readonly TimeSpan CountAfterLoss = TimeSpan.FromMinutes(2);

    private readonly Dictionary<object, ulong> _links = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<ulong, TimeSpan> _countUntil = [];

    /// <summary>The light answered or advertised, so <paramref name="link"/> is about to connect to it.</summary>
    public void Found(object link, ulong address)
    {
        _links[link] = address;
        _countUntil.Remove(address);
    }

    /// <summary>
    /// The link was closed. Does nothing for a link that never found its light, or that was closed before.
    /// When <paramref name="keepCounting"/> is true (an unexpected drop or failed connect), the light still counts for
    /// <see cref="CountAfterLoss"/> so sibling links don't switch back to fast mode while it reconnects; an intentional
    /// stop clears it immediately.
    /// </summary>
    public bool Closed(object link, TimeSpan now, bool keepCounting = true)
    {
        if (!_links.Remove(link, out var address))
        {
            return false;
        }

        if (!keepCounting)
        {
            _countUntil.Remove(address);
            return false;
        }

        // A new link to the same light may already be there.
        if (!_links.ContainsValue(address))
        {
            _countUntil[address] = now + CountAfterLoss;
        }

        return true;
    }

    public int CountLights(TimeSpan now)
    {
        foreach (var (address, until) in _countUntil)
        {
            if (now >= until)
            {
                _countUntil.Remove(address);
            }
        }

        return _links.Values.Distinct().Count() + _countUntil.Count;
    }
}
