using Sparkie.Core.Ble;

namespace Sparkie.App.Tests.Fakes;

/// <summary>Bluetooth that "finds" a fixed set of advertisements and accepts every write.</summary>
public sealed class FakeBluetooth : IBluetoothPlatform, IBleLinkFactory
{
    public List<BleAdvertisement> Advertisements { get; } = [];

    public int Writes;

    public IBleLinkFactory Links => this;

    public IBleLink Create(string address) => new Link(this, address);

    public IBleScanner CreateScanner() => new Scanner(this);

    public Task<string?> CheckAvailabilityAsync() => Task.FromResult<string?>(null);

    private sealed class Scanner(FakeBluetooth owner) : IBleScanner
    {
        public event Action<BleAdvertisement>? Found;

        public event Action<string>? Stopped;

        public void Start() => Task.Run(() =>
        {
            foreach (var advertisement in owner.Advertisements)
            {
                Found?.Invoke(advertisement);
            }
        });

        public void Stop() => Stopped?.Invoke(string.Empty);

        public void Dispose()
        {
        }
    }

    private sealed class Link(FakeBluetooth owner, string address) : IBleLink
    {
        public string Address { get; } = address;

        public int MaxWriteLength => 20;

        public event Action<byte[]>? Notification;

        public event Action? Disconnected;

        public Task ConnectAsync(CancellationToken ct) => Task.Delay(50, ct);

        public Task<byte[]?> ReadVersionAsync(CancellationToken ct) => Task.FromResult<byte[]?>(null);

        public Task WriteAsync(byte[] data, CancellationToken ct)
        {
            Interlocked.Increment(ref owner.Writes);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            _ = Notification;
            _ = Disconnected;
            return ValueTask.CompletedTask;
        }
    }
}
