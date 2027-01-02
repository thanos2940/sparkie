using System.Numerics;
using System.Runtime.CompilerServices;
using Sparkie.Core.Color;

namespace Sparkie.Core.Capture;

/// <summary>
/// Frame-level perceptual scene statistics and scene-cut metrics computed once per captured frame
/// from the downsampled OKLab cell grid in <see cref="FrameSampler"/>.
/// </summary>
public readonly record struct SceneMetrics(
    bool HasFrameMetrics,
    float MeanL,
    float P90L,
    float MeanC,
    float Moved,
    float Remixed,
    float CutScore,
    bool IsCut)
{
    /// <summary>Sentinel value when no frame-level scene analysis was supplied (preserves legacy direct calls).</summary>
    public static SceneMetrics None => default;
}

/// <summary>
/// Computes letterbox-immune scene lightness/chroma statistics (<c>MeanL</c>, <c>P90L</c>, <c>MeanC</c>)
/// smoothed with a 1.5 s EMA (snapped immediately on scene cuts), plus a perceptual frame-level
/// scene-cut detector (<c>Moved * Remixed</c>) with a 0.35 s refractory cooldown.
/// Zero steady-state heap allocations per frame.
/// </summary>
public sealed class FrameSceneAnalyzer
{
    private const float ActiveCellMinL = 0.04f;
    private const int MinActiveCells = 16;
    private const float StatsTauSeconds = 1.5f;
    private const float CutCooldownSeconds = 0.35f;
    private const int LightnessBins = 8;
    private const int HueSectors = 8;
    private const int HistLength = LightnessBins + HueSectors + 1; // 8 lightness + 8 hue + 1 neutral = 17
    private const int P90Bins = 64;

    private Vector3[] _prevCells = [];
    private int _prevCols;
    private int _prevRows;
    private bool _hasPrevCells;

    private readonly float[] _curHist = new float[HistLength];
    private readonly float[] _prevHist = new float[HistLength];
    private bool _hasPrevHist;

    private float _smoothedMeanL = 0.5f;
    private float _smoothedP90L = 0.75f;
    private float _smoothedMeanC = 0.10f;
    private bool _hasSmoothedStats;
    private float _timeSinceLastCut = CutCooldownSeconds;
    private SceneMetrics _lastMetrics = SceneMetrics.None;

    /// <summary>Most recently computed metrics.</summary>
    public SceneMetrics LastMetrics => _lastMetrics;

    /// <summary>
    /// Clears temporal cell/histogram history (call when capture source, resolution, HDR state,
    /// or SDR white level changes so display reconfigurations do not trigger false scene cuts).
    /// </summary>
    public void Reset()
    {
        _hasPrevCells = false;
        _hasPrevHist = false;
        _hasSmoothedStats = false;
        _timeSinceLastCut = CutCooldownSeconds;
        _lastMetrics = SceneMetrics.None;
    }

    /// <summary>
    /// Resets only the previous-frame comparison buffer (suppresses a false cut on the next frame)
    /// while keeping smoothed scene statistics intact.
    /// </summary>
    public void ResetCutHistory()
    {
        _hasPrevCells = false;
        _hasPrevHist = false;
    }

    /// <summary>
    /// Analyzes the currently loaded frame in <paramref name="sampler"/> and updates temporal scene state.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public SceneMetrics Update(FrameSampler sampler, double dtSeconds)
    {
        ArgumentNullException.ThrowIfNull(sampler);

        var cells = sampler.GetCellLab(out var cols, out var rows);
        var count = cols * rows;
        if (count <= 0)
        {
            _lastMetrics = SceneMetrics.None;
            return _lastMetrics;
        }

        var dt = (float)Math.Clamp(double.IsFinite(dtSeconds) ? dtSeconds : 0.0, 0.0, 0.5);
        _timeSinceLastCut = MathF.Min(10f, _timeSinceLastCut + dt);

        if (_prevCells.Length < count)
        {
            _prevCells = new Vector3[count];
            _hasPrevCells = false;
            _hasPrevHist = false;
        }

        var dimensionsMatch = _hasPrevCells && _prevCols == cols && _prevRows == rows;

        Span<int> lHist64 = stackalloc int[P90Bins];
        lHist64.Clear();
        Array.Clear(_curHist);

        var activeCount = 0;
        var sumL = 0f;
        var sumC = 0f;
        var movedSum = 0f;
        var invCount = 1f / count;
        var halfWeight = 0.5f * invCount;

        ref var cellsRef = ref System.Runtime.InteropServices.MemoryMarshal.GetReference(cells);
        ref var prevRef = ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(_prevCells);
        ref var curHistRef = ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(_curHist);

        for (var i = 0; i < count; i++)
        {
            var lab = Unsafe.Add(ref cellsRef, i);
            var l = Math.Clamp(lab.X, 0f, 1f);
            var a = lab.Y;
            var b = lab.Z;
            var cSq = (a * a) + (b * b);
            var c = cSq > 0f ? MathF.Sqrt(cSq) : 0f;

            // 1. Active cell stats (L > 0.04 automatically ignores black letterbox bars).
            if (l > ActiveCellMinL)
            {
                activeCount++;
                sumL += l;
                sumC += c;
                var bin64 = Math.Min(P90Bins - 1, (int)(l * P90Bins));
                lHist64[bin64]++;
            }

            // 2. Soft 8-bin lightness histogram (weight 0.5 per cell).
            var lPos = l * (LightnessBins - 1);
            var lb0 = Math.Min(LightnessBins - 1, (int)lPos);
            var lb1 = Math.Min(LightnessBins - 1, lb0 + 1);
            var lf = lPos - lb0;
            Unsafe.Add(ref curHistRef, lb0) += halfWeight * (1f - lf);
            Unsafe.Add(ref curHistRef, lb1) += halfWeight * lf;

            // 3. Soft 8-sector hue + 1-neutral histogram (weight 0.5 per cell).
            var chromaGate = SmoothStep(0.03f, 0.08f, c);
            var neutralW = halfWeight * (1f - chromaGate);
            Unsafe.Add(ref curHistRef, LightnessBins + HueSectors) += neutralW;
            if (chromaGate > 0f)
            {
                var hueW = halfWeight * chromaGate;
                var q = b / (MathF.Abs(a) + MathF.Abs(b) + 1e-12f);
                var t = 2f * (a < 0f ? 2f - q : b < 0f ? 4f + q : q);
                var ti = (int)t;
                var k0 = ti & 7;
                var k1 = (k0 + 1) & 7;
                var hf = t - ti;
                Unsafe.Add(ref curHistRef, LightnessBins + k0) += hueW * (1f - hf);
                Unsafe.Add(ref curHistRef, LightnessBins + k1) += hueW * hf;
            }

            // 4. Per-cell perceptual movement against previous frame.
            if (dimensionsMatch)
            {
                var diff = lab - Unsafe.Add(ref prevRef, i);
                var dSq = diff.LengthSquared();
                if (dSq > 0.0036f) // 0.06^2
                {
                    movedSum += dSq >= 0.0196f ? 1f : SmoothStep(0.06f, 0.14f, MathF.Sqrt(dSq));
                }
            }
        }

        // Compute raw MeanL, P90L, MeanC.
        float rawMeanL;
        float rawP90L;
        float rawMeanC;
        if (activeCount >= MinActiveCells)
        {
            var invActive = 1f / activeCount;
            rawMeanL = sumL * invActive;
            rawMeanC = sumC * invActive;

            var targetRank = (int)MathF.Ceiling(activeCount * 0.90f);
            var cumulative = 0;
            var p90Bin = P90Bins - 1;
            for (var bin = 0; bin < P90Bins; bin++)
            {
                cumulative += lHist64[bin];
                if (cumulative >= targetRank)
                {
                    p90Bin = bin;
                    break;
                }
            }

            rawP90L = (p90Bin + 0.5f) / P90Bins;
        }
        else
        {
            // Entirely black / fade-to-black frame.
            rawMeanL = 0f;
            rawP90L = 0f;
            rawMeanC = 0f;
        }

        var moved = dimensionsMatch ? movedSum * invCount : 0f;
        var remixed = 0f;
        if (dimensionsMatch && _hasPrevHist)
        {
            var l1 = 0f;
            for (var h = 0; h < HistLength; h++)
            {
                l1 += MathF.Abs(_curHist[h] - _prevHist[h]);
            }

            remixed = 0.5f * l1;
        }

        var cutScore = dimensionsMatch
            ? SmoothStep(0.35f, 0.65f, moved) * SmoothStep(0.15f, 0.40f, remixed)
            : 0f;
        var isCut = cutScore > 0.50f && _timeSinceLastCut >= CutCooldownSeconds;
        if (isCut)
        {
            _timeSinceLastCut = 0f;
        }

        // Smooth scene statistics with tau = 1.5 s, snapping immediately on a detected cut or first frame.
        if (!_hasSmoothedStats || isCut || dt <= 0f)
        {
            _smoothedMeanL = rawMeanL;
            _smoothedP90L = rawP90L;
            _smoothedMeanC = rawMeanC;
            _hasSmoothedStats = true;
        }
        else
        {
            var alpha = 1f - MathF.Exp(-dt / StatsTauSeconds);
            _smoothedMeanL += (rawMeanL - _smoothedMeanL) * alpha;
            _smoothedP90L += (rawP90L - _smoothedP90L) * alpha;
            _smoothedMeanC += (rawMeanC - _smoothedMeanC) * alpha;
        }

        // Save current cells & histogram for next frame comparison (zero allocation).
        cells[..count].CopyTo(_prevCells);
        _curHist.CopyTo(_prevHist, 0);
        _prevCols = cols;
        _prevRows = rows;
        _hasPrevCells = true;
        _hasPrevHist = true;

        _lastMetrics = new SceneMetrics(
            HasFrameMetrics: true,
            MeanL: _smoothedMeanL,
            P90L: _smoothedP90L,
            MeanC: _smoothedMeanC,
            Moved: moved,
            Remixed: remixed,
            CutScore: cutScore,
            IsCut: isCut);
        return _lastMetrics;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float SmoothStep(float e0, float e1, float x)
    {
        var t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f);
        return t * t * (3f - (2f * t));
    }
}
