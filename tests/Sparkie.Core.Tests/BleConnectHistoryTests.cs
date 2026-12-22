using Sparkie.Core.Ble;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Engine;
using Sparkie.Core.Lan;
using Sparkie.Core.Logging;
using Sparkie.Core.Tests.Fakes;
using Xunit;

namespace Sparkie.Core.Tests;

public sealed class BleConnectHistoryTests
{
    [Fact]
    public async Task A_failed_attempt_counts_until_one_succeeds()
    {
        var history = new BleConnectHistory();
        var link = new Link(history);
        await using var output = new BleLightOutput(Device("A4:C1:38:00:00:01"), link, NullLog.Instance) { ConnectHistory = history };
        output.Start();

        Assert.True(await link.FailedBeforeSecondAttempt.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.True(SpinWait.SpinUntil(() => output.State == OutputState.Running, 5000), output.Status);
        Assert.False(history.LastFailed);
    }

    [Fact]
    public async Task All_lights_share_one_history()
    {
        using var lan = new GoveeLanClient(NullLog.Instance);
        var factory = new LightOutputFactory(lan, new DelegateBluetoothPlatform(new FakeBleLink()), NullLog.Instance);
        await using var first = Assert.IsType<BleLightOutput>(factory.Create(Device("A4:C1:38:00:00:01")));
        await using var second = Assert.IsType<BleLightOutput>(factory.Create(Device("A4:C1:38:00:00:02")));

        Assert.Same(first.ConnectHistory, second.ConnectHistory);
    }

    private static DeviceConfig Device(string address) => new() { Transport = TransportKind.Ble, Address = address, TurnOnWhenSyncStarts = false };

    /// <summary>Fails its first connection attempt.</summary>
    private sealed class Link(BleConnectHistory history) : BleLinkStubBase
    {
        private int _attempts;

        public TaskCompletionSource<bool> FailedBeforeSecondAttempt { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task ConnectAsync(CancellationToken ct)
        {
            if (Interlocked.Increment(ref _attempts) == 1)
            {
                throw new IOException("Out of range");
            }

            FailedBeforeSecondAttempt.TrySetResult(history.LastFailed);
            return Task.CompletedTask;
        }
    }
}
