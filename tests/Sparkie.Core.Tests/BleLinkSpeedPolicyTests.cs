using Sparkie.Core.Ble;
using Xunit;

namespace Sparkie.Core.Tests;

public sealed class BleLinkSpeedPolicyTests
{
    private readonly BleLinkSpeedPolicy _policy = new();
    private readonly object _first = new();
    private readonly object _second = new();
    private readonly object _third = new();

    [Fact]
    public void A_light_counts_as_soon_as_it_is_found()
    {
        _policy.Found(_first, 1);
        _policy.Found(_second, 2);
        Assert.Equal(2, _policy.CountLights(TimeSpan.Zero));

        _policy.Found(_third, 3);

        Assert.Equal(3, _policy.CountLights(TimeSpan.Zero));
    }

    [Fact]
    public void A_dropped_light_still_counts_while_it_reconnects()
    {
        _policy.Found(_first, 1);
        _policy.Found(_second, 2);
        _policy.Found(_third, 3);
        var dropped = TimeSpan.FromMinutes(10);

        Assert.True(_policy.Closed(_third, dropped));

        Assert.Equal(3, _policy.CountLights(dropped + BleLinkSpeedPolicy.CountAfterLoss - TimeSpan.FromSeconds(1)));
        Assert.Equal(2, _policy.CountLights(dropped + BleLinkSpeedPolicy.CountAfterLoss));
    }

    [Fact]
    public void A_light_that_came_back_counts_once_and_stays()
    {
        _policy.Found(_first, 1);
        _policy.Closed(_first, TimeSpan.Zero);
        _policy.Found(_second, 1);

        Assert.Equal(1, _policy.CountLights(TimeSpan.Zero));
        Assert.Equal(1, _policy.CountLights(BleLinkSpeedPolicy.CountAfterLoss * 2));
    }

    [Fact]
    public void Closing_an_old_link_late_does_not_end_the_new_one()
    {
        _policy.Found(_first, 1);
        _policy.Found(_second, 1);

        _policy.Closed(_first, TimeSpan.Zero);

        Assert.Equal(1, _policy.CountLights(BleLinkSpeedPolicy.CountAfterLoss * 2));
    }

    [Fact]
    public void Closing_a_link_twice_or_before_it_found_its_light_does_nothing()
    {
        Assert.False(_policy.Closed(_first, TimeSpan.Zero));

        _policy.Found(_first, 1);
        Assert.True(_policy.Closed(_first, TimeSpan.Zero));
        Assert.False(_policy.Closed(_first, TimeSpan.FromMinutes(1)));

        Assert.Equal(0, _policy.CountLights(BleLinkSpeedPolicy.CountAfterLoss));
    }

    [Fact]
    public void Intentional_close_drops_the_light_count_immediately_without_retention()
    {
        _policy.Found(_first, 1);
        _policy.Found(_second, 2);
        _policy.Found(_third, 3);
        var stopped = TimeSpan.FromMinutes(10);

        Assert.False(_policy.Closed(_second, stopped, intentional: true));
        Assert.False(_policy.Closed(_third, stopped, intentional: true));

        Assert.Equal(1, _policy.CountLights(stopped));
        Assert.True(_policy.CountLights(stopped) <= BleLinkSpeedPolicy.MaxFastLights);
    }

    [Fact]
    public void Unexpected_drop_retains_two_minute_window_while_intentional_close_clears_immediately()
    {
        _policy.Found(_first, 1);
        _policy.Found(_second, 2);
        _policy.Found(_third, 3);
        var t = TimeSpan.FromMinutes(5);

        Assert.True(_policy.Closed(_second, t, intentional: false));
        Assert.False(_policy.Closed(_third, t, intentional: true));

        Assert.Equal(2, _policy.CountLights(t + BleLinkSpeedPolicy.CountAfterLoss - TimeSpan.FromSeconds(1)));
        Assert.Equal(1, _policy.CountLights(t + BleLinkSpeedPolicy.CountAfterLoss));
    }

    [Fact]
    public void Preparing_counts_light_without_erasing_CountAfterLoss_when_retry_fails_before_Found()
    {
        _policy.Found(_first, 1);
        _policy.Found(_second, 2);
        _policy.Found(_third, 3);
        var dropped = TimeSpan.FromMinutes(10);

        // Light 3 drops unexpectedly -> enters 2-minute CountAfterLoss window.
        Assert.True(_policy.Closed(_third, dropped, intentional: false));
        Assert.Equal(3, _policy.CountLights(dropped + TimeSpan.FromSeconds(5)));

        // Retry link enters Preparing, then fails and closes before reaching Found.
        // The 2-minute CountAfterLoss window must remain intact so lights 1 & 2 stay in Balanced.
        var retryLink = new object();
        _policy.Preparing(retryLink, 3);
        Assert.Equal(3, _policy.CountLights(dropped + TimeSpan.FromSeconds(6)));

        Assert.False(_policy.Closed(retryLink, dropped + TimeSpan.FromSeconds(11), intentional: false));
        Assert.Equal(3, _policy.CountLights(dropped + BleLinkSpeedPolicy.CountAfterLoss - TimeSpan.FromSeconds(1)));
        Assert.Equal(2, _policy.CountLights(dropped + BleLinkSpeedPolicy.CountAfterLoss));
    }

    [Fact]
    public void Preparing_three_lights_concurrently_counts_all_three_and_clears_offline_immediately()
    {
        _policy.Preparing(_first, 1);
        _policy.Preparing(_second, 2);
        _policy.Preparing(_third, 3);
        Assert.Equal(3, _policy.CountLights(TimeSpan.Zero));

        // Lights 1 & 2 are found; light 3 is offline and fails during PrepareAsync.
        _policy.Found(_first, 1);
        _policy.Found(_second, 2);
        Assert.False(_policy.Closed(_third, TimeSpan.FromSeconds(5), intentional: false));

        // Light 3 never reached Found and had no prior CountAfterLoss, so count drops immediately to 2.
        Assert.Equal(2, _policy.CountLights(TimeSpan.FromSeconds(5)));
    }
}
