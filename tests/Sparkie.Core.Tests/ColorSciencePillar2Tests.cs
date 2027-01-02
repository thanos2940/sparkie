using System.Diagnostics;
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Text.Json;
using Sparkie.Core.Capture;
using Sparkie.Core.Color;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Engine;
using Sparkie.Core.Layout;
using Sparkie.Core.Lighting;
using Sparkie.Core.Logging;
using Sparkie.Core.Tests.Fakes;
using Xunit;

namespace Sparkie.Core.Tests;

public class ColorSciencePillar2Tests(ITestOutputHelper output)
{
    private static ScreenFrame BuildSplitRatio(int w, int h, double leftFraction, Rgb left, Rgb right, long seq = 1)
    {
        var splitX = (int)Math.Round(w * leftFraction);
        var bgra = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var c = x < splitX ? left : right;
                var i = ((y * w) + x) * 4;
                bgra[i] = c.B;
                bgra[i + 1] = c.G;
                bgra[i + 2] = c.R;
                bgra[i + 3] = 255;
            }
        }

        return new ScreenFrame(w, h, bgra, seq);
    }

    private static Rgb LinearToRgb(Vector3 linear) => new(
        Srgb.FromLinear(linear.X),
        Srgb.FromLinear(linear.Y),
        Srgb.FromLinear(linear.Z));

    // ────────────────────────────────────────────────────────────────────────
    // Area 1: Smart Zone Color Extraction (8-sector OKLab integral + AccentLock)
    // ────────────────────────────────────────────────────────────────────────

    [Fact]
    public void SampleZone_ComplementarySplit_PicksVividAccentWithoutMuddyMauve()
    {
        var orange = new Rgb(0xFF, 0x78, 0x00);
        var blue = new Rgb(0x00, 0x50, 0xFF);
        var frame = BuildSplitRatio(160, 90, 0.50, orange, blue);
        var sampler = new FrameSampler();
        sampler.Load(frame);

        var clk = ZoneClock.Create(1.0 / 60.0, isSceneCut: false);
        var lk = default(AccentLock);

        var faithful = LinearToRgb(sampler.SampleZone(RectN.Full, 0f, AccentTuning.Faithful, in clk, ref lk));
        Assert.False(sampler.IsHueTableBuilt);

        var vivid = LinearToRgb(sampler.SampleZone(RectN.Full, 0f, AccentTuning.Vivid, in clk, ref lk));
        Assert.True(sampler.IsHueTableBuilt);

        // Plain mean mixes orange + blue into muddy mauve (~188, 102, 188) where R ≈ B.
        Assert.InRange(Math.Abs(faithful.R - faithful.B), 0, 6);

        // Vivid locks onto one real hue (orange) with high saturation and near-zero opposing blue channel!
        Assert.True(vivid.R > 190 && vivid.B < 30, $"Expected vivid orange without blue cancellation, got {vivid}");
    }

    [Fact]
    public void SampleZone_49_51_Oscillation_NeverStrobingOver60Frames()
    {
        var orange = new Rgb(0xFF, 0x78, 0x00);
        var blue = new Rgb(0x00, 0x50, 0xFF);
        var frameA = BuildSplitRatio(160, 90, 0.49, orange, blue, seq: 1);
        var frameB = BuildSplitRatio(160, 90, 0.51, orange, blue, seq: 2);
        var sampler = new FrameSampler();
        var lk = default(AccentLock);
        var clk = ZoneClock.Create(1.0 / 60.0, isSceneCut: false);

        bool? lockedOrange = null;
        var flips = 0;
        for (var i = 0; i < 60; i++)
        {
            sampler.Load(i % 2 == 0 ? frameA : frameB);
            var rgb = LinearToRgb(sampler.SampleZone(RectN.Full, 0f, AccentTuning.Vivid, in clk, ref lk));
            var isOrange = rgb.R > rgb.B;
            if (lockedOrange is null)
            {
                lockedOrange = isOrange;
            }
            else if (lockedOrange.Value != isOrange)
            {
                flips++;
                lockedOrange = isOrange;
            }
        }

        Assert.Equal(0, flips);
    }

    [Fact]
    public void SampleZone_SustainedRivalDominance_SwitchesAfterDwellAndImmediatelyOnCut()
    {
        var orange = new Rgb(0xFF, 0x78, 0x00);
        var blue = new Rgb(0x00, 0x50, 0xFF);
        var mostlyOrange = BuildSplitRatio(160, 90, 0.70, orange, blue, seq: 1);
        var mostlyBlue = BuildSplitRatio(160, 90, 0.25, orange, blue, seq: 2);

        var sampler = new FrameSampler();
        var lk = default(AccentLock);
        var clk = ZoneClock.Create(1.0 / 30.0, isSceneCut: false);

        sampler.Load(mostlyOrange);
        var initial = LinearToRgb(sampler.SampleZone(RectN.Full, 0f, AccentTuning.Vivid, in clk, ref lk));
        Assert.True(initial.R > initial.B, $"Expected initial orange lock, got {initial}");

        // Switch to 75% blue without cut flag -> switches within ~0.25 s (or faster if >2.5x ratio).
        sampler.Load(mostlyBlue);
        Rgb afterDwell = default;
        for (var f = 0; f < 12; f++)
        {
            afterDwell = LinearToRgb(sampler.SampleZone(RectN.Full, 0f, AccentTuning.Vivid, in clk, ref lk));
        }

        Assert.True(afterDwell.B > afterDwell.R, $"Expected lock to switch to blue after sustained dominance, got {afterDwell}");

        // With scene cut flag, switches back to orange on the very first frame!
        var cutClk = ZoneClock.Create(1.0 / 60.0, isSceneCut: true);
        sampler.Load(mostlyOrange);
        var afterCut = LinearToRgb(sampler.SampleZone(RectN.Full, 0f, AccentTuning.Vivid, in cutClk, ref lk));
        Assert.True(afterCut.R > afterCut.B, $"Expected immediate switch on scene cut, got {afterCut}");
    }

    [Fact]
    public void SampleZone_DarkUiAccent_WhitePageIcon_Cursor_AndGreyscale_RespectGuards()
    {
        var sampler = new FrameSampler();
        var clk = ZoneClock.Create(1.0 / 60.0, isSceneCut: false);

        // 1. 70% dark UI (#1E1E1E) + 30% bright blue accent (#0078D4).
        var darkUi = BuildSplitRatio(160, 90, 0.70, new Rgb(0x1E, 0x1E, 0x1E), new Rgb(0x00, 0x78, 0xD4), seq: 1);
        sampler.Load(darkUi);
        var lk1 = default(AccentLock);
        var meanDarkUi = LinearToRgb(sampler.SumLinear(RectN.Full, 0f));
        var vividDarkUi = LinearToRgb(sampler.SampleZone(RectN.Full, 0f, AccentTuning.Vivid, in clk, ref lk1));
        Assert.True(vividDarkUi.B > meanDarkUi.B + 15, $"Expected Vivid to lift blue accent: mean={meanDarkUi} vivid={vividDarkUi}");
        Assert.True(vividDarkUi.R < meanDarkUi.R, $"Expected Vivid to drop dark grey mud: mean={meanDarkUi} vivid={vividDarkUi}");

        // 2. 85% white + 15% blue (#0050FF) -> bright white page stays cleanly white (within 3 codes of mean).
        var whitePage = BuildSplitRatio(160, 90, 0.85, Rgb.White, new Rgb(0x00, 0x50, 0xFF), seq: 2);
        sampler.Load(whitePage);
        var lk2 = default(AccentLock);
        var meanWhite = LinearToRgb(sampler.SumLinear(RectN.Full, 0f));
        var vividWhite = LinearToRgb(sampler.SampleZone(RectN.Full, 0f, AccentTuning.Vivid, in clk, ref lk2));
        Assert.True(vividWhite.DistanceTo(meanWhite) <= 4, $"White page shifted too far: mean={meanWhite}, vivid={vividWhite}");

        // 3. 2-pixel bright red cursor on mid-grey background -> bit-identical to mean.
        var cursorPixels = new byte[160 * 90 * 4];
        for (var i = 0; i < cursorPixels.Length; i += 4)
        {
            cursorPixels[i] = 100;
            cursorPixels[i + 1] = 100;
            cursorPixels[i + 2] = 100;
            cursorPixels[i + 3] = 255;
        }

        cursorPixels[0] = 0; cursorPixels[1] = 0; cursorPixels[2] = 255;
        cursorPixels[4] = 0; cursorPixels[5] = 0; cursorPixels[6] = 255;
        sampler.Load(new ScreenFrame(160, 90, cursorPixels, sequence: 3));
        var lk3 = default(AccentLock);
        var meanCursor = sampler.SumLinear(RectN.Full, 0f);
        var vividCursor = sampler.SampleZone(RectN.Full, 0f, AccentTuning.Vivid, in clk, ref lk3);
        Assert.Equal(meanCursor, vividCursor);

        // 4. Greyscale frame -> bit-identical to mean.
        var grey = BuildSplitRatio(160, 90, 0.50, new Rgb(40, 40, 40), new Rgb(200, 200, 200), seq: 4);
        sampler.Load(grey);
        var lk4 = default(AccentLock);
        Assert.Equal(
            sampler.SumLinear(RectN.Full, 0f),
            sampler.SampleZone(RectN.Full, 0f, AccentTuning.Vivid, in clk, ref lk4));
    }

    [Fact]
    public void FastCbrtAvx2_MatchesMathFCbrtWithinTolerance()
    {
        if (!Avx2.IsSupported)
        {
            return;
        }

        Span<float> inputs = stackalloc float[8];
        Span<float> actual = stackalloc float[8];
        for (var batch = 0; batch < 128; batch++)
        {
            for (var lane = 0; lane < 8; lane++)
            {
                var idx = (batch * 8) + lane;
                inputs[lane] = idx == 0 ? 0f : idx / 1023f;
            }

            var v = Vector256.Create(inputs[0], inputs[1], inputs[2], inputs[3], inputs[4], inputs[5], inputs[6], inputs[7]);
            var r = FrameSampler.FastCbrtAvx2(v);
            r.CopyTo(actual);

            for (var lane = 0; lane < 8; lane++)
            {
                var expected = MathF.Cbrt(inputs[lane]);
                Assert.True(
                    MathF.Abs(actual[lane] - expected) < 2e-5f,
                    $"cbrt({inputs[lane]}) expected {expected}, got {actual[lane]}");
            }
        }
    }

    // ────────────────────────────────────────────────────────────────────────
    // Area 2: Scene Analyzer, Scene-Adaptive Lift & LED-Gamut Cusp Vibrance
    // ────────────────────────────────────────────────────────────────────────

    [Fact]
    public void SceneAnalyzer_IgnoresLetterboxBars_DistinguishesPanFromCut_AndSnapsStatsOnCut()
    {
        var sampler = new FrameSampler();
        var analyzerFull = new FrameSceneAnalyzer();
        var analyzerLetterboxed = new FrameSceneAnalyzer();

        var darkMovieColor = new Rgb(45, 30, 20);
        var fullFrame = BuildSplitRatio(160, 90, 1.0, darkMovieColor, darkMovieColor, seq: 1);
        var letterboxedPixels = new byte[160 * 90 * 4];
        for (var y = 0; y < 90; y++)
        {
            var isBar = y < 14 || y >= 76;
            for (var x = 0; x < 160; x++)
            {
                var i = ((y * 160) + x) * 4;
                letterboxedPixels[i] = isBar ? (byte)0 : darkMovieColor.B;
                letterboxedPixels[i + 1] = isBar ? (byte)0 : darkMovieColor.G;
                letterboxedPixels[i + 2] = isBar ? (byte)0 : darkMovieColor.R;
                letterboxedPixels[i + 3] = 255;
            }
        }

        var letterboxedFrame = new ScreenFrame(160, 90, letterboxedPixels, sequence: 2);

        sampler.Load(fullFrame);
        var mFull = analyzerFull.Update(sampler, 1.0 / 60.0);
        sampler.Load(letterboxedFrame);
        var mBox = analyzerLetterboxed.Update(sampler, 1.0 / 60.0);

        Assert.True(mFull.HasFrameMetrics && mBox.HasFrameMetrics);
        Assert.InRange(MathF.Abs(mFull.MeanL - mBox.MeanL), 0f, 0.02f);
        Assert.InRange(MathF.Abs(mFull.P90L - mBox.P90L), 0f, 0.03f);

        // Hard scene cut from dark warm movie to bright vivid cyan: triggers IsCut and snaps MeanL immediately!
        var brightCyan = BuildSplitRatio(160, 90, 1.0, new Rgb(40, 230, 255), new Rgb(40, 230, 255), seq: 3);
        sampler.Load(brightCyan);
        var afterCut = analyzerFull.Update(sampler, 0.4);
        Assert.True(afterCut.IsCut, $"Expected scene cut, got Moved={afterCut.Moved:F3}, Remixed={afterCut.Remixed:F3}, Score={afterCut.CutScore:F3}");
        Assert.True(afterCut.MeanL > 0.70f, $"Expected MeanL to snap immediately on cut, got {afterCut.MeanL:F3}");

        // Refractory cooldown (< 0.35 s) prevents immediate second cut strobe.
        sampler.Load(fullFrame);
        var duringCooldown = analyzerFull.Update(sampler, 0.05);
        Assert.False(duringCooldown.IsCut);

        // Smooth pan of a repeating vertical stripe pattern moves cells without remixing histogram -> NOT a cut!
        var panAnalyzer = new FrameSceneAnalyzer();
        for (var step = 0; step < 3; step++)
        {
            var panPixels = new byte[160 * 90 * 4];
            var shift = step * 20;
            for (var y = 0; y < 90; y++)
            {
                for (var x = 0; x < 160; x++)
                {
                    var band = ((x + shift) % 160) < 80;
                    var i = ((y * 160) + x) * 4;
                    panPixels[i] = band ? (byte)220 : (byte)20;
                    panPixels[i + 1] = band ? (byte)120 : (byte)40;
                    panPixels[i + 2] = band ? (byte)20 : (byte)220;
                    panPixels[i + 3] = 255;
                }
            }

            sampler.Load(new ScreenFrame(160, 90, panPixels, sequence: 10 + step));
            var panMetrics = panAnalyzer.Update(sampler, 0.4);
            if (step > 0)
            {
                Assert.False(panMetrics.IsCut, $"Pan should not trigger cut: Moved={panMetrics.Moved:F3}, Remixed={panMetrics.Remixed:F3}");
            }
        }
    }

    [Fact]
    public void SceneAnalyzer_PostIdleWallTime_RecoversCutCooldownAndAdvancesEma()
    {
        var sampler = new FrameSampler();
        var analyzer = new FrameSceneAnalyzer();

        var darkFrame = BuildSplitRatio(160, 90, 1.0, new Rgb(45, 30, 20), new Rgb(45, 30, 20), seq: 1);
        var brightCyan = BuildSplitRatio(160, 90, 1.0, new Rgb(40, 230, 255), new Rgb(40, 230, 255), seq: 2);
        var darkFrame2 = BuildSplitRatio(160, 90, 1.0, new Rgb(45, 30, 20), new Rgb(45, 30, 20), seq: 3);
        var brightCyan2 = BuildSplitRatio(160, 90, 1.0, new Rgb(40, 230, 255), new Rgb(40, 230, 255), seq: 4);

        sampler.Load(darkFrame);
        analyzer.Update(sampler, 1.0 / 60.0);

        // First hard cut enters 0.35 s refractory cooldown.
        sampler.Load(brightCyan);
        var firstCut = analyzer.Update(sampler, 0.4);
        Assert.True(firstCut.IsCut);

        // Cut immediately during cooldown is suppressed.
        sampler.Load(darkFrame2);
        var suppressed = analyzer.Update(sampler, 0.05);
        Assert.False(suppressed.IsCut);

        // Multi-second idle wait (2.0 s) recovers cooldown so the next hard cut fires immediately.
        sampler.Load(brightCyan2);
        var postIdleCut = analyzer.Update(sampler, 2.0);
        Assert.True(postIdleCut.IsCut, $"Expected post-idle scene cut after 2.0 s wait, got Score={postIdleCut.CutScore:F3}");

        // Multi-second non-cut wakeup (3.0 s) advances EMA far beyond the legacy 0.5 s clamp (1 - e^-3/1.5 ~= 0.865 vs 0.283).
        var emaAnalyzer = new FrameSceneAnalyzer();
        var dimBase = BuildSplitRatio(160, 90, 1.0, new Rgb(50, 50, 50), new Rgb(50, 50, 50), seq: 10);
        var slightlyBrighter = BuildSplitRatio(160, 90, 0.70, new Rgb(50, 50, 50), new Rgb(180, 180, 180), seq: 11);

        var targetProbe = new FrameSceneAnalyzer();
        sampler.Load(slightlyBrighter);
        var rawTarget = targetProbe.Update(sampler, 1.0 / 60.0);

        sampler.Load(dimBase);
        var initial = emaAnalyzer.Update(sampler, 1.0 / 60.0);
        sampler.Load(slightlyBrighter);
        var afterLongIdle = emaAnalyzer.Update(sampler, 3.0);
        Assert.False(afterLongIdle.IsCut);
        var progress = (afterLongIdle.MeanL - initial.MeanL) / (rawTarget.MeanL - initial.MeanL);
        Assert.InRange(progress, 0.80f, 0.92f);
    }

    [Fact]
    public void SceneAnalyzer_AdvanceTime_ConvergesEmaOn24FpsDuplicateTicks_AndClearsIsCut()
    {
        var sampler = new FrameSampler();
        var baseFrame = BuildSplitRatio(160, 90, 1.0, new Rgb(50, 50, 50), new Rgb(50, 50, 50), seq: 1);
        var shiftedFrame = BuildSplitRatio(160, 90, 0.70, new Rgb(50, 50, 50), new Rgb(180, 180, 180), seq: 2);

        var analyzerContinuous = new FrameSceneAnalyzer();
        var analyzer24Fps = new FrameSceneAnalyzer();

        sampler.Load(baseFrame);
        analyzerContinuous.Update(sampler, 1.0 / 120.0);
        analyzer24Fps.Update(sampler, 1.0 / 120.0);

        // Simulate 3.0 seconds at 120 Hz where a 24 fps video only produces a new frame every 5th tick.
        const double tickDt = 1.0 / 120.0;
        const int totalTicks = 360;
        sampler.Load(shiftedFrame);
        for (var tick = 0; tick < totalTicks; tick++)
        {
            var continuous = analyzerContinuous.Update(sampler, tickDt);
            Assert.False(continuous.IsCut);

            var stepped = (tick % 5) == 0
                ? analyzer24Fps.Update(sampler, tickDt)
                : analyzer24Fps.AdvanceTime(tickDt);
            Assert.False(stepped.IsCut);
        }

        Assert.InRange(MathF.Abs(analyzer24Fps.LastMetrics.MeanL - analyzerContinuous.LastMetrics.MeanL), 0f, 0.003f);
        Assert.InRange(MathF.Abs(analyzer24Fps.LastMetrics.P90L - analyzerContinuous.LastMetrics.P90L), 0f, 0.003f);
        Assert.InRange(MathF.Abs(analyzer24Fps.LastMetrics.MeanC - analyzerContinuous.LastMetrics.MeanC), 0f, 0.003f);

        // AdvanceTime must also clear IsCut immediately and advance cut cooldown across duplicate ticks.
        var cutAnalyzer = new FrameSceneAnalyzer();
        var dark = BuildSplitRatio(160, 90, 1.0, new Rgb(45, 30, 20), new Rgb(45, 30, 20), seq: 20);
        var cyan = BuildSplitRatio(160, 90, 1.0, new Rgb(40, 230, 255), new Rgb(40, 230, 255), seq: 21);

        sampler.Load(dark);
        cutAnalyzer.Update(sampler, 1.0 / 60.0);
        sampler.Load(cyan);
        var cut1 = cutAnalyzer.Update(sampler, 0.4);
        Assert.True(cut1.IsCut);

        for (var i = 0; i < 24; i++)
        {
            var dup = cutAnalyzer.AdvanceTime(1.0 / 60.0); // 24 / 60 = 0.40 s > 0.35 s cooldown
            Assert.False(dup.IsCut);
        }

        sampler.Load(dark);
        var cut2 = cutAnalyzer.Update(sampler, 1.0 / 60.0);
        Assert.True(cut2.IsCut, "Expected duplicate-tick AdvanceTime calls to recover 0.35 s cut cooldown.");
    }

    [Fact]
    public void SceneAnalyzer_IsStatsSettled_SnapsToRawStatsWithinEpsilon_AndResetsCleanly()
    {
        var sampler = new FrameSampler();
        var analyzer = new FrameSceneAnalyzer();

        Assert.True(analyzer.IsStatsSettled);

        var frameA = BuildSplitRatio(160, 90, 1.0, new Rgb(50, 50, 50), new Rgb(50, 50, 50), seq: 1);
        var frameB = BuildSplitRatio(160, 90, 0.70, new Rgb(50, 50, 50), new Rgb(180, 180, 180), seq: 2);

        // First frame snaps immediately -> settled.
        sampler.Load(frameA);
        analyzer.Update(sampler, 1.0 / 60.0);
        Assert.True(analyzer.IsStatsSettled);

        // Non-cut shift -> not settled yet.
        sampler.Load(frameB);
        var shifted = analyzer.Update(sampler, 1.0 / 60.0);
        Assert.False(shifted.IsCut);
        Assert.False(analyzer.IsStatsSettled);

        // Measure exact raw stats of frameB via a fresh analyzer.
        var rawProbe = new FrameSceneAnalyzer();
        var rawB = rawProbe.Update(sampler, 1.0 / 60.0);

        // AdvanceTime converges and snaps cleanly to raw values.
        var ticksToSettle = 0;
        while (!analyzer.IsStatsSettled && ticksToSettle < 1200)
        {
            analyzer.AdvanceTime(1.0 / 60.0);
            ticksToSettle++;
        }

        Assert.True(analyzer.IsStatsSettled, "Expected FrameSceneAnalyzer to settle within 20 s of AdvanceTime ticks.");
        Assert.InRange(ticksToSettle, 10, 900);
        Assert.Equal(rawB.MeanL, analyzer.LastMetrics.MeanL);
        Assert.Equal(rawB.P90L, analyzer.LastMetrics.P90L);
        Assert.Equal(rawB.MeanC, analyzer.LastMetrics.MeanC);

        // Once snapped, further AdvanceTime calls keep exact values without drift.
        var afterSettled = analyzer.AdvanceTime(1.0 / 60.0);
        Assert.Equal(rawB.MeanL, afterSettled.MeanL);
        Assert.Equal(rawB.P90L, afterSettled.P90L);
        Assert.Equal(rawB.MeanC, afterSettled.MeanC);

        // Reset clears raw/smoothed state cleanly.
        analyzer.Reset();
        Assert.True(analyzer.IsStatsSettled);
        Assert.Equal(SceneMetrics.None, analyzer.LastMetrics);
        Assert.Equal(SceneMetrics.None, analyzer.AdvanceTime(0.1));
    }

    [Fact]
    public void SceneAnalyzer_AdvanceTime_ZeroAllocations()
    {
        var sampler = new FrameSampler();
        var analyzer = new FrameSceneAnalyzer();

        var frameA = BuildSplitRatio(160, 90, 1.0, new Rgb(50, 50, 50), new Rgb(50, 50, 50), seq: 1);
        var frameB = BuildSplitRatio(160, 90, 0.70, new Rgb(50, 50, 50), new Rgb(180, 180, 180), seq: 2);

        // Warmup Tier-1 JIT for both converging and settled paths.
        sampler.Load(frameA);
        analyzer.Update(sampler, 1.0 / 60.0);
        sampler.Load(frameB);
        analyzer.Update(sampler, 1.0 / 60.0);
        for (var i = 0; i < 60; i++)
        {
            analyzer.AdvanceTime(1.0 / 60.0);
        }

        Thread.Sleep(50);
        for (var i = 0; i < 40; i++)
        {
            analyzer.AdvanceTime(1.0 / 60.0);
        }

        // Reset back into an actively converging state and verify zero steady-state allocations.
        analyzer.Reset();
        sampler.Load(frameA);
        analyzer.Update(sampler, 1.0 / 60.0);
        sampler.Load(frameB);
        analyzer.Update(sampler, 1.0 / 60.0);

        const int ticks = 200;
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < ticks; i++)
        {
            _ = analyzer.AdvanceTime(1.0 / 60.0);
        }

        var allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0L, (allocAfter - allocBefore) / ticks);
    }

    [Fact]
    public async Task DeviceSlot_Process_BypassesFastPathWhenSceneStatsChange_OnlyWhenSceneAdaptationEnabled()
    {
        var device = new DeviceConfig
        {
            Id = "scene-fastpath-test",
            Name = "Scene Test Light",
            Sku = "H6008",
            Transport = TransportKind.Ble,
            Address = "00:11:22:33:44:55",
            SegmentCount = 1,
        };

        var frame = BuildSplitRatio(160, 90, 1.0, new Rgb(45, 30, 20), new Rgb(45, 30, 20), seq: 1);
        var sampler = new FrameSampler();
        sampler.Load(frame);
        Vector3? screenAverageLinear = sampler.SumLinear(RectN.Full, 0f);

        var darkScene = new SceneMetrics(HasFrameMetrics: true, MeanL: 0.16f, P90L: 0.35f, MeanC: 0.05f, Moved: 0f, Remixed: 0f, CutScore: 0f, IsCut: false);
        var brightScene = new SceneMetrics(HasFrameMetrics: true, MeanL: 0.82f, P90L: 0.96f, MeanC: 0.04f, Moved: 0f, Remixed: 0f, CutScore: 0f, IsCut: false);
        var zoneClock = ZoneClock.Create(1.0 / 60.0, isSceneCut: false);

        // 1. With SceneAdaptation > 0, changing scene stats on the same frame must bypass the unchanged-frame fast-path.
        await using var adaptOutput = new RecordingLightOutput(device);
        var adaptColor = new ColorSettings { Saturation = 1.0, Gamma = 1.0, BlackThreshold = 0, SmoothingMs = 0, RelativeBrightness = 0.5f, SceneAdaptation = 1.0f };
        var adaptConfig = SyncEngine.DeviceSlot.SlotConfig.For(device, adaptColor, new LightingSettings { Mode = LightingMode.ScreenSync }, null);
        var adaptSlot = new SyncEngine.DeviceSlot(device, adaptOutput, "ble:test", []);

        adaptSlot.Process(adaptConfig, sampler, RectN.Full, adaptColor, screenAverageLinear, 1.0 / 60.0, 1.0, in darkScene, in zoneClock, null);
        var darkRgb = adaptOutput.LastRgb;

        adaptSlot.Process(adaptConfig, sampler, RectN.Full, adaptColor, screenAverageLinear, 1.0 / 60.0, 1.02, in brightScene, in zoneClock, null);
        var brightRgb = adaptOutput.LastRgb;

        Assert.True(brightRgb.R < darkRgb.R - 15, $"Expected SceneAdaptation fast-path bypass to update output on same frame: dark={darkRgb} bright={brightRgb}");

        // 2. With SceneAdaptation == 0, changing scene stats on the same frame must stay on the fast-path.
        await using var flatOutput = new RecordingLightOutput(device);
        var flatColor = new ColorSettings { Saturation = 1.0, Gamma = 1.0, BlackThreshold = 0, SmoothingMs = 0, RelativeBrightness = 0.5f, SceneAdaptation = 0.0f };
        var flatConfig = SyncEngine.DeviceSlot.SlotConfig.For(device, flatColor, new LightingSettings { Mode = LightingMode.ScreenSync }, null);
        var flatSlot = new SyncEngine.DeviceSlot(device, flatOutput, "ble:test", []);

        flatSlot.Process(flatConfig, sampler, RectN.Full, flatColor, screenAverageLinear, 1.0 / 60.0, 1.0, in darkScene, in zoneClock, null);
        var submitsAfterFirst = flatOutput.SubmitCount;
        var firstFlatRgb = flatOutput.LastRgb;

        flatSlot.Process(flatConfig, sampler, RectN.Full, flatColor, screenAverageLinear, 1.0 / 60.0, 1.02, in brightScene, in zoneClock, null);
        Assert.Equal(firstFlatRgb, flatOutput.LastRgb);
        Assert.Equal(submitsAfterFirst, flatOutput.SubmitCount);
    }

    private sealed class RecordingLightOutput(DeviceConfig device) : ILightOutput
    {
        public DeviceConfig Device { get; } = device;

        public OutputState State => OutputState.Running;

        public string Status => "Connected";

        public double FramesPerSecond => 0;

        public double PacketsPerSecond => 0;

        public int SubmitCount { get; private set; }

        public Rgb LastRgb { get; private set; }

        public event EventHandler<string>? AddressChanged
        {
            add { }
            remove { }
        }

        public void Start()
        {
        }

        public void Submit(ReadOnlySpan<Rgb> colors, int kelvin = 0, int brightnessPercent = 0)
        {
            SubmitCount++;
            if (!colors.IsEmpty)
            {
                LastRgb = colors[0];
            }
        }

        public void UpdateSettings(DeviceConfig device)
        {
        }

        public Task StopAsync() => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public void SceneAdaptation_LiftsDarkCinema_AndAttenuatesBrightDesktopDarkCorners()
    {
        var darkScene = new SceneMetrics(HasFrameMetrics: true, MeanL: 0.16f, P90L: 0.35f, MeanC: 0.05f, Moved: 0f, Remixed: 0f, CutScore: 0f, IsCut: false);
        var brightDesktop = new SceneMetrics(HasFrameMetrics: true, MeanL: 0.82f, P90L: 0.96f, MeanC: 0.04f, Moved: 0f, Remixed: 0f, CutScore: 0f, IsCut: false);

        var baseSettings = new ColorSettings { Saturation = 1.0, Gamma = 1.0, BlackThreshold = 0, SmoothingMs = 0, RelativeBrightness = 0.0f, SceneAdaptation = 0.0f };
        var adaptSettings = baseSettings.Clone();
        adaptSettings.SceneAdaptation = 1.0f;

        var dimProbe = new Rgb[] { Rgb.Black, new(45, 30, 20), new(80, 50, 30) };
        var baselineOut = new Rgb[3];
        var darkOut = new Rgb[3];
        var brightOut = new Rgb[3];

        new ColorProcessor().Process(dimProbe, baselineOut, baseSettings, DeviceColorAdjust.Neutral, 1.0 / 60.0, in darkScene);
        new ColorProcessor().Process(dimProbe, darkOut, adaptSettings, DeviceColorAdjust.Neutral, 1.0 / 60.0, in darkScene);
        new ColorProcessor().Process(dimProbe, brightOut, adaptSettings, DeviceColorAdjust.Neutral, 1.0 / 60.0, in brightDesktop);

        // Pure black stays pure black.
        Assert.Equal(Rgb.Black, darkOut[0]);
        // Dark cinema scene lifts dim midtones meaningfully.
        Assert.True(darkOut[1].R > baselineOut[1].R + 8, $"Expected dark scene lift: {baselineOut[1]} -> {darkOut[1]}");
        Assert.True(darkOut[2].R > baselineOut[2].R + 8, $"Expected dark scene lift: {baselineOut[2]} -> {darkOut[2]}");
        // Bright desktop adds zero dark lift.
        Assert.Equal(baselineOut[1], brightOut[1]);

        // With RelativeBrightness active, bright desktop dark corners are attenuated vs dark cinema!
        var rbAdapt = adaptSettings.Clone();
        rbAdapt.RelativeBrightness = 0.5f;
        var rbDarkOut = new Rgb[1];
        var rbBrightOut = new Rgb[1];
        var darkCorner = new Rgb[] { new(45, 30, 20) };
        new ColorProcessor().Process(darkCorner, rbDarkOut, rbAdapt, DeviceColorAdjust.Neutral, 1.0 / 60.0, in darkScene);
        new ColorProcessor().Process(darkCorner, rbBrightOut, rbAdapt, DeviceColorAdjust.Neutral, 1.0 / 60.0, in brightDesktop);
        Assert.True(rbBrightOut[0].R < rbDarkOut[0].R - 15, $"Expected bright desktop dark-corner attenuation: dark={rbDarkOut[0]} bright={rbBrightOut[0]}");
    }

    [Fact]
    public void CuspVibrance_EnrichesPastels_PreservesPrimariesAndNeutrals()
    {
        var neutral = new ColorSettings { Saturation = 1.0, Gamma = 1.0, BlackThreshold = 0, SmoothingMs = 0, Vibrance = 0f };
        var vibrant = neutral.Clone();
        vibrant.Vibrance = 1.0f;

        Rgb[] probes = [new(128, 128, 128), new(180, 145, 130), new(255, 0, 0), new(0, 0, 255)];
        var baseOut = new Rgb[probes.Length];
        var vibOut = new Rgb[probes.Length];

        new ColorProcessor().Process(probes, baseOut, neutral, DeviceColorAdjust.Neutral, 1.0 / 60.0);
        new ColorProcessor().Process(probes, vibOut, vibrant, DeviceColorAdjust.Neutral, 1.0 / 60.0);

        // Grey stays bit-identical.
        Assert.Equal(new Rgb(128, 128, 128), vibOut[0]);
        // Pastel peach gains saturation (R - B increases).
        Assert.True((vibOut[1].R - vibOut[1].B) > (baseOut[1].R - baseOut[1].B) + 12, $"Expected pastel punch: {baseOut[1]} -> {vibOut[1]}");
        // Pure primaries stay clean on gamut boundary.
        Assert.Equal(new Rgb(255, 0, 0), vibOut[2]);
        Assert.Equal(new Rgb(0, 0, 255), vibOut[3]);
    }

    // ────────────────────────────────────────────────────────────────────────
    // Area 3: Decoupled-Ratio Blend, Dim Quantizer, Cut Boost & SpatialBlend
    // ────────────────────────────────────────────────────────────────────────

    [Fact]
    public void BlendMode_CrossHueGlide_PreservesChroma_AndEyeComfortPartialDimHoldsHueRay()
    {
        // 1. Cross-hue glide from orange (#FF7800) to blue (#0050FF) stays rich at midpoint (never dips to muddy grey).
        var settings = new ColorSettings
        {
            Transition = TransitionStyle.Blend,
            SmoothingMs = 200,
            BlendDeadband = 0f,
            EyeComfortDamping = false,
            Saturation = 1.0,
            Gamma = 1.0,
            BlackThreshold = 0,
        };

        var proc = new ColorProcessor();
        var outBuf = new Rgb[1];
        var orange = new Rgb(0xFF, 0x78, 0x00);
        var blue = new Rgb(0x00, 0x50, 0xFF);
        var minEndChroma = MathF.Min(Chroma(orange), Chroma(blue));

        proc.Process([orange], outBuf, settings, DeviceColorAdjust.Neutral, 1.0 / 60.0);
        var minMidChroma = float.MaxValue;
        for (var f = 0; f < 90; f++)
        {
            proc.Process([blue], outBuf, settings, DeviceColorAdjust.Neutral, 1.0 / 60.0);
            var ch = Chroma(outBuf[0]);
            if (ch < minMidChroma)
            {
                minMidChroma = ch;
            }
        }

        Assert.True(minMidChroma > minEndChroma * 0.65f, $"Expected chroma-preserving cross-hue glide, minC={minMidChroma:F3} vs end={minEndChroma:F3}");
        Assert.Equal(blue, outBuf[0]);

        // 2. Partial 50% dim with EyeComfortDamping = true holds exact hue ray (no grey washout mid-dim!).
        var eyeSettings = settings.Clone();
        eyeSettings.EyeComfortDamping = true;
        var dimProc = new ColorProcessor();
        var brightOrange = new Rgb(255, 100, 0);
        var halfOrange = new Rgb(140, 55, 0);
        dimProc.Process([brightOrange], outBuf, eyeSettings, DeviceColorAdjust.Neutral, 1.0 / 60.0);
        var startLab = OkLab.FromSrgb(new Vector3(brightOrange.R / 255f, brightOrange.G / 255f, 0f));
        var startCL = MathF.Sqrt((startLab.Y * startLab.Y) + (startLab.Z * startLab.Z)) / startLab.X;

        for (var f = 0; f < 60; f++)
        {
            dimProc.Process([halfOrange], outBuf, eyeSettings, DeviceColorAdjust.Neutral, 1.0 / 60.0);
            Assert.Equal(0, outBuf[0].B);
            var lab = OkLab.FromSrgb(new Vector3(outBuf[0].R / 255f, outBuf[0].G / 255f, 0f));
            var ratio = MathF.Sqrt((lab.Y * lab.Y) + (lab.Z * lab.Z)) / lab.X;
            Assert.InRange(ratio, startCL * 0.90f, startCL * 1.10f);
        }

        static float Chroma(Rgb c)
        {
            var lab = OkLab.FromSrgb(new Vector3(c.R / 255f, c.G / 255f, c.B / 255f));
            return MathF.Sqrt((lab.Y * lab.Y) + (lab.Z * lab.Z));
        }
    }

    [Fact]
    public void BlendMode_SceneCutBoost_AcceleratesConvergenceWithoutOvershoot()
    {
        var baseSettings = new ColorSettings
        {
            Transition = TransitionStyle.Blend,
            SmoothingMs = 300,
            BlendDeadband = 0f,
            EyeComfortDamping = false,
            Saturation = 1.0,
            Gamma = 1.0,
            BlackThreshold = 0,
            SceneCutBoost = 0f,
        };
        var boostSettings = baseSettings.Clone();
        boostSettings.SceneCutBoost = 1.0f;

        var baseProc = new ColorProcessor();
        var boostProc = new ColorProcessor();
        var baseOut = new Rgb[1];
        var boostOut = new Rgb[1];

        var start = new Rgb[] { new(20, 20, 20) };
        var target = new Rgb[] { new(200, 200, 200) };
        var cut = new SceneMetrics(true, 0.7f, 0.8f, 0f, 0.9f, 0.8f, 1.0f, IsCut: true);
        var steady = new SceneMetrics(true, 0.7f, 0.8f, 0f, 0f, 0f, 0f, IsCut: false);

        baseProc.Process(start, baseOut, baseSettings, DeviceColorAdjust.Neutral, 1.0 / 60.0, in steady);
        boostProc.Process(start, boostOut, boostSettings, DeviceColorAdjust.Neutral, 1.0 / 60.0, in steady);

        byte baseAt10 = 0;
        byte boostAt10 = 0;
        for (var f = 1; f <= 90; f++)
        {
            var m = f == 1 ? cut : steady;
            baseProc.Process(target, baseOut, baseSettings, DeviceColorAdjust.Neutral, 1.0 / 60.0, in m);
            boostProc.Process(target, boostOut, boostSettings, DeviceColorAdjust.Neutral, 1.0 / 60.0, in m);

            // Overshoot guard: boosted trajectory must NEVER exceed target (200) while omega decays!
            Assert.True(boostOut[0].R <= 200, $"Frame {f} overshot target 200: got {boostOut[0].R}");
            if (f == 10)
            {
                baseAt10 = baseOut[0].R;
                boostAt10 = boostOut[0].R;
            }
        }

        Assert.True(boostAt10 > baseAt10 + 25, $"Expected faster cut response at frame 10: boost={boostAt10} vs base={baseAt10}");
        Assert.Equal(target[0], boostOut[0]);
    }

    [Fact]
    public void DimQuantizer_StickySuppressesSubCodeJitter_AndGoldenDitherDoesNotCrawl()
    {
        var settings = new ColorSettings
        {
            Transition = TransitionStyle.Blend,
            SmoothingMs = 60,
            BlendDeadband = 0f,
            EyeComfortDamping = false,
            Saturation = 1.0,
            Gamma = 1.0,
            BlackThreshold = 0,
        };

        var proc = new ColorProcessor();
        var out1 = new Rgb[1];
        // Prime to dim level (4.2 / 255 sRGB).
        var baseLin = new Vector3((float)Srgb.ToLinearUnit(4.2f / 255f), (float)Srgb.ToLinearUnit(2.1f / 255f), (float)Srgb.ToLinearUnit(1.05f / 255f));
        proc.ProcessLinear([baseLin], out1, settings, DeviceColorAdjust.Neutral, 1.0 / 60.0);
        var settled = out1[0];

        // Jitter by ±0.35 sRGB codes around 4.2 -> sticky hysteresis holds peak steady (0 toggles!).
        var toggles = 0;
        for (var f = 0; f < 30; f++)
        {
            var jitter = f % 2 == 0 ? 4.45f : 3.95f;
            var jLin = new Vector3((float)Srgb.ToLinearUnit(jitter / 255f), (float)Srgb.ToLinearUnit((jitter * 0.5f) / 255f), (float)Srgb.ToLinearUnit((jitter * 0.25f) / 255f));
            proc.ProcessLinear([jLin], out1, settings, DeviceColorAdjust.Neutral, 1.0 / 60.0);
            if (out1[0] != settled)
            {
                toggles++;
            }
        }

        Assert.Equal(0, toggles);

        // Fixed-threshold golden-ratio dither: changing segment 0 must NOT alter segment 16 (no error-diffusion crawl!).
        var stateless = new ColorSettings { Saturation = 1.0, Gamma = 1.0, BlackThreshold = 0, SmoothingMs = 0 };
        var stripA = new Vector3[32];
        var stripB = new Vector3[32];
        Array.Fill(stripA, new Vector3(0.00045f));
        Array.Fill(stripB, new Vector3(0.00045f));
        stripB[0] = new Vector3(0.5f);

        var outA = new Rgb[32];
        var outB = new Rgb[32];
        new ColorProcessor().ProcessLinear(stripA, outA, stateless, DeviceColorAdjust.Neutral, 1.0 / 60.0, spatialDither: true);
        new ColorProcessor().ProcessLinear(stripB, outB, stateless, DeviceColorAdjust.Neutral, 1.0 / 60.0, spatialDither: true);
        for (var i = 1; i < 32; i++)
        {
            Assert.Equal(outA[i], outB[i]);
        }
    }

    [Fact]
    public void SpatialBlend_TopologyAwareClosedLoop_ThreeSided_DualBars_RegionOnly_BilateralAnd128Segs()
    {
        // 1. Four-sided TV perimeter: single closed-loop BlendRun wrapping 0 <-> N-1.
        var tvRuns = LayoutBuilder.Perimeter(left: 3, top: 5, right: 3, bottom: 4, StartCorner.BottomLeft, clockwise: true);
        var tvDevice = new DeviceConfig { Sku = "H6199", SegmentCount = 15, Runs = tvRuns };
        var tvSlot = SyncEngine.DeviceSlot.SlotConfig.For(tvDevice, new ColorSettings { SpatialBlend = 0.4f }, new LightingSettings(), null);
        var closed = Assert.Single(tvSlot.BlendRuns);
        Assert.True(closed.ClosedLoop);
        Assert.Equal(0, closed.Start);
        Assert.Equal(15, closed.Count);

        // Verify wrap-around symmetry between segment 0 and segment 14.
        var ring = new Vector3[15];
        Array.Fill(ring, new Vector3(0.1f, 0.1f, 0.1f));
        ring[0] = new Vector3(0.25f, 0.1f, 0.1f);
        ColorProcessor.SpatialBlend(ring, 0, ring.Length, strength: 1.0f, closedLoop: true);
        Assert.Equal(ring[1].X, ring[14].X, 4);
        Assert.True(ring[14].X > 0.11f, "Expected wrap-around smoothing between segment 0 and segment 14.");

        // 2. Three-sided U-shaped TV perimeter: single open chain, NOT closed-loop.
        var uRuns = LayoutBuilder.Perimeter(left: 3, top: 5, right: 3, bottom: 0, StartCorner.BottomLeft, clockwise: true);
        var uDevice = new DeviceConfig { Sku = "H6199", SegmentCount = 11, Runs = uRuns };
        var uSlot = SyncEngine.DeviceSlot.SlotConfig.For(uDevice, new ColorSettings { SpatialBlend = 0.4f }, new LightingSettings(), null);
        var uRun = Assert.Single(uSlot.BlendRuns);
        Assert.False(uRun.ClosedLoop);
        Assert.Null(uRun.WrappedIndices);
        Assert.Equal(11, uRun.Count);

        // 3. DualLightBars: isolated per PartIndex (2 separate open runs).
        var barDevice = new DeviceConfig
        {
            Sku = "H6054",
            SegmentCount = 12,
            Runs =
            [
                new SegmentRun { Start = 0, Count = 6, Edge = EdgePreset.Left },
                new SegmentRun { Start = 6, Count = 6, Edge = EdgePreset.Right },
            ],
        };
        var barSlot = SyncEngine.DeviceSlot.SlotConfig.For(barDevice, new ColorSettings { SpatialBlend = 0.4f }, new LightingSettings(), null);
        Assert.Equal(2, barSlot.BlendRuns.Length);
        Assert.Equal(new SyncEngine.DeviceSlot.BlendRun(0, 6), barSlot.BlendRuns[0]);
        Assert.Equal(new SyncEngine.DeviceSlot.BlendRun(6, 6), barSlot.BlendRuns[1]);

        // 4. Region-only Room Placement device (Runs is EMPTY, SegmentRegions populated) regains spatial smoothing!
        var regionOnly = new DeviceConfig
        {
            Sku = "H617C",
            SegmentCount = 6,
            Runs = [],
            SegmentRegions = Enumerable.Range(0, 6)
                .Select(i => new SegmentRegionMapping { SegmentIndex = i, Area = new RectN(i / 6.0, 0, 1 / 6.0, 1) })
                .ToList(),
        };
        var regSlot = SyncEngine.DeviceSlot.SlotConfig.For(regionOnly, new ColorSettings { SpatialBlend = 0.4f }, new LightingSettings(), null);
        var regRun = Assert.Single(regSlot.BlendRuns);
        Assert.Equal(6, regRun.Count);

        // 5. Bilateral edge-preservation: sharp fire/ice edge stays crisp (far less bleed than gentle step).
        var sharp = new Vector3[6];
        for (var i = 0; i < 6; i++) sharp[i] = i < 3 ? new Vector3(1f, 0.1f, 0f) : new Vector3(0f, 0.4f, 1f);
        var beforeEdgeDist = OkLab.Distance(OkLab.FromLinear(sharp[2]), OkLab.FromLinear(sharp[3]));
        ColorProcessor.SpatialBlend(sharp, 0, 6, strength: 1.0f, closedLoop: false);
        var afterEdgeDist = OkLab.Distance(OkLab.FromLinear(sharp[2]), OkLab.FromLinear(sharp[3]));
        Assert.True(afterEdgeDist > beforeEdgeDist * 0.85f, $"Sharp fire/ice edge smeared too much: {beforeEdgeDist:F3} -> {afterEdgeDist:F3}");

        // 6. 128-segment lamp density scaling: multi-stride cascade spreads impulse beyond immediate neighbor.
        var lamp = new Vector3[128];
        Array.Fill(lamp, new Vector3(0.2f, 0.2f, 0.2f));
        lamp[64] = new Vector3(0.32f, 0.2f, 0.2f);
        ColorProcessor.SpatialBlend(lamp, 0, 128, strength: 1.0f, closedLoop: false);
        Assert.True(lamp[60].X > 0.2005f && lamp[68].X > 0.2005f, "Expected multi-stride spread across 128-segment lamp.");
    }

    // ────────────────────────────────────────────────────────────────────────
    // Area 4: ColorSettings, Tolerant JSON, SyncPresets & Legacy Auto-Migration
    // ────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ColorSettings_NewFields_DefaultsResetAdvancedTolerantJsonAndLegacyMigration()
    {
        var defaults = new ColorSettings();
        Assert.Equal(ColorExtractionMode.Faithful, defaults.ExtractionMode);
        Assert.Equal(0f, defaults.SceneAdaptation);
        Assert.Equal(0f, defaults.Vibrance);
        Assert.Equal(0f, defaults.SceneCutBoost);
        Assert.Equal(0.5f, ColorSettings.DefaultSceneAdaptation);

        // ResetAdvancedDefaults preserves ExtractionMode & SceneAdaptation (Live Sync) and resets Vibrance & SceneCutBoost.
        var edited = new ColorSettings
        {
            ExtractionMode = ColorExtractionMode.Vivid,
            SceneAdaptation = 0.75f,
            Vibrance = 0.65f,
            SceneCutBoost = 0.80f,
        };
        edited.ResetAdvancedDefaults();
        Assert.Equal(ColorExtractionMode.Vivid, edited.ExtractionMode);
        Assert.Equal(0.75f, edited.SceneAdaptation);
        Assert.Equal(0f, edited.Vibrance);
        Assert.Equal(0f, edited.SceneCutBoost);

        // Tolerant JSON converter safely falls back to Faithful on unknown future enum strings.
        var unknownEnumJson = """{"color":{"extractionMode":"FutureHyperMode","sceneAdaptation":2.5,"vibrance":-1.0,"sceneCutBoost":0.4}}""";
        var parsed = ConfigStore.Deserialize(unknownEnumJson);
        ConfigStore.Normalize(parsed);
        Assert.Equal(ColorExtractionMode.Faithful, parsed.Color.ExtractionMode);
        Assert.Equal(1.0f, parsed.Color.SceneAdaptation);
        Assert.Equal(0.0f, parsed.Color.Vibrance);
        Assert.Equal(0.4f, parsed.Color.SceneCutBoost);

        // NaN/Infinity normalization.
        parsed.Color.SceneAdaptation = float.NaN;
        parsed.Color.Vibrance = float.PositiveInfinity;
        parsed.Color.SceneCutBoost = float.NegativeInfinity;
        ConfigStore.Normalize(parsed);
        Assert.Equal(0f, parsed.Color.SceneAdaptation);
        Assert.Equal(0f, parsed.Color.Vibrance);
        Assert.Equal(0f, parsed.Color.SceneCutBoost);

        // Untouched legacy v0.5.0 Movie preset auto-migrates to v0.6 Movie preset on Normalize.
        var legacyMovieJson = """
        {
          "color": {
            "transition": "Blend",
            "smoothingMs": 200,
            "blendDeadband": 0.025,
            "eyeComfortDamping": true,
            "saturation": 1.25,
            "gamma": 1.2,
            "relativeBrightness": 0.35,
            "chromaWeight": 0.40,
            "spatialBlend": 0.35,
            "edgeInset": 0.02,
            "minBrightness": 0.02,
            "blackThreshold": 10
          }
        }
        """;
        var migrated = ConfigStore.Deserialize(legacyMovieJson);
        ConfigStore.Normalize(migrated);
        Assert.Equal(SyncPresetKind.Movie, SyncPresets.Detect(migrated.Color));
        Assert.Equal(ColorExtractionMode.Balanced, migrated.Color.ExtractionMode);
        Assert.Equal(0.60f, migrated.Color.SceneAdaptation);

        // Customized v0.5.0 config stays untouched (Faithful / 0).
        var customLegacy = ConfigStore.Deserialize("""{"color":{"saturation":1.44,"chromaWeight":0.40}}""");
        ConfigStore.Normalize(customLegacy);
        Assert.Equal(SyncPresetKind.Custom, SyncPresets.Detect(customLegacy.Color));
        Assert.Equal(ColorExtractionMode.Faithful, customLegacy.Color.ExtractionMode);
    }

    // ────────────────────────────────────────────────────────────────────────
    // Area 5: HDR ScRgb C1 Continuity, Rec.2020 Hue & AVX2/Scalar Parity
    // ────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ScRgb_C1Continuity_Rec2020GreenHue_AndSpecularWhiteMix()
    {
        // C1 numerical slope continuity at K = 0.88: f'(K-) == f'(K+) == 1.0.
        const float eps = 1e-4f;
        var yBelow = ScRgb.MapNormalizedScalar(ScRgb.ShoulderKnee - eps, 0f, 0f).X;
        var yAt = ScRgb.MapNormalizedScalar(ScRgb.ShoulderKnee, 0f, 0f).X;
        var yAbove = ScRgb.MapNormalizedScalar(ScRgb.ShoulderKnee + eps, 0f, 0f).X;
        var slopeLeft = (yAt - yBelow) / eps;
        var slopeRight = (yAbove - yAt) / eps;
        Assert.InRange(slopeLeft, 0.99f, 1.01f);
        Assert.InRange(slopeRight, 0.99f, 1.01f);

        // Rec.2020 pure green in linear sRGB is (-0.587, 1.132, -0.100): min-shift keeps green peak & tight OKLab hue!
        var rec2020Green = new Vector3(-0.587f, 1.132f, -0.100f);
        var mapped = ScRgb.MapNormalizedScalar(rec2020Green.X, rec2020Green.Y, rec2020Green.Z);
        Assert.True(mapped.Y > 0.90f && mapped.X == 0f && mapped.Z > 0f);
        var actualHueDeg = MathF.Atan2(OkLab.FromLinear(mapped).Z, OkLab.FromLinear(mapped).Y) * (180f / MathF.PI);
        Assert.InRange(MathF.Abs(actualHueDeg - 152.6f), 0f, 3.5f);

        // Specular white mix: 2x has 0% white mix, 10x mixes ~13% white, 20x mixes ~47% white.
        var at2x = ScRgb.MapNormalizedScalar(2f, 0f, 0f);
        var at10x = ScRgb.MapNormalizedScalar(10f, 0f, 0f);
        var at20x = ScRgb.MapNormalizedScalar(20f, 0f, 0f);
        Assert.Equal(0f, at2x.Y, 5);
        Assert.InRange(at10x.Y / at10x.X, 0.10f, 0.18f);
        Assert.InRange(at20x.Y / at20x.X, 0.42f, 0.52f);
    }

    [Fact]
    public void ScRgb_Avx2MatchesScalarWithinOneLsb_Across10000PixelsAndTailLengths()
    {
        var rng = new Random(42);
        const int pixelCount = 10_003; // deliberately non-multiple of 8 to exercise AVX2 + scalar tail
        var rgba = new Half[pixelCount * 4];
        for (var i = 0; i < pixelCount; i++)
        {
            var s = i * 4;
            switch (i % 10)
            {
                case 0:
                    rgba[s] = Half.NaN; rgba[s + 1] = Half.NegativeInfinity; rgba[s + 2] = Half.PositiveInfinity;
                    break;
                case 1:
                    // Subnormals (< 6e-5)
                    rgba[s] = BitConverter.UInt16BitsToHalf(0x0010);
                    rgba[s + 1] = BitConverter.UInt16BitsToHalf(0x03FF);
                    rgba[s + 2] = BitConverter.UInt16BitsToHalf(0x8020);
                    break;
                case 2:
                    // Wide-gamut negative scRGB
                    rgba[s] = (Half)(-0.6f * (float)rng.NextDouble());
                    rgba[s + 1] = (Half)(4f * (float)rng.NextDouble());
                    rgba[s + 2] = (Half)(-0.2f * (float)rng.NextDouble());
                    break;
                default:
                    // Full SDR..20x HDR sweep
                    var scale = (float)Math.Pow(10.0, (rng.NextDouble() * 3.0) - 1.5);
                    rgba[s] = (Half)((float)rng.NextDouble() * scale);
                    rgba[s + 1] = (Half)((float)rng.NextDouble() * scale);
                    rgba[s + 2] = (Half)((float)rng.NextDouble() * scale);
                    break;
            }

            rgba[s + 3] = (Half)1f;
        }

        var simdOut = new byte[pixelCount * 4];
        var scalarOut = new byte[pixelCount * 4];
        ScRgb.ToBgra(rgba, simdOut, 2.5f);
        ScRgb.ToBgraScalar(rgba, scalarOut, 2.5f);

        for (var i = 0; i < simdOut.Length; i++)
        {
            var diff = Math.Abs(simdOut[i] - scalarOut[i]);
            Assert.True(diff <= 1, $"Byte {i} (pixel {i / 4} ch {i % 4}) mismatch: simd={simdOut[i]} scalar={scalarOut[i]}");
        }
    }

    // ────────────────────────────────────────────────────────────────────────
    // Stitch 17d6f07e (Idle/Retry dt Reset) + Pillar 1 N6 (Transport-Aware Repeats)
    // ────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task SyncEngine_IdleWakeup_ResetsDeltaTimeToOneNominalFrameInterval()
    {
        var clock = new ManualClock();
        var capture = new IdleThenSwitchCapture(clock);
        var provider = new FakeScreenCaptureProvider(_ => capture);
        var device = new DeviceConfig
        {
            Id = "dt-reset-dev",
            Name = "Strip",
            Transport = TransportKind.Lan,
            LanMode = LanStreamMode.Razer,
            Address = "127.0.0.1",
            SegmentCount = 1,
            Runs = [new SegmentRun { Start = 0, Count = 1, Edge = EdgePreset.FullScreen }],
        };

        var submitted = new List<Rgb>();
        using var gate = new ManualResetEventSlim(false);
        var recording = new CallbackLightOutput(device, c =>
        {
            lock (submitted)
            {
                submitted.Add(c[0]);
                if (c[0].R > 30)
                {
                    gate.Set();
                }
            }
        });

        await using var engine = new SyncEngine(provider, _ => recording, NullLog.Instance)
        {
            TimeProvider = clock,
            Sleep = ts => clock.Advance(ts),
        };

        var config = new AppConfig
        {
            Capture = new CaptureSettings { TargetFps = 60, SampleWidth = 16 },
            Color = new ColorSettings
            {
                Transition = TransitionStyle.Blend,
                SmoothingMs = 150,
                BlendDeadband = 0f,
                EyeComfortDamping = false,
                Saturation = 1.0,
                Gamma = 1.0,
                BlackThreshold = 0,
                SpatialBlend = 0f,
                ChromaWeight = 0f,
            },
            Devices = [device],
        };

        engine.Start(config);
        Assert.True(gate.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken), "Timed out waiting for post-idle blend frame.");
        await engine.StopAsync();

        // Compute the exact expected first frame after a 1/60 s step (vs an un-reset 75 ms idle jump).
        var expectedProc = new ColorProcessor();
        var expected16ms = new Rgb[1];
        expectedProc.Process([new Rgb(30, 0, 0)], expected16ms, config.Color, DeviceColorAdjust.Neutral, 1.0 / 60.0);
        expectedProc.Process([new Rgb(255, 0, 0)], expected16ms, config.Color, DeviceColorAdjust.Neutral, 1.0 / 60.0);

        var jumpProc = new ColorProcessor();
        var jump75ms = new Rgb[1];
        jumpProc.Process([new Rgb(30, 0, 0)], jump75ms, config.Color, DeviceColorAdjust.Neutral, 1.0 / 60.0);
        jumpProc.Process([new Rgb(255, 0, 0)], jump75ms, config.Color, DeviceColorAdjust.Neutral, 0.075);

        Rgb firstPostIdle;
        lock (submitted)
        {
            firstPostIdle = submitted.First(c => c.R > 30);
        }

        Assert.True(
            firstPostIdle.R <= expected16ms[0].R + 4,
            $"Post-idle wakeup jumped too far: got {firstPostIdle.R}, expected ~{expected16ms[0].R} (75 ms jump would be {jump75ms[0].R}).");
        Assert.True(firstPostIdle.R < (jump75ms[0].R + 30) / 2, $"Expected {firstPostIdle.R} << 75 ms jump {jump75ms[0].R}.");
    }

    [Fact]
    public async Task SyncEngine_TransportAwareUnchangedRepeats_BleGetsZeroRepeats_LanRazerGetsTwo()
    {
        var bleDevice = new DeviceConfig
        {
            Id = "ble-n6",
            Name = "BLE Strip",
            Transport = TransportKind.Ble,
            BleMode = BleStreamMode.Segments,
            Address = "A4:C1:38:00:00:01",
            SegmentCount = 2,
        };
        var lanDevice = new DeviceConfig
        {
            Id = "lan-n6",
            Name = "LAN Razer",
            Transport = TransportKind.Lan,
            LanMode = LanStreamMode.Razer,
            Address = "127.0.0.1",
            SegmentCount = 2,
        };

        var bleSubmits = 0;
        var lanSubmits = 0;
        var outputs = new Dictionary<string, ILightOutput>(StringComparer.Ordinal)
        {
            [bleDevice.Id] = new CallbackLightOutput(bleDevice, _ => Interlocked.Increment(ref bleSubmits)),
            [lanDevice.Id] = new CallbackLightOutput(lanDevice, _ => Interlocked.Increment(ref lanSubmits)),
        };

        var capture = FakeScreenCaptureProvider.Solid(new Rgb(120, 60, 200), incrementSequence: false);
        await using var engine = new SyncEngine(capture, d => outputs[d.Id], NullLog.Instance);

        var config = new AppConfig
        {
            Capture = new CaptureSettings { TargetFps = 60, SampleWidth = 16 },
            Color = new ColorSettings { Saturation = 1.0, Gamma = 1.0, SmoothingMs = 0, BlackThreshold = 0, SpatialBlend = 0f },
            Devices = [bleDevice, lanDevice],
        };

        engine.Start(config);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref lanSubmits) >= 3 && engine.LoopIterationCount >= 10, 3000));
        await engine.StopAsync();

        Assert.Equal(1, Volatile.Read(ref bleSubmits)); // 1 initial submit + 0 unchanged repeats for BLE
        Assert.Equal(3, Volatile.Read(ref lanSubmits)); // 1 initial submit + 2 unchanged repeats for LAN Razer
    }

    // ────────────────────────────────────────────────────────────────────────
    // Performance & Zero-Allocation Budget (< 0.5 ms/frame, 0 B/frame)
    // ────────────────────────────────────────────────────────────────────────

    [Fact]
    public void FullColorPipeline_160x90_156Segments_VividSceneAdaptiveBlend_ZeroAllocAndUnderHalfMs()
    {
        const int width = 160;
        const int height = 90;
        const int totalSegments = 156; // 128-seg lamp + 15-seg TV + 12-seg bars + 1-seg bulb

        // Prepare two alternating HDR Half4 frames (160x90) to force full ScRgb + SAT + cell + hue-table rebuild every frame.
        var hdrA = new Half[width * height * 4];
        var hdrB = new Half[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = ((y * width) + x) * 4;
                var left = x < width / 2;
                hdrA[i] = left ? (Half)3.0f : (Half)0.1f;
                hdrA[i + 1] = left ? (Half)1.2f : (Half)0.9f;
                hdrA[i + 2] = left ? (Half)0.05f : (Half)4.0f;
                hdrA[i + 3] = (Half)1f;

                hdrB[i] = left ? (Half)2.8f : (Half)0.15f;
                hdrB[i + 1] = left ? (Half)1.1f : (Half)1.0f;
                hdrB[i + 2] = left ? (Half)0.08f : (Half)3.8f;
                hdrB[i + 3] = (Half)1f;
            }
        }

        var bgraA = new byte[width * height * 4];
        var bgraB = new byte[width * height * 4];
        var frameA = new ScreenFrame(width, height, bgraA, sequence: 1);
        var frameB = new ScreenFrame(width, height, bgraB, sequence: 2);

        var sampler = new FrameSampler();
        var analyzer = new FrameSceneAnalyzer();
        var processor = new ColorProcessor();
        var settings = new ColorSettings();
        SyncPresets.Apply(settings, SyncPresetKind.Movie);
        settings.ExtractionMode = ColorExtractionMode.Vivid;
        settings.SceneAdaptation = 0.6f;
        settings.Vibrance = 0.4f;
        settings.SceneCutBoost = 0.5f;

        var zones = new RectN[totalSegments];
        for (var s = 0; s < totalSegments; s++)
        {
            zones[s] = new RectN((s % 32) / 32.0, (s / 32) / 5.0, 1.0 / 32.0, 0.2);
        }

        var locks = new AccentLock[totalSegments];
        var rawLinear = new Vector3[totalSegments];
        var rgbOut = new Rgb[totalSegments];
        var tune = AccentTuning.ForMode(settings.ExtractionMode);

        void RunOneFrame(bool toggle)
        {
            var hdr = toggle ? hdrA : hdrB;
            var frame = toggle ? frameA : frameB;
            ScRgb.ToBgra(hdr, frame.Bgra, ScRgb.DefaultSdrWhite);
            sampler.Load(frame);
            var scene = analyzer.Update(sampler, 1.0 / 60.0);
            var clk = ZoneClock.Create(1.0 / 60.0, scene.IsCut);
            var prevDir = Vector2.Zero;
            for (var s = 0; s < totalSegments; s++)
            {
                rawLinear[s] = sampler.SampleZone(zones[s], settings.ChromaWeight, tune, in clk, ref locks[s], prevDir);
                prevDir = new Vector2(locks[s].A, locks[s].B);
            }

            ColorProcessor.SpatialBlend(rawLinear, 0, 128, settings.SpatialBlend, closedLoop: false);
            ColorProcessor.SpatialBlend(rawLinear, 128, 15, settings.SpatialBlend, closedLoop: true);
            processor.ProcessLinear(rawLinear, rgbOut, settings, DeviceColorAdjust.Neutral, 1.0 / 60.0, in scene, spatialDither: true);
        }

        // Warmup Tier-1 RyuJIT (>30 calls + brief pause for background tier-up) & allocate reusable buffers.
        for (var i = 0; i < 100; i++)
        {
            RunOneFrame((i & 1) == 0);
        }

        Thread.Sleep(50);
        for (var i = 0; i < 40; i++)
        {
            RunOneFrame((i & 1) == 0);
        }

        // 1. Steady-state zero-allocation guarantee.
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
        {
            RunOneFrame((i & 1) == 0);
        }

        var allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0, allocAfter - allocBefore);

        // 2. Deterministic ThreadCpuTime performance measurement (< 0.5 ms/frame in Release; allow generous Debug margin).
        const int frames = 1000;
        var cpuStart = ThreadCpuTime.Now;
        for (var i = 0; i < frames; i++)
        {
            RunOneFrame((i & 1) == 0);
        }

        var cpuElapsed = ThreadCpuTime.Now - cpuStart;
        var msPerFrame = cpuElapsed.TotalMilliseconds / frames;

        // Also measure SDR (no ScRgb) full pipeline.
        var sdrStart = ThreadCpuTime.Now;
        for (var i = 0; i < frames; i++)
        {
            var frame = (i & 1) == 0 ? frameA : frameB;
            sampler.Load(frame);
            var scene = analyzer.Update(sampler, 1.0 / 60.0);
            var clk = ZoneClock.Create(1.0 / 60.0, scene.IsCut);
            var prevDir = Vector2.Zero;
            for (var s = 0; s < totalSegments; s++)
            {
                rawLinear[s] = sampler.SampleZone(zones[s], settings.ChromaWeight, tune, in clk, ref locks[s], prevDir);
                prevDir = new Vector2(locks[s].A, locks[s].B);
            }

            ColorProcessor.SpatialBlend(rawLinear, 0, 128, settings.SpatialBlend, closedLoop: false);
            ColorProcessor.SpatialBlend(rawLinear, 128, 15, settings.SpatialBlend, closedLoop: true);
            processor.ProcessLinear(rawLinear, rgbOut, settings, DeviceColorAdjust.Neutral, 1.0 / 60.0, in scene, spatialDither: true);
        }

        var sdrMsPerFrame = (ThreadCpuTime.Now - sdrStart).TotalMilliseconds / frames;

        output.WriteLine($"Full 160x90 + 156-seg Vivid/SceneAdaptive/Bilateral/Blend pipeline: HDR={msPerFrame:F3} ms/f, SDR={sdrMsPerFrame:F3} ms/f ({allocAfter - allocBefore} B alloc).");

#if DEBUG
        Assert.True(msPerFrame < 3.0, $"Debug HDR CPU/frame too high: {msPerFrame:F3} ms");
#else
        Assert.True(sdrMsPerFrame < 0.5, $"Release SDR CPU/frame exceeded 0.5 ms budget: {sdrMsPerFrame:F3} ms");
        Assert.True(msPerFrame < 0.65, $"Release HDR CPU/frame exceeded 0.65 ms budget: {msPerFrame:F3} ms");
#endif
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks = TimeSpan.FromSeconds(1).Ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public void Advance(TimeSpan delta) => Interlocked.Add(ref _ticks, delta.Ticks);
    }

    private sealed class IdleThenSwitchCapture(ManualClock clock) : IScreenCapture
    {
        private readonly ScreenFrame _dimRed = BuildSplitRatio(16, 9, 1.0, new Rgb(30, 0, 0), new Rgb(30, 0, 0), seq: 1);
        private readonly ScreenFrame _red = BuildSplitRatio(16, 9, 1.0, new Rgb(255, 0, 0), new Rgb(255, 0, 0), seq: 2);
        private int _calls;
        private bool _switched;

        public string Description => "Simulated idle capture";

        public ScreenFrame? CaptureFrame(int timeoutMs) => CaptureFrame(timeoutMs, settled: false);

        public ScreenFrame? CaptureFrame(int timeoutMs, bool settled)
        {
            _calls++;
            if (_calls == 1)
            {
                clock.Advance(TimeSpan.FromMilliseconds(16));
                return _dimRed;
            }

            if (!settled && !_switched)
            {
                clock.Advance(TimeSpan.FromMilliseconds(16));
                return null;
            }

            if (settled && !_switched)
            {
                // Simulate a full 75 ms idle wait ending with a fresh red frame!
                clock.Advance(TimeSpan.FromMilliseconds(timeoutMs));
                _switched = true;
                return _red;
            }

            clock.Advance(TimeSpan.FromMilliseconds(16));
            return null;
        }

        public void Dispose()
        {
        }
    }

    private sealed class CallbackLightOutput(DeviceConfig device, Action<Rgb[]> onSubmit) : ILightOutput
    {
        public DeviceConfig Device { get; private set; } = device;
        public OutputState State => OutputState.Running;
        public string Status => "Streaming";
        public double FramesPerSecond => 60;
        public double PacketsPerSecond => 60;
        public event EventHandler<string>? AddressChanged { add { } remove { } }
        public void Start() { }
        public Task StopAsync() => Task.CompletedTask;
        public void Submit(ReadOnlySpan<Rgb> colors, int colorTemperatureK = 0, int brightnessPercent = 0) => onSubmit(colors.ToArray());
        public void UpdateSettings(DeviceConfig device) => Device = device;
        public Task PowerOffAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
