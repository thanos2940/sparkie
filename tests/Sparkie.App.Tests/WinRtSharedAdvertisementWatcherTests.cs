#if WINDOWS
using Sparkie.Platform.Windows.Bluetooth;
using Windows.Devices.Bluetooth;
using Xunit;

namespace Sparkie.App.Tests;

public sealed class WinRtSharedAdvertisementWatcherTests
{
    private const ulong Address1 = 0xA4C138000001;
    private const ulong Address2 = 0xA4C138000002;
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Stale_watcher_stopped_with_success_does_not_abort_waiter_on_new_watcher()
    {
        var factory = new FakeAdvertisementWatcherFactory();
        var coordinator = new SharedAdvertisementWatcherCoordinator(factory);
        var ct = TestContext.Current.CancellationToken;

        var wait1 = coordinator.WaitForAsync(Address1, WaitTimeout, ct);
        var watcher1 = Assert.Single(factory.Created);
        Assert.Equal(1, watcher1.StartCount);

        watcher1.EmitReceived(Address1, BluetoothAddressType.Public);
        Assert.Equal(BluetoothAddressType.Public, await wait1);
        Assert.Equal(1, watcher1.StopCount);

        var wait2 = coordinator.WaitForAsync(Address2, WaitTimeout, ct);
        Assert.Equal(2, factory.Created.Count);
        var watcher2 = factory.Created[1];
        Assert.Equal(1, watcher2.StartCount);

        // Simulate an in-flight Stopped callback from the retired watcher arriving after watcher2 started.
        watcher1.EmitLateStopped(BluetoothError.Success);

        Assert.False(wait2.IsCompleted);
        Assert.Equal(0, watcher2.StopCount);

        watcher2.EmitReceived(Address2, BluetoothAddressType.Random);
        Assert.Equal(BluetoothAddressType.Random, await wait2);
        Assert.Equal(1, watcher2.StopCount);
    }

    [Fact]
    public async Task Stale_watcher_stopped_with_error_does_not_abort_waiter_on_new_watcher()
    {
        var factory = new FakeAdvertisementWatcherFactory();
        var coordinator = new SharedAdvertisementWatcherCoordinator(factory);
        var ct = TestContext.Current.CancellationToken;

        var wait1 = coordinator.WaitForAsync(Address1, WaitTimeout, ct);
        var watcher1 = Assert.Single(factory.Created);

        watcher1.EmitReceived(Address1, BluetoothAddressType.Public);
        Assert.Equal(BluetoothAddressType.Public, await wait1);
        Assert.Equal(1, watcher1.StopCount);

        var wait2 = coordinator.WaitForAsync(Address2, WaitTimeout, ct);
        Assert.Equal(2, factory.Created.Count);
        var watcher2 = factory.Created[1];

        watcher1.EmitLateStopped(BluetoothError.RadioNotAvailable);

        Assert.False(wait2.IsCompleted);
        Assert.Equal(0, watcher2.StopCount);

        watcher2.EmitReceived(Address2, BluetoothAddressType.Public);
        Assert.Equal(BluetoothAddressType.Public, await wait2);
        Assert.Equal(1, watcher2.StopCount);
    }

    [Fact]
    public async Task Active_watcher_stopped_with_success_completes_active_waiters_with_null()
    {
        var factory = new FakeAdvertisementWatcherFactory();
        var coordinator = new SharedAdvertisementWatcherCoordinator(factory);
        var ct = TestContext.Current.CancellationToken;

        var wait1 = coordinator.WaitForAsync(Address1, WaitTimeout, ct);
        var wait2 = coordinator.WaitForAsync(Address2, WaitTimeout, ct);
        var watcher1 = Assert.Single(factory.Created);

        watcher1.EmitStopped(BluetoothError.Success);

        Assert.Null(await wait1);
        Assert.Null(await wait2);

        // Subsequent waiter starts a fresh watcher after the previous active watcher stopped.
        var wait3 = coordinator.WaitForAsync(Address1, WaitTimeout, ct);
        Assert.Equal(2, factory.Created.Count);
        var watcher2 = factory.Created[1];

        watcher2.EmitReceived(Address1, BluetoothAddressType.Public);
        Assert.Equal(BluetoothAddressType.Public, await wait3);
        Assert.Equal(1, watcher2.StopCount);
    }

    [Fact]
    public async Task Active_watcher_stopped_with_error_faults_active_waiters_with_io_exception()
    {
        var factory = new FakeAdvertisementWatcherFactory();
        var coordinator = new SharedAdvertisementWatcherCoordinator(factory);
        var ct = TestContext.Current.CancellationToken;

        var wait1 = coordinator.WaitForAsync(Address1, WaitTimeout, ct);
        var wait2 = coordinator.WaitForAsync(Address2, WaitTimeout, ct);
        var watcher1 = Assert.Single(factory.Created);

        watcher1.EmitStopped(BluetoothError.RadioNotAvailable);

        var ex1 = await Assert.ThrowsAsync<IOException>(() => wait1);
        var ex2 = await Assert.ThrowsAsync<IOException>(() => wait2);
        Assert.Contains(nameof(BluetoothError.RadioNotAvailable), ex1.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(BluetoothError.RadioNotAvailable), ex2.Message, StringComparison.Ordinal);

        // Subsequent waiter starts a fresh watcher cleanly.
        var wait3 = coordinator.WaitForAsync(Address2, WaitTimeout, ct);
        Assert.Equal(2, factory.Created.Count);
        var watcher2 = factory.Created[1];

        watcher2.EmitReceived(Address2, BluetoothAddressType.Random);
        Assert.Equal(BluetoothAddressType.Random, await wait3);
        Assert.Equal(1, watcher2.StopCount);
    }

    [Fact]
    public async Task Shared_watcher_serves_concurrent_waiters_and_stops_only_when_last_exits()
    {
        var factory = new FakeAdvertisementWatcherFactory();
        var coordinator = new SharedAdvertisementWatcherCoordinator(factory);
        var ct = TestContext.Current.CancellationToken;

        var wait1 = coordinator.WaitForAsync(Address1, WaitTimeout, ct);
        var wait2 = coordinator.WaitForAsync(Address2, WaitTimeout, ct);
        var watcher = Assert.Single(factory.Created);

        watcher.EmitReceived(Address1, BluetoothAddressType.Public);
        Assert.Equal(BluetoothAddressType.Public, await wait1);
        Assert.Equal(0, watcher.StopCount);

        watcher.EmitReceived(Address2, BluetoothAddressType.Random);
        Assert.Equal(BluetoothAddressType.Random, await wait2);
        Assert.Equal(1, watcher.StopCount);
    }

    private sealed class FakeAdvertisementWatcherFactory : IAdvertisementWatcherFactory
    {
        public List<FakeAdvertisementWatcher> Created { get; } = [];

        public IAdvertisementWatcher Create()
        {
            var watcher = new FakeAdvertisementWatcher();
            Created.Add(watcher);
            return watcher;
        }
    }

    private sealed class FakeAdvertisementWatcher : IAdvertisementWatcher
    {
        private Action<IAdvertisementWatcher, ulong, BluetoothAddressType>? _received;
        private Action<IAdvertisementWatcher, BluetoothError>? _stopped;
        private Action<IAdvertisementWatcher, BluetoothError>? _lastStoppedHandler;

        public int StartCount { get; private set; }

        public int StopCount { get; private set; }

        public event Action<IAdvertisementWatcher, ulong, BluetoothAddressType>? Received
        {
            add => _received += value;
            remove => _received -= value;
        }

        public event Action<IAdvertisementWatcher, BluetoothError>? Stopped
        {
            add
            {
                _stopped += value;
                _lastStoppedHandler = value;
            }
            remove => _stopped -= value;
        }

        public void Start() => StartCount++;

        public void Stop() => StopCount++;

        public void EmitReceived(ulong address, BluetoothAddressType addressType) =>
            _received?.Invoke(this, address, addressType);

        public void EmitStopped(BluetoothError error) =>
            _stopped?.Invoke(this, error);

        /// <summary>
        /// Simulates an in-flight WinRT Stopped callback that was already dispatched before Stop() and handler detachment.
        /// </summary>
        public void EmitLateStopped(BluetoothError error) =>
            (_stopped ?? _lastStoppedHandler)?.Invoke(this, error);
    }
}
#endif
