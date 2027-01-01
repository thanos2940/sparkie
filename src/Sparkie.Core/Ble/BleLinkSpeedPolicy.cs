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
    private readonly Dictionary<object, ulong> _preparing = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<ulong, TimeSpan> _countUntil = [];

    /// <summary>
    /// The link has started preparing to connect (before hearing the light on the radio). Counts toward the
    /// light limit immediately so 3+ lights starting together negotiate Balanced on their first connect, without
    /// erasing any active <see cref="CountAfterLoss"/> window if preparation fails.
    /// </summary>
    public void Preparing(object link, ulong address)
    {
        if (!_links.ContainsKey(link))
        {
            _preparing[link] = address;
        }
    }

    /// <summary>The light answered or advertised, so <paramref name="link"/> is about to connect to it.</summary>
    public void Found(object link, ulong address)
    {
        _preparing.Remove(link);
        _links[link] = address;
        _countUntil.Remove(address);
    }

    /// <summary>
    /// The link was closed. Does nothing for a link that never found its light (beyond clearing any pre-connect
    /// preparation reservation without touching <see cref="CountAfterLoss"/>), or that was closed before.
    /// Returns true when the light still counts during <see cref="CountAfterLoss"/> so the caller should rebalance later.
    /// </summary>
    public bool Closed(object link, TimeSpan now, bool intentional = false)
    {
        if (_preparing.Remove(link))
        {
            return false;
        }

        if (!_links.Remove(link, out var address))
        {
            return false;
        }

        if (intentional)
        {
            _countUntil.Remove(address);
            return false;
        }

        // A new link to the same light may already be there.
        if (!_links.ContainsValue(address))
        {
            _countUntil[address] = now + CountAfterLoss;
            return true;
        }

        return false;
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

        if (_preparing.Count == 0)
        {
            return _links.Values.Distinct().Count() + _countUntil.Count;
        }

        var addresses = new HashSet<ulong>();
        foreach (var address in _links.Values)
        {
            addresses.Add(address);
        }

        foreach (var address in _preparing.Values)
        {
            addresses.Add(address);
        }

        foreach (var address in _countUntil.Keys)
        {
            addresses.Add(address);
        }

        return addresses.Count;
    }
}
