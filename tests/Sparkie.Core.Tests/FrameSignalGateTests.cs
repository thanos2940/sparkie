using Sparkie.Core.Capture;
using Xunit;

namespace Sparkie.Core.Tests;

public sealed class FrameSignalGateTests
{
    [Fact]
    public void Signal_wakes_waiter_and_WaitAndReset_clears_signal()
    {
        using var gate = new FrameSignalGate();

        Assert.False(gate.WaitAndReset(0));

        gate.Signal();

        Assert.True(gate.WaitAndReset(50));
        Assert.False(gate.WaitAndReset(0));
    }

    [Fact]
    public void Signal_and_WaitAndReset_after_Dispose_are_safe_noops()
    {
        var gate = new FrameSignalGate();
        gate.Dispose();

        var ex = Record.Exception(() =>
        {
            gate.Signal();
            gate.Signal();
            Assert.False(gate.WaitAndReset(50));
        });

        Assert.Null(ex);
    }

    [Fact]
    public async Task Repeated_and_concurrent_Dispose_calls_are_idempotent()
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new FrameSignalGate();

        using var start = new ManualResetEventSlim(false);
        var tasks = new Task[8];
        for (var i = 0; i < tasks.Length; i++)
        {
            tasks[i] = Task.Run(() =>
            {
                start.Wait(ct);
                gate.Dispose();
                gate.Dispose();
            }, ct);
        }

        start.Set();
        await Task.WhenAll(tasks);

        gate.Dispose();
        gate.Signal();
    }

    [Fact]
    public async Task Concurrent_Signal_calls_racing_with_Dispose_never_throw()
    {
        var ct = TestContext.Current.CancellationToken;
        const int iterations = 200;
        const int producerCount = 6;

        for (var iter = 0; iter < iterations; iter++)
        {
            var gate = new FrameSignalGate();
            var stopProducers = false;
            using var start = new ManualResetEventSlim(false);

            var producers = new Task[producerCount];
            for (var p = 0; p < producerCount; p++)
            {
                producers[p] = Task.Run(() =>
                {
                    start.Wait(ct);
                    while (!Volatile.Read(ref stopProducers))
                    {
                        gate.Signal();
                    }
                }, ct);
            }

            var disposer = Task.Run(() =>
            {
                start.Wait(ct);
                Thread.SpinWait((iter % 8) * 16);
                gate.Dispose();
            }, ct);

            start.Set();
            await disposer;
            Volatile.Write(ref stopProducers, true);
            await Task.WhenAll(producers);

            // Post-dispose signaling remains a safe no-op.
            gate.Signal();
        }
    }

    [Fact]
    public async Task WaitAndReset_racing_with_Dispose_exits_cleanly_without_throwing()
    {
        var ct = TestContext.Current.CancellationToken;
        const int iterations = 50;

        for (var iter = 0; iter < iterations; iter++)
        {
            var gate = new FrameSignalGate();
            using var waiting = new ManualResetEventSlim(false);

            var waiter = Task.Run(() =>
            {
                waiting.Set();
                return gate.WaitAndReset(500);
            }, ct);

            var disposer = Task.Run(() =>
            {
                waiting.Wait(ct);
                gate.Dispose();
            }, ct);

            await Task.WhenAll(waiter, disposer);
            Assert.False(await waiter);
        }
    }
}
