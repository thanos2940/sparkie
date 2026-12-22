using Sparkie.Core.Capture;
using Sparkie.Core.Tests.Fakes;
using Xunit;

namespace Sparkie.Core.Tests;

public sealed class DxgiReadbackTests
{
    private const int FrameTimeMs = 33;

    private readonly SimulatedClock _clock = new();
    private readonly DxgiStagingRing _ring = new();
    private readonly double[] _finishedAt = new double[DxgiStagingRing.SlotCount];
    private readonly DxgiReadback _readback;

    public DxgiReadbackTests() => _readback = new DxgiReadback(_clock, () => Pass(1));

    private double Now => _clock.GetElapsedTime(0).TotalMilliseconds;

    [Theory]
    [InlineData(0.5)]
    [InlineData(3)]
    [InlineData(10)]
    public void Lights_get_the_picture_of_the_same_tick(double gpuMs)
    {
        for (var tick = 0; tick < 100; tick++)
        {
            Assert.InRange(Tick(gpuMs)!.Value, gpuMs, gpuMs + 1);
        }

        Assert.False(_ring.HasInFlight);
    }

    [Fact]
    public void Lights_get_the_picture_of_the_previous_tick_while_the_gpu_is_busy()
    {
        for (var tick = 0; tick < 3; tick++)
        {
            Tick(gpuMs: 20);
        }

        // The first three were waited for in vain. From now on only every 30th is.
        var ages = Enumerable.Range(0, 300).Select(_ => Tick(gpuMs: 20)!.Value).ToList();
        Assert.Equal(290, ages.Count(age => age == FrameTimeMs));
        Assert.Equal(10, ages.Count(age => age is > FrameTimeMs and <= FrameTimeMs + 12));

        // Once it is less busy, lights get the current picture again within a second.
        Assert.Contains(Enumerable.Range(0, 30).Select(_ => Tick(gpuMs: 2)), age => age <= 3);
        Assert.InRange(Tick(gpuMs: 2)!.Value, 2, 3);
    }

    [Fact]
    public void One_late_picture_does_not_stop_the_waiting()
    {
        for (var tick = 0; tick < 100; tick++)
        {
            var late = tick % 4 == 3;
            var age = Tick(late ? 20 : 2);

            // The late one is dropped unread, because the next one is there in time.
            Assert.Equal(late, age is null);
        }
    }

    [Fact]
    public void The_newest_finished_picture_wins()
    {
        // The GPU finishes nothing for 50 ms, so the third tick finds no free slot and two finished pictures.
        Assert.Null(Tick(gpuMs: 50));
        Assert.Null(Tick(gpuMs: 50 - FrameTimeMs));

        Assert.Equal(FrameTimeMs, Tick(gpuMs: 2));
        Assert.False(_ring.HasInFlight);
    }

    [Theory]
    [InlineData(1000, 12)]
    [InlineData(33, 11)]
    [InlineData(16, 6)]
    [InlineData(1, 1)]
    public void It_waits_no_longer_than_a_third_of_a_tick(int frameTimeMs, double expected)
    {
        var start = Now;

        Assert.Null(_readback.Read(queued: true, frameTimeMs, static _ => null));

        Assert.Equal(expected, Now - start, 0.01);
    }

    [Fact]
    public void The_summary_tells_how_old_the_pictures_were()
    {
        for (var tick = 0; tick < 303; tick++)
        {
            Assert.Null(_readback.TakeSummary());
            Tick(tick == 100 ? 20 : 2);
            Pass(0.01);
        }

        Pass(10);
        Assert.Equal("Last 10 s: 302 pictures, 2.0 ms old on average and 2 ms at most; 1 of 303 waits for the GPU were too short.", _readback.TakeSummary());

        // Nothing to tell about while the screen stands still.
        Pass(60_000);
        Assert.Null(_readback.TakeSummary());
        Tick(2);
        Assert.Equal("Last 60 s: 1 pictures, 2.0 ms old on average and 2 ms at most; 0 of 1 waits for the GPU were too short.", _readback.TakeSummary());
    }

    /// <summary>One tick of a capture whose GPU takes this long for a picture. Returns the age of the picture that goes to the lights.</summary>
    private double? Tick(double gpuMs)
    {
        var start = Now;
        double? age = null;
        var queued = _ring.TryReserveWriteSlot(protectedContent: false, out var slot, _clock.GetTimestamp());
        if (queued)
        {
            _finishedAt[slot] = Now + gpuMs;
        }

        _readback.Read(queued, FrameTimeMs, TryRead);
        Pass(start + FrameTimeMs - Now);
        return age;

        ScreenFrame? TryRead(bool newest)
        {
            if (!(newest ? _ring.TryPeekNewest(out var read) : _ring.TryPeekInFlight(out read)) || Now < _finishedAt[read.Index])
            {
                return null;
            }

            Assert.Equal(read, newest ? _ring.CompleteNewest() : _ring.CompleteReadback());
            _readback.Delivered(read.QueuedAt);
            age = _clock.GetElapsedTime(read.QueuedAt).TotalMilliseconds;
            return new ScreenFrame(1, 1, new byte[4], 1);
        }
    }

    private void Pass(double ms) => _clock.Move(TimeSpan.FromMilliseconds(ms));
}
