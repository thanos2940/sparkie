using System.Collections.Concurrent;
using Sparkie.Core.Ble;
using Sparkie.Core.Protocol;
using Sparkie.Core.Tests.Fakes;

namespace Sparkie.App.Tests.Fakes;

/// <summary>Bluetooth that "finds" a fixed set of advertisements and accepts every write.</summary>
public sealed class FakeBluetooth : IBluetoothPlatform, IBleLinkFactory
{
    private int _writes;

    public List<BleAdvertisement> Advertisements { get; } = [];

    public int Writes => Volatile.Read(ref _writes);

    /// <summary>Every light answers segment readback (AA A5) with this many segments; null leaves it unanswered.</summary>
    public int? SegmentReadbackCount { get; set; }

    /// <summary>Plain frames written to any light, in order.</summary>
    public ConcurrentQueue<byte[]> Frames { get; } = new();

    public IBleLinkFactory Links => this;

    public IBleLink Create(string address, bool highThroughput) => new Link(this, address);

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

        public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            Interlocked.Increment(ref owner._writes);
            var span = data.Span;
            owner.Frames.Enqueue(data.ToArray());
            if (span.Length >= 3 && span[0] == GoveeBle.HeadQuery && span[1] == GoveeBle.CmdSegmentReadback && owner.SegmentReadbackCount is int count)
            {
                var page = FakeReadback.Page(span[2], count);
                _ = Task.Run(() => Notification?.Invoke(page), CancellationToken.None);
            }

            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            _ = Disconnected;
            return ValueTask.CompletedTask;
        }
    }
}
