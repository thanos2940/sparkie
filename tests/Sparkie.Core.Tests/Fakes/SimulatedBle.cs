using Sparkie.Core.Ble;
using Sparkie.Core.Devices;
using Xunit;

namespace Sparkie.Core.Tests.Fakes;

/// <summary>
/// Runs real <see cref="BleLightOutput"/>s on a <see cref="SimulatedClock"/>. Time moves on one millisecond at a time, and
/// only once every light waits for it, so a busy machine makes a test slower but never changes its result.
/// </summary>
public sealed class SimulatedBle
{
    /// <summary>For the output's timeouts that run on the real clock, so they can't expire on a busy machine.</summary>
    public static readonly TimeSpan NoTimeout = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan Millisecond = TimeSpan.FromMilliseconds(1);

    /// <summary>Real time a light may take to go on. Only a light that is stuck reaches it.</summary>
    private static readonly TimeSpan StuckAfter = TimeSpan.FromSeconds(60);

    /// <summary>Real time a whole test may take. They take well under a second on an idle machine.</summary>
    private static readonly TimeSpan TestLimit = TimeSpan.FromMinutes(3);

    private readonly List<BleLightOutput> _outputs = [];
    private int _connecting;

    private SimulatedBle()
    {
    }

    public SimulatedClock Clock { get; } = new();

    /// <summary>
    /// Runs a test, then stops the lights it started. Await the result instead of blocking: tests share the thread pool, and
    /// a blocked pool thread delays the others.
    /// </summary>
    public static async Task Run(Action<SimulatedBle> test)
    {
        // Continuations only run on this thread when it has no synchronization context, so use one of our own.
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            Exception? error = null;
            var simulation = new SimulatedBle();
            try
            {
                test(simulation);
            }
            catch (Exception ex)
            {
                error = ex;
            }

            try
            {
                foreach (var output in simulation._outputs.ToArray())
                {
                    simulation.Stop(output);
                }
            }
            catch (Exception ex)
            {
                error ??= ex;
            }

            if (error is null)
            {
                finished.SetResult();
            }
            else
            {
                finished.SetException(error);
            }
        })
        {
            IsBackground = true,
        };
        thread.Start();
        try
        {
            await finished.Task.WaitAsync(TestLimit);
        }
        catch (TimeoutException) when (!finished.Task.IsCompleted)
        {
            throw new TimeoutException("The simulation hangs: a light keeps working without ever waiting.");
        }
    }

    /// <summary>Starts a light and waits until it streams.</summary>
    public void Start(BleLightOutput output)
    {
        output.Start();
        _outputs.Add(output);
        StepUntil(() => output.State == OutputState.Running, TimeSpan.FromSeconds(1));
    }

    /// <summary>Starts a light whose link stays connecting, without a timer of its own, until <see cref="Connected"/>.</summary>
    public void StartConnecting(BleLightOutput output, Task connectingStarted)
    {
        output.Start();
        _outputs.Add(output);
        _connecting++;
        Assert.True(connectingStarted.Wait(StuckAfter), output.Status);
    }

    /// <summary>The link of a light from <see cref="StartConnecting"/> was just allowed to finish connecting.</summary>
    public void Connected()
    {
        _connecting--;
        RunDue();
    }

    public void Step(TimeSpan duration)
    {
        RunDue();
        for (var elapsed = TimeSpan.Zero; elapsed < duration; elapsed += Millisecond)
        {
            Clock.Move(Millisecond);
            RunDue();
        }
    }

    public void StepUntil(Func<bool> condition, TimeSpan most)
    {
        RunDue();
        for (var elapsed = TimeSpan.Zero; !condition() && elapsed < most; elapsed += Millisecond)
        {
            Clock.Move(Millisecond);
            RunDue();
        }

        Assert.True(condition(), $"This didn't happen within {most.TotalMilliseconds:0} simulated ms.");
    }

    public void Stop(BleLightOutput output)
    {
        _outputs.Remove(output);
        var stopping = output.DisposeAsync().AsTask();
        while (!stopping.Wait(1))
        {
            Clock.FireDue();
        }
    }

    /// <summary>
    /// Lets the lights do what is due now. A session that waits has exactly one timer. It may go on elsewhere after its
    /// first wait, so time must not move before every session waits again.
    /// </summary>
    private void RunDue()
    {
        Clock.FireDue();
        if (!SpinWait.SpinUntil(() => Clock.Armed == _outputs.Count - _connecting, StuckAfter))
        {
            throw new TimeoutException("A light stopped: " + string.Join(", ", _outputs.Select(o => o.Status)));
        }
    }
}
