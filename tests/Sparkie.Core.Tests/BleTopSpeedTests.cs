using Sparkie.Core.Ble;
using Xunit;

namespace Sparkie.Core.Tests;

public sealed class BleTopSpeedTests
{
    private readonly BleTopSpeed _speed = new();

    [Fact]
    public void Single_drops_change_nothing()
    {
        Assert.Equal(40, At(0));

        // More than 5 minutes apart.
        Assert.False(Dropped(1));
        Assert.False(Dropped(6.1));
        Assert.False(Dropped(20));

        Assert.Equal(40, At(20));
    }

    [Fact]
    public void Repeated_drops_slow_the_light_down_step_by_step()
    {
        Assert.False(Dropped(1));

        Assert.True(Dropped(3));
        Assert.Equal(28, At(3), 0.01);

        Assert.True(Dropped(3.5));
        Assert.Equal(19.6, At(3.5), 0.01);
    }

    [Theory]
    [InlineData(40, 3)]
    [InlineData(12, 3)]
    [InlineData(6, 3)]
    [InlineData(2, 2)]
    public void The_lowest_speed_is_3_or_the_setting(double setting, double lowest)
    {
        for (var minute = 0.0; minute < 5; minute += 0.5)
        {
            Dropped(minute, setting);
        }

        Assert.Equal(lowest, At(4.5, setting), 0.01);
    }

    [Fact]
    public void Every_minute_without_a_drop_gives_10_percent_back()
    {
        Dropped(0);
        Dropped(1);

        Assert.Equal(28, At(1.9), 0.01);
        Assert.Equal(30.8, At(2.1), 0.01);
        Assert.Equal(33.88, At(3.1), 0.01);
        Assert.Equal(40, At(5.1));
        Assert.Equal(40, At(10_000));
    }

    [Fact]
    public void A_later_drop_starts_from_what_the_light_got_back()
    {
        Dropped(0);
        Dropped(1);

        // Within 5 minutes: slower again. Later than that: it keeps its speed, but the next minute starts now.
        Assert.True(Dropped(3.5));
        Assert.Equal(0.7 * 33.88, At(3.5), 0.01);
        Assert.False(Dropped(9));
        Assert.Equal(38.19, At(9), 0.01);
        Assert.Equal(38.19, At(9.9), 0.01);
        Assert.Equal(40, At(10.1));
    }

    [Fact]
    public void A_lower_setting_counts_at_once()
    {
        Dropped(0);
        Dropped(1);

        Assert.Equal(20, At(1, setting: 20));
        Assert.Equal(28, At(1, setting: 40), 0.01);
    }

    private double At(double minute, double setting = 40) => _speed.At(TimeSpan.FromMinutes(minute), setting);

    private bool Dropped(double minute, double setting = 40) => _speed.Dropped(TimeSpan.FromMinutes(minute), setting);
}
