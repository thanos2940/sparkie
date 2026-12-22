using Sparkie.Core.Ble;
using Sparkie.Core.Tests.Fakes;
using Xunit;

namespace Sparkie.Core.Tests;

public sealed class WakeableTimerTests
{
    private readonly SimulatedClock _clock = new();

    [Fact]
    public void A_wait_ends_when_its_time_is_up()
    {
        using var timer = new WakeableTimer(_clock);

        // Timers count whole milliseconds, so this takes 3.
        var wait = timer.WaitAsync(TimeSpan.FromMilliseconds(2.2));

        Advance(2);
        Assert.False(wait.IsCompleted);
        Advance(1);
        Assert.True(wait.IsCompletedSuccessfully);
    }

    [Fact]
    public void Waking_ends_the_current_wait_on_the_timer_thread()
    {
        using var timer = new WakeableTimer(_clock);
        var wait = timer.WaitAsync(TimeSpan.FromSeconds(1));

        timer.Wake();

        // Not on the thread that called Wake, which may be the one that delivers Bluetooth notifications.
        Assert.False(wait.IsCompleted);
        Advance(0);
        Assert.True(wait.IsCompletedSuccessfully);
        Assert.False(timer.WaitAsync(TimeSpan.FromSeconds(1)).IsCompleted);
    }

    [Fact]
    public void Waking_between_two_waits_ends_only_the_next_one()
    {
        using var timer = new WakeableTimer(_clock);

        timer.Wake();
        timer.Wake();

        Assert.True(timer.WaitAsync(TimeSpan.FromSeconds(1)).IsCompletedSuccessfully);
        Assert.False(timer.WaitAsync(TimeSpan.FromSeconds(1)).IsCompleted);
    }

    [Fact]
    public void Nothing_waits_on_a_disposed_timer()
    {
        var timer = new WakeableTimer(_clock);
        timer.Dispose();

        timer.Wake();

        Assert.True(timer.WaitAsync(TimeSpan.FromSeconds(1)).IsCompletedSuccessfully);
        Assert.Equal(0, _clock.Armed);
    }

    private void Advance(double ms)
    {
        _clock.Move(TimeSpan.FromMilliseconds(ms));
        _clock.FireDue();
    }
}
