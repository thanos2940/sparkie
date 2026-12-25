using System.Collections.Concurrent;
using Sparkie.Core.Ble;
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

    /// <summary>Optional delay injected when disposing a BLE link (simulates slow active teardown).</summary>
    public TimeSpan DisposeDelay { get; set; }

    /// <summary>Plain frames written to any light, in order.</summary>
    public ConcurrentQueue<byte[]> Frames { get; } = new();

    /// <summary>Addresses passed to ConnectAsync, in order.</summary>
    public ConcurrentQueue<string> ConnectedAddresses { get; } = new();

    /// <summary>Optional hook invoked during ConnectAsync(address, ct) to simulate delays, timeouts, or errors.</summary>
    public Func<string, CancellationToken, Task>? OnConnectAsync { get; set; }

    /// <summary>Optional hook invoked before a simulated BLE frame write completes (for simulating transport errors in tests).</summary>
    public Func<string, ReadOnlyMemory<byte>, CancellationToken, Task>? OnWriteAsync { get; set; }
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

    private sealed class Link : IBleLink
    {
        private readonly FakeBluetooth _owner;
        private readonly FakeBleLink _inner;

        public Link(FakeBluetooth owner, string address)
        {
            _owner = owner;
            _inner = new FakeBleLink
            {
                MaxWriteLength = 20,
                ConnectDelay = TimeSpan.FromMilliseconds(50),
                SegmentReadbackCount = owner.SegmentReadbackCount,
            };
            _inner.Create(address, highThroughput: false);
        }

        public string Address => _inner.Address;

        public int MaxWriteLength => _inner.MaxWriteLength;

        public event Action<byte[]>? Notification
        {
            add => _inner.Notification += value;
            remove => _inner.Notification -= value;
        }

        public event Action? Disconnected
        {
            add => _inner.Disconnected += value;
            remove => _inner.Disconnected -= value;
        }

        public async Task ConnectAsync(CancellationToken ct)
        {
            _owner.ConnectedAddresses.Enqueue(Address);
            if (_owner.OnConnectAsync is { } onConnect)
            {
                await onConnect(Address, ct).ConfigureAwait(false);
            }

            await _inner.ConnectAsync(ct).ConfigureAwait(false);
        }

        public Task<byte[]?> ReadVersionAsync(CancellationToken ct) => _inner.ReadVersionAsync(ct);

        public async Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            if (_owner.OnWriteAsync is { } hook)
            {
                await hook(Address, data, ct).ConfigureAwait(false);
            }

            _inner.SegmentReadbackCount = _owner.SegmentReadbackCount;
            await _inner.WriteAsync(data, ct).ConfigureAwait(false);
            Interlocked.Increment(ref _owner._writes);
            while (_inner.Frames.TryDequeue(out var frame))
            {
                _owner.Frames.Enqueue(frame);
            }
        }

        public async ValueTask DisposeAsync()
        {
            var delay = _owner.DisposeDelay;
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay).ConfigureAwait(false);
            }

            await _inner.DisposeAsync().ConfigureAwait(false);
        }
    }
}
