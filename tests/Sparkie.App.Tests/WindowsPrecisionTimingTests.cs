#if WINDOWS
using System.Diagnostics;
using Sparkie.Core.Logging;
using Sparkie.Platform.Windows;
using Xunit;

namespace Sparkie.App.Tests;

public sealed class WindowsPrecisionTimingTests : IDisposable
{
    private readonly WindowsPrecisionTiming _timing = new(NullLog.Instance);
    private readonly ProcessPriorityClass _before;

    public WindowsPrecisionTimingTests()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Needs Windows.");
        _before = Priority;
    }

    private static ProcessPriorityClass Priority
    {
        get
        {
            using var process = Process.GetCurrentProcess();
            return process.PriorityClass;
        }

        set
        {
            using var process = Process.GetCurrentProcess();
            process.PriorityClass = value;
        }
    }

    [Fact]
    public void The_priority_is_one_step_higher_until_the_last_period_ends()
    {
        Priority = ProcessPriorityClass.Normal;

        var first = _timing.Begin();
        var second = _timing.Begin();
        Assert.Equal(ProcessPriorityClass.AboveNormal, Priority);

        first.Dispose();
        Assert.Equal(ProcessPriorityClass.AboveNormal, Priority);

        second.Dispose();
        Assert.Equal(ProcessPriorityClass.Normal, Priority);
    }

    [Fact]
    public void A_priority_chosen_by_hand_stays()
    {
        Priority = ProcessPriorityClass.BelowNormal;
        using (_timing.Begin())
        {
            Assert.Equal(ProcessPriorityClass.BelowNormal, Priority);
        }

        Assert.Equal(ProcessPriorityClass.BelowNormal, Priority);

        Priority = ProcessPriorityClass.Normal;
        using (_timing.Begin())
        {
            Priority = ProcessPriorityClass.High;
        }

        Assert.Equal(ProcessPriorityClass.High, Priority);
    }

    public void Dispose() => Priority = _before;
}
#endif
