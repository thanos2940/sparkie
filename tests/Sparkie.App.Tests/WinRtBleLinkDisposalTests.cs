#if WINDOWS
using System.Runtime.InteropServices;
using Sparkie.Core.Logging;
using Sparkie.Platform.Windows.Bluetooth;
using Windows.Devices.Bluetooth;
using Xunit;

namespace Sparkie.App.Tests;

public sealed class WinRtBleLinkDisposalTests
{
    public enum TeardownStep
    {
        DetachValueChanged,
        IsDeviceConnected,
        UnsubscribeSync,
        UnsubscribeAsync,
        DetachConnectionStatusChanged,
        DetachConnectionParametersChanged,
        DetachSessionStatusChanged,
        ReleaseSessionConnection,
        DisposeSession,
        DisposeService,
        DisposeDevice,
    }

    public enum InjectedExceptionKind
    {
        Com,
        ObjectDisposed,
        InvalidOperation,
        UnauthorizedAccess,
    }

    public static TheoryData<TeardownStep, InjectedExceptionKind> GuardedStepsAndExceptions()
    {
        var data = new TheoryData<TeardownStep, InjectedExceptionKind>();
        foreach (var step in Enum.GetValues<TeardownStep>())
        {
            foreach (var exKind in Enum.GetValues<InjectedExceptionKind>())
            {
                data.Add(step, exKind);
            }
        }

        return data;
    }

    [Fact]
    public async Task DisposeCoreAsync_runs_all_steps_in_order_when_connected()
    {
        var events = new List<string>();
        var disposed = 0;

        await WinRtBleLink.DisposeCoreAsync(
            tryBeginDispose: () => Interlocked.Exchange(ref disposed, 1) == 0,
            markDisconnected: () => events.Add("markDisconnected"),
            detachValueChanged: () => events.Add("detachValueChanged"),
            isDeviceConnected: () =>
            {
                events.Add("isDeviceConnected");
                return true;
            },
            unsubscribeNotificationsAsync: _ =>
            {
                events.Add("unsubscribe");
                return Task.CompletedTask;
            },
            detachConnectionStatusChanged: () => events.Add("detachConnectionStatusChanged"),
            detachConnectionParametersChanged: () => events.Add("detachConnectionParametersChanged"),
            detachSessionStatusChanged: () => events.Add("detachSessionStatusChanged"),
            releaseSessionConnection: () => events.Add("releaseSessionConnection"),
            disposeSession: () => events.Add("disposeSession"),
            unregisterActiveLinkAndRebalance: () => events.Add("unregisterActiveLinkAndRebalance"),
            disposeService: () => events.Add("disposeService"),
            disposeDevice: () => events.Add("disposeDevice"));

        Assert.Equal(
            [
                "markDisconnected",
                "detachValueChanged",
                "isDeviceConnected",
                "unsubscribe",
                "detachConnectionStatusChanged",
                "detachConnectionParametersChanged",
                "detachSessionStatusChanged",
                "releaseSessionConnection",
                "disposeSession",
                "unregisterActiveLinkAndRebalance",
                "disposeService",
                "disposeDevice",
            ],
            events);
    }

    [Fact]
    public async Task DisposeCoreAsync_skips_cccd_unsubscribe_when_disconnected()
    {
        var unsubscribed = false;
        var unregistered = false;
        var sessionReleased = false;
        var sessionDisposed = false;
        var serviceDisposed = false;
        var deviceDisposed = false;

        await WinRtBleLink.DisposeCoreAsync(
            tryBeginDispose: () => true,
            markDisconnected: null,
            detachValueChanged: () => { },
            isDeviceConnected: () => false,
            unsubscribeNotificationsAsync: _ =>
            {
                unsubscribed = true;
                return Task.CompletedTask;
            },
            detachConnectionStatusChanged: () => { },
            detachConnectionParametersChanged: () => { },
            detachSessionStatusChanged: () => { },
            releaseSessionConnection: () => sessionReleased = true,
            disposeSession: () => sessionDisposed = true,
            unregisterActiveLinkAndRebalance: () => unregistered = true,
            disposeService: () => serviceDisposed = true,
            disposeDevice: () => deviceDisposed = true);

        Assert.False(unsubscribed);
        Assert.True(sessionReleased);
        Assert.True(sessionDisposed);
        Assert.True(unregistered);
        Assert.True(serviceDisposed);
        Assert.True(deviceDisposed);
    }

    [Theory]
    [MemberData(nameof(GuardedStepsAndExceptions))]
    public async Task DisposeCoreAsync_completes_cleanup_when_winrt_exception_is_thrown_at_any_step(
        TeardownStep failingStep,
        InjectedExceptionKind exceptionKind)
    {
        var unsubscribed = false;
        var sessionReleased = false;
        var sessionDisposed = false;
        var unregistered = false;
        var serviceDisposed = false;
        var deviceDisposed = false;

        Exception CreateException() => exceptionKind switch
        {
#pragma warning disable CA2201 // Intentionally simulating WinRT COMException during teardown testing.
            InjectedExceptionKind.Com => new COMException("Simulated WinRT COM failure"),
#pragma warning restore CA2201
            InjectedExceptionKind.ObjectDisposed => new ObjectDisposedException("WinRtProxy"),
            InjectedExceptionKind.InvalidOperation => new InvalidOperationException("Simulated invalid WinRT state"),
            InjectedExceptionKind.UnauthorizedAccess => new UnauthorizedAccessException("Simulated revoked Bluetooth access"),
            _ => throw new ArgumentOutOfRangeException(nameof(exceptionKind), exceptionKind, null),
        };

        await WinRtBleLink.DisposeCoreAsync(
            tryBeginDispose: () => true,
            markDisconnected: () => { },
            detachValueChanged: () =>
            {
                if (failingStep == TeardownStep.DetachValueChanged)
                {
                    throw CreateException();
                }
            },
            isDeviceConnected: () =>
            {
                if (failingStep == TeardownStep.IsDeviceConnected)
                {
                    throw CreateException();
                }

                return true;
            },
            unsubscribeNotificationsAsync: _ =>
            {
                unsubscribed = true;
                if (failingStep == TeardownStep.UnsubscribeSync)
                {
                    throw CreateException();
                }

                if (failingStep == TeardownStep.UnsubscribeAsync)
                {
                    return Task.FromException(CreateException());
                }

                return Task.CompletedTask;
            },
            detachConnectionStatusChanged: () =>
            {
                if (failingStep == TeardownStep.DetachConnectionStatusChanged)
                {
                    throw CreateException();
                }
            },
            detachConnectionParametersChanged: () =>
            {
                if (failingStep == TeardownStep.DetachConnectionParametersChanged)
                {
                    throw CreateException();
                }
            },
            detachSessionStatusChanged: () =>
            {
                if (failingStep == TeardownStep.DetachSessionStatusChanged)
                {
                    throw CreateException();
                }
            },
            releaseSessionConnection: () =>
            {
                sessionReleased = true;
                if (failingStep == TeardownStep.ReleaseSessionConnection)
                {
                    throw CreateException();
                }
            },
            disposeSession: () =>
            {
                sessionDisposed = true;
                if (failingStep == TeardownStep.DisposeSession)
                {
                    throw CreateException();
                }
            },
            unregisterActiveLinkAndRebalance: () => unregistered = true,
            disposeService: () =>
            {
                serviceDisposed = true;
                if (failingStep == TeardownStep.DisposeService)
                {
                    throw CreateException();
                }
            },
            disposeDevice: () =>
            {
                deviceDisposed = true;
                if (failingStep == TeardownStep.DisposeDevice)
                {
                    throw CreateException();
                }
            });

        if (failingStep == TeardownStep.IsDeviceConnected)
        {
            Assert.False(unsubscribed);
        }

        Assert.True(sessionReleased);
        Assert.True(sessionDisposed);
        Assert.True(unregistered);
        Assert.True(serviceDisposed);
        Assert.True(deviceDisposed);
    }

    [Fact]
    public async Task DisposeCoreAsync_cancels_hung_cccd_unsubscribe_and_finishes_cleanup()
    {
        var tokenCancelled = false;
        var sessionReleased = false;
        var sessionDisposed = false;
        var unregistered = false;
        var serviceDisposed = false;
        var deviceDisposed = false;

        await WinRtBleLink.DisposeCoreAsync(
            tryBeginDispose: () => true,
            markDisconnected: null,
            detachValueChanged: null,
            isDeviceConnected: () => true,
            unsubscribeNotificationsAsync: async ct =>
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    tokenCancelled = true;
                    throw;
                }
            },
            detachConnectionStatusChanged: null,
            detachConnectionParametersChanged: null,
            detachSessionStatusChanged: null,
            releaseSessionConnection: () => sessionReleased = true,
            disposeSession: () => sessionDisposed = true,
            unregisterActiveLinkAndRebalance: () => unregistered = true,
            disposeService: () => serviceDisposed = true,
            disposeDevice: () => deviceDisposed = true,
            unsubscribeTimeout: TimeSpan.FromMilliseconds(50));

        Assert.True(tokenCancelled);
        Assert.True(sessionReleased);
        Assert.True(sessionDisposed);
        Assert.True(unregistered);
        Assert.True(serviceDisposed);
        Assert.True(deviceDisposed);
    }

    [Theory]
    [InlineData(typeof(TypeLoadException))]
    [InlineData(typeof(MissingMethodException))]
    public async Task DisposeCoreAsync_tolerates_missing_win11_connection_parameters_api(Type exceptionType)
    {
        var sessionReleased = false;
        var sessionDisposed = false;
        var unregistered = false;
        var serviceDisposed = false;
        var deviceDisposed = false;

        await WinRtBleLink.DisposeCoreAsync(
            tryBeginDispose: () => true,
            markDisconnected: null,
            detachValueChanged: null,
            isDeviceConnected: null,
            unsubscribeNotificationsAsync: null,
            detachConnectionStatusChanged: null,
            detachConnectionParametersChanged: () => throw (Exception)Activator.CreateInstance(exceptionType, "Simulated older Windows build")!,
            detachSessionStatusChanged: null,
            releaseSessionConnection: () => sessionReleased = true,
            disposeSession: () => sessionDisposed = true,
            unregisterActiveLinkAndRebalance: () => unregistered = true,
            disposeService: () => serviceDisposed = true,
            disposeDevice: () => deviceDisposed = true);

        Assert.True(sessionReleased);
        Assert.True(sessionDisposed);
        Assert.True(unregistered);
        Assert.True(serviceDisposed);
        Assert.True(deviceDisposed);
    }

    [Fact]
    public async Task DisposeCoreAsync_runs_finally_cleanup_even_on_unexpected_exception()
    {
        var sessionEventDetached = false;
        var sessionReleased = false;
        var sessionDisposed = false;
        var unregistered = false;
        var serviceDisposed = false;
        var deviceDisposed = false;

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            WinRtBleLink.DisposeCoreAsync(
                tryBeginDispose: () => true,
                markDisconnected: null,
                detachValueChanged: null,
                isDeviceConnected: () => true,
                unsubscribeNotificationsAsync: _ => throw new NotSupportedException("Unexpected failure"),
                detachConnectionStatusChanged: null,
                detachConnectionParametersChanged: null,
                detachSessionStatusChanged: () => sessionEventDetached = true,
                releaseSessionConnection: () => sessionReleased = true,
                disposeSession: () => sessionDisposed = true,
                unregisterActiveLinkAndRebalance: () => unregistered = true,
                disposeService: () => serviceDisposed = true,
                disposeDevice: () => deviceDisposed = true).AsTask());

        Assert.True(sessionEventDetached);
        Assert.True(sessionReleased);
        Assert.True(sessionDisposed);
        Assert.True(unregistered);
        Assert.True(serviceDisposed);
        Assert.True(deviceDisposed);
    }

    [Fact]
    public async Task DisposeCoreAsync_repeat_disposal_is_a_noop()
    {
        var disposed = 0;
        var unregisterCount = 0;
        var sessionReleaseCount = 0;
        var sessionDisposeCount = 0;
        var serviceDisposeCount = 0;
        var deviceDisposeCount = 0;

        ValueTask DisposeOnce() => WinRtBleLink.DisposeCoreAsync(
            tryBeginDispose: () => Interlocked.Exchange(ref disposed, 1) == 0,
            markDisconnected: null,
            detachValueChanged: null,
            isDeviceConnected: null,
            unsubscribeNotificationsAsync: null,
            detachConnectionStatusChanged: null,
            detachConnectionParametersChanged: null,
            detachSessionStatusChanged: null,
            releaseSessionConnection: () => sessionReleaseCount++,
            disposeSession: () => sessionDisposeCount++,
            unregisterActiveLinkAndRebalance: () => unregisterCount++,
            disposeService: () => serviceDisposeCount++,
            disposeDevice: () => deviceDisposeCount++);

        await DisposeOnce();
        await DisposeOnce();

        Assert.Equal(1, sessionReleaseCount);
        Assert.Equal(1, sessionDisposeCount);
        Assert.Equal(1, unregisterCount);
        Assert.Equal(1, serviceDisposeCount);
        Assert.Equal(1, deviceDisposeCount);
    }

    [Fact]
    public async Task WinRtBleLink_DisposeAsync_is_idempotent_when_called_repeatedly()
    {
        var link = new WinRtBleLink("AA:BB:CC:DD:EE:FF", NullLog.Instance);

        await link.DisposeAsync();
        await link.DisposeAsync();

        Assert.Equal(20, link.MaxWriteLength);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WinRtBleLink_one_shot_factory_preserves_flags_and_disposes_cleanly(bool needsNotifications)
    {
        var platform = new WindowsBluetoothPlatform(NullLog.Instance);
        await using var link = Assert.IsType<WinRtBleLink>(platform.CreateOneShot("AA:BB:CC:DD:EE:FF", needsNotifications));
        Assert.True(link.IsOneShot);
        Assert.Equal(needsNotifications, link.NeedsNotifications);
    }

    [Fact]
    public async Task ResolvePreparedDeviceAsync_disposes_unconnected_stale_device_before_recreating_with_advertised_type()
    {
        var ct = TestContext.Current.CancellationToken;
        var events = new List<string>();
        var staleDevice = new FakePreparedDevice("stale");
        var freshDevice = new FakePreparedDevice("fresh-random");

        var resolved = await WinRtBleLink.ResolvePreparedDeviceAsync(
            initialDevice: staleDevice,
            isAlreadyConnected: false,
            needsAdvertisementCheck: true,
            waitForAdvertisementAsync: _ =>
            {
                events.Add("waitAd");
                return Task.FromResult<BluetoothAddressType?>(BluetoothAddressType.Random);
            },
            onAdvertisementHeard: () => events.Add("clearCheck"),
            createWithAddressTypeAsync: (type, _) =>
            {
                events.Add($"create:{type}");
                return Task.FromResult<FakePreparedDevice?>(freshDevice);
            },
            disposeDevice: d =>
            {
                d.Disposed = true;
                events.Add($"dispose:{d.Name}");
            },
            ct);

        Assert.Same(freshDevice, resolved);
        Assert.True(staleDevice.Disposed);
        Assert.False(freshDevice.Disposed);
        Assert.Equal(["waitAd", "clearCheck", "dispose:stale", "create:Random"], events);
    }

    [Fact]
    public async Task ResolvePreparedDeviceAsync_disposes_unconnected_device_and_throws_when_advertisement_times_out()
    {
        var ct = TestContext.Current.CancellationToken;
        var staleDevice = new FakePreparedDevice("stale");
        var createCalled = false;

        await Assert.ThrowsAsync<IOException>(() => WinRtBleLink.ResolvePreparedDeviceAsync(
            initialDevice: staleDevice,
            isAlreadyConnected: false,
            needsAdvertisementCheck: true,
            waitForAdvertisementAsync: _ => Task.FromResult<BluetoothAddressType?>(null),
            onAdvertisementHeard: () => Assert.Fail("Should not clear advertisement check on timeout."),
            createWithAddressTypeAsync: (_, _) =>
            {
                createCalled = true;
                return Task.FromResult<FakePreparedDevice?>(new FakePreparedDevice("unused"));
            },
            disposeDevice: d => d.Disposed = true,
            ct));

        Assert.True(staleDevice.Disposed);
        Assert.False(createCalled);
    }

    [Fact]
    public async Task ResolvePreparedDeviceAsync_reuses_already_connected_device_without_waiting_for_advertisement()
    {
        var ct = TestContext.Current.CancellationToken;
        var connectedDevice = new FakePreparedDevice("connected");

        var resolved = await WinRtBleLink.ResolvePreparedDeviceAsync(
            initialDevice: connectedDevice,
            isAlreadyConnected: true,
            needsAdvertisementCheck: true,
            waitForAdvertisementAsync: _ =>
            {
                Assert.Fail("Should not wait for advertisements when device is already connected.");
                return Task.FromResult<BluetoothAddressType?>(null);
            },
            onAdvertisementHeard: () => Assert.Fail("Should not clear check when no wait occurred."),
            createWithAddressTypeAsync: (_, _) =>
            {
                Assert.Fail("Should not recreate an already connected device.");
                return Task.FromResult<FakePreparedDevice?>(null);
            },
            disposeDevice: d => d.Disposed = true,
            ct);

        Assert.Same(connectedDevice, resolved);
        Assert.False(connectedDevice.Disposed);
    }

    private sealed class FakePreparedDevice(string name)
    {
        public string Name { get; } = name;

        public bool Disposed { get; set; }
    }
}
#endif
