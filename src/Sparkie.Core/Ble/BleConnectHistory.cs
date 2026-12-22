namespace Sparkie.Core.Ble;

/// <summary>How the latest connection attempt on this PC's Bluetooth adapter went. Shared by every Bluetooth output.</summary>
internal sealed class BleConnectHistory
{
    private volatile bool _lastFailed;

    /// <summary>The next attempt then gets more room on the radio (see <see cref="BleSibling.ConnectingAfterFailure"/>).</summary>
    public bool LastFailed
    {
        get => _lastFailed;
        set => _lastFailed = value;
    }
}
