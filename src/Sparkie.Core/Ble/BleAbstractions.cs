namespace Sparkie.Core.Ble;

/// <summary>A GATT connection to one Govee light (implemented with WinRT on Windows).</summary>
public interface IBleLink : IAsyncDisposable
{
    string Address { get; }

    /// <summary>Largest write the connection accepts (ATT MTU minus 3).</summary>
    int MaxWriteLength { get; }

    /// <summary>Negotiated BLE connection interval in milliseconds when reported by the host platform; null when unknown.</summary>
    double? ConnectionIntervalMs => null;

    /// <summary>How long the host waits for a silent light before it gives the connection up, in milliseconds; null when unknown.</summary>
    double? LinkTimeoutMs => null;

    /// <summary>Why the host platform says the connection ended; null while it is up or when unknown.</summary>
    string? DisconnectReason => null;

    /// <summary>True while any Bluetooth link on the adapter is actively establishing a GATT connection.</summary>
    bool IsRadioConnecting => false;

    /// <summary>Raised for every notification on the Govee notify characteristic (2b10).</summary>
    event Action<byte[]>? Notification;

    event Action? Disconnected;

    /// <summary>
    /// Optional pre-connection discovery/preparation that does not need exclusive GATT access
    /// (for example, passively waiting for an unpaired light's advertisement). Runs outside the
    /// shared connect gate so offline or phone-held lights do not block other lights.
    /// </summary>
    Task PrepareAsync(CancellationToken ct) => Task.CompletedTask;

    /// <summary>Connects, finds the Govee service and subscribes to notifications.</summary>
    Task ConnectAsync(CancellationToken ct);

    /// <summary>Marks any platform-cached GATT services for this link as stale so the next attempt discovers them over the air.</summary>
    void InvalidateCachedServices() { }

    /// <summary>Marks the link as intentionally stopped so platform connection policies can release it immediately.</summary>
    void MarkIntentionalClose() { }

    /// <summary>
    /// Reads the protocol-version characteristic (2b12). Returns <see langword="null"/> only when the light does not
    /// expose characteristic 2b12; throws <see cref="IOException"/> if reading the characteristic fails.
    /// </summary>
    Task<byte[]?> ReadVersionAsync(CancellationToken ct);

    /// <summary>Writes to the Govee write characteristic (2b11) without response.</summary>
    Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct);
}

public interface IBleLinkFactory
{
    IBleLink Create(string address, bool highThroughput);

    /// <summary>
    /// Creates a lightweight one-shot link (for example, to send a single power-off frame) that skips streaming
    /// settle delays, link-speed rebalancing, and unnecessary notification subscription when <paramref name="needsNotifications"/> is false.
    /// </summary>
    IBleLink CreateOneShot(string address, bool needsNotifications) => Create(address, highThroughput: false);
}

public sealed record BleAdvertisement(string Address, string Name, short Rssi, string? Sku, bool LooksLikeGovee);

public interface IBleScanner : IDisposable
{
    event Action<BleAdvertisement>? Found;

    event Action<string>? Stopped;

    void Start();

    void Stop();
}

/// <summary>Bluetooth support offered by the host platform.</summary>
public interface IBluetoothPlatform
{
    IBleLinkFactory Links { get; }

    IBleScanner CreateScanner();

    /// <summary>Human-readable reason when Bluetooth can't be used (no adapter, radio off); null when fine.</summary>
    Task<string?> CheckAvailabilityAsync();
}
