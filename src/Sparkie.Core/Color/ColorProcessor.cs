using System.Numerics;
using System.Runtime.CompilerServices;
using Sparkie.Core.Capture;

namespace Sparkie.Core.Color;

/// <summary>Per-device colour correction (brightness, RGB white-balance gains, Kelvin colour temperature, per-light gamma, relative brightness boost).</summary>
public readonly record struct DeviceColorAdjust(
    double Brightness,
    double RedGain,
    double GreenGain,
    double BlueGain,
    int ColorTemperatureK = ColorTemperature.NeutralKelvin,
    float Gamma = 1.0f,
    float RelativeBrightness = 0.0f)
{
    public static DeviceColorAdjust Neutral => new(1, 1, 1, 1, ColorTemperature.NeutralKelvin, 1.0f, 0.0f);
}

/// <summary>
/// Turns raw zone averages into the colours sent to one device: soft-knee black level, scene-adaptive dark lift,
/// linear-light desaturation or cusp-aware OKLab vibrance/saturation, global + per-light output gamma, filmic
/// relative brightness boost (with bright-desktop attenuation), post-tone white balance (Kelvin + RGB gains),
/// brightness / minimum backlight floor, temporal smoothing (perceptual OKLab One-Euro, EMA, or decoupled-ratio
/// chroma-preserving OKLab critically damped blend with scene-cut boost), and peak-first sticky quantization with
/// fixed-threshold golden-ratio spatial dithering. Keeps per-segment smoothing state, so use one instance per device.
/// </summary>
public sealed class ColorProcessor
{
    // Pre-gamma perceptual brightness where relative-brightness rolloff reaches full strength.
    private const float RelativeBrightnessKnee = 0.25f;

    // Filmic power exponent defining the full-strength vivid target (srgb^0.44) so dim scenes lift richly without pumping noise.
    private const float RelativeBrightnessVividExponent = 0.44f;

    // Bilateral spatial blend edge scale (OKLab ΔE).
    private const float SpatialEdgeScaleSq = 0.18f * 0.18f;

    // Golden-ratio conjugate for deterministic, crawl-free per-segment spatial dithering.
    private const float GoldenRatioConjugate = 0.61803399f;

    // Sticky quantization hysteresis band (in 8-bit sRGB codes) during active smoothing.
    private const float StickyQuantizeThreshold = 0.7f;

    private struct BlendState
    {
        public float L, Lc, A, B, C;
        public float VL, VLc, VA, VB, VC;
    }

    private Vector3[] _state = [];
    private Vector3[] _dxState = [];
    private Vector3[] _respLab = [];
    private bool[] _hasState = [];
    private bool[] _hasRespLab = [];
    private byte[] _lastPeak = [];
    private bool[] _hasLastPeak = [];
    private bool _isSettled;
    private bool _stateUniform = true;

    // Smooth blend: decoupled lightness + chroma-ratio OKLab state and hysteresis/leaky committed target.
    private BlendState[] _blend = [];
    private Vector3[] _committed = [];
    private Vector3[] _committedLinear = [];
    private Vector3[] _committedLab = [];
    private bool[] _committedIsLinear = [];
    private bool[] _hasLab = [];
    private bool[] _blendMoving = [];
    private bool _wasBlend;

    // Frame-level scene-cut boost decay state.
    private float _timeSinceCut = 10f;
    private float _cutStrength;

    /// <summary>
    /// True once all channels have been processed and temporal smoothing has converged to the latest targets
    /// (or smoothing is disabled). Reset whenever state is cleared or channel count changes.
    /// </summary>
    public bool IsSettled => _isSettled;

    public void Reset()
    {
        Array.Clear(_hasState);
        Array.Clear(_hasRespLab);
        Array.Clear(_dxState);
        Array.Clear(_committedIsLinear);
        Array.Clear(_hasLab);
        Array.Clear(_blendMoving);
        Array.Clear(_hasLastPeak);
        _timeSinceCut = 10f;
        _cutStrength = 0f;
        _isSettled = false;
        _stateUniform = true;
    }

    public void Process(ReadOnlySpan<Rgb> input, Span<Rgb> output, ColorSettings settings, DeviceColorAdjust adjust, double dtSeconds)
        => Process(input, output, settings, adjust, dtSeconds, SceneMetrics.None);

    public void Process(ReadOnlySpan<Rgb> input, Span<Rgb> output, ColorSettings settings, DeviceColorAdjust adjust, double dtSeconds, in SceneMetrics scene)
    {
        var linear = input.Length <= 256 ? stackalloc Vector3[input.Length] : new Vector3[input.Length];
        for (var i = 0; i < input.Length; i++)
        {
            var c = input[i];
            linear[i] = new Vector3(
                (float)Srgb.ToLinear(c.R),
                (float)Srgb.ToLinear(c.G),
                (float)Srgb.ToLinear(c.B));
        }

        ProcessLinear(linear, output, settings, adjust, dtSeconds, in scene, spatialDither: false);
    }

    /// <summary>
    /// Processes a single uniform linear-light colour across all channels in <paramref name="output"/>,
    /// computing stateless colour correction once and stepping temporal smoothing only on channel 0
    /// once per-channel smoothing state is uniform (while preserving spatial dithering at quantization).
    /// </summary>
    public void ProcessUniformLinear(
        Vector3 linearColor,
        Span<Rgb> output,
        ColorSettings settings,
        DeviceColorAdjust adjust,
        double dtSeconds,
        bool spatialDither = false)
        => ProcessUniformLinear(linearColor, output, settings, adjust, dtSeconds, SceneMetrics.None, spatialDither);

    public void ProcessUniformLinear(
        Vector3 linearColor,
        Span<Rgb> output,
        ColorSettings settings,
        DeviceColorAdjust adjust,
        double dtSeconds,
        in SceneMetrics scene,
        bool spatialDither = false)
    {
        EnsureBuffers(output.Length);
        if (output.Length == 0)
        {
            _isSettled = true;
            return;
        }

        var p = PrepareFrame(settings, adjust, dtSeconds, in scene);
        var useDither = spatialDither && output.Length >= 16;

        if (_stateUniform || !p.SmoothingEnabled || output.Length == 1)
        {
            var target = ComputeTarget(linearColor, allowLinearBlend: _hasState[0], in p, out var targetIsLinear);
            var settleTarget = StepChannel(0, target, targetIsLinear, settings, in p, out var snapped, out var blendArrived);
            var s = _state[0];
            var sticky = p.SmoothingEnabled && !snapped && !blendArrived;

            if (useDither)
            {
                var baseQuantized = QuantizeChannel(0, s, sticky: sticky, ditherOffset: 0f);
                for (var i = 0; i < output.Length; i++)
                {
                    var ditherOffset = GoldenDitherOffset(i);
                    output[i] = QuantizeChannelStateless(s, ditherOffset, sticky ? _lastPeak[0] : (byte?)null);
                }

                _stateUniform = true;
                _isSettled = snapped || IsChannelSettled(0, settleTarget, baseQuantized, p.Blend, blendArrived);
            }
            else
            {
                var quantized = QuantizeChannel(0, s, sticky: sticky, ditherOffset: 0f);
                output.Fill(quantized);
                _stateUniform = true;
                _isSettled = snapped || IsChannelSettled(0, settleTarget, quantized, p.Blend, blendArrived);
            }

            return;
        }

        var allHaveState = true;
        if (p.CanUseLinearBlend)
        {
            for (var i = 0; i < output.Length; i++)
            {
                if (!_hasState[i])
                {
                    allHaveState = false;
                    break;
                }
            }
        }
        else
        {
            allHaveState = false;
        }

        var sharedTarget = ComputeTarget(linearColor, allowLinearBlend: allHaveState, in p, out var sharedTargetIsLinear);
        var allSettled = true;
        var allMatchZero = true;

        for (var i = 0; i < output.Length; i++)
        {
            var settleTarget = StepChannel(i, sharedTarget, sharedTargetIsLinear, settings, in p, out var snapped, out var blendArrived);
            var s = _state[i];
            var sticky = p.SmoothingEnabled && !snapped && !blendArrived;
            var quantized = QuantizeChannel(i, s, sticky: sticky, ditherOffset: 0f);
            output[i] = useDither
                ? QuantizeChannelStateless(s, GoldenDitherOffset(i), sticky ? _lastPeak[i] : (byte?)null)
                : quantized;

            if (!snapped && allSettled && !IsChannelSettled(i, settleTarget, quantized, p.Blend, blendArrived))
            {
                allSettled = false;
            }

            if (i > 0 && allMatchZero && !ChannelStateMatchesZero(i, p.Blend))
            {
                allMatchZero = false;
            }
        }

        if (allMatchZero)
        {
            _stateUniform = true;
        }

        _isSettled = allSettled;
    }

    public void ProcessLinear(
        ReadOnlySpan<Vector3> linearInput,
        Span<Rgb> output,
        ColorSettings settings,
        DeviceColorAdjust adjust,
        double dtSeconds,
        bool spatialDither = false,
        ReadOnlySpan<int> groupLeaders = default)
        => ProcessLinear(linearInput, output, settings, adjust, dtSeconds, SceneMetrics.None, spatialDither, groupLeaders);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void ProcessLinear(
        ReadOnlySpan<Vector3> linearInput,
        Span<Rgb> output,
        ColorSettings settings,
        DeviceColorAdjust adjust,
        double dtSeconds,
        in SceneMetrics scene,
        bool spatialDither = false,
        ReadOnlySpan<int> groupLeaders = default)
    {
        EnsureBuffers(linearInput.Length);
        if (_stateUniform && linearInput.Length > 1)
        {
            BroadcastUniformState();
        }

        var p = PrepareFrame(settings, adjust, dtSeconds, in scene);
        var useDither = spatialDither && output.Length >= 16;
        var allSettled = true;
        var hasGroups = groupLeaders.Length >= linearInput.Length && linearInput.Length > 1;
        var hasForwardLeader = false;

        for (var i = 0; i < linearInput.Length; i++)
        {
            if (hasGroups)
            {
                var leader = groupLeaders[i];
                if (leader != i && (uint)leader < (uint)linearInput.Length && groupLeaders[leader] == leader)
                {
                    if (leader < i)
                    {
                        CopyChannelState(leader, i);
                        output[i] = output[leader];
                    }
                    else
                    {
                        hasForwardLeader = true;
                    }

                    continue;
                }
            }

            var target = ComputeTarget(linearInput[i], allowLinearBlend: _hasState[i], in p, out var targetIsLinear);
            var settleTarget = StepChannel(i, target, targetIsLinear, settings, in p, out var snapped, out var blendArrived);

            var s = _state[i];
            var sticky = p.SmoothingEnabled && !snapped && !blendArrived;
            var quantized = QuantizeChannel(i, s, sticky: sticky, ditherOffset: 0f);
            output[i] = useDither
                ? QuantizeChannelStateless(s, GoldenDitherOffset(i), sticky ? _lastPeak[i] : (byte?)null)
                : quantized;

            if (!snapped && allSettled && !IsChannelSettled(i, settleTarget, quantized, p.Blend, blendArrived))
            {
                allSettled = false;
            }
        }

        if (hasForwardLeader)
        {
            for (var i = 0; i < linearInput.Length; i++)
            {
                var leader = groupLeaders[i];
                if (leader > i && (uint)leader < (uint)linearInput.Length && groupLeaders[leader] == leader)
                {
                    CopyChannelState(leader, i);
                    output[i] = output[leader];
                }
            }
        }

        _isSettled = allSettled;
    }

    private void EnsureBuffers(int count)
    {
        if (_state.Length != count)
        {
            _state = new Vector3[count];
            _dxState = new Vector3[count];
            _respLab = new Vector3[count];
            _hasState = new bool[count];
            _hasRespLab = new bool[count];
            _lastPeak = new byte[count];
            _hasLastPeak = new bool[count];
            _blend = new BlendState[count];
            _committed = new Vector3[count];
            _committedLinear = new Vector3[count];
            _committedLab = new Vector3[count];
            _committedIsLinear = new bool[count];
            _hasLab = new bool[count];
            _blendMoving = new bool[count];
            _isSettled = false;
            _stateUniform = true;
        }
    }

    private void BroadcastUniformState()
    {
        if (_hasState.Length > 1)
        {
            var hasState0 = _hasState[0];
            Array.Fill(_hasState, hasState0);
            Array.Fill(_hasLastPeak, _hasLastPeak[0]);
            Array.Fill(_lastPeak, _lastPeak[0]);
            if (hasState0)
            {
                Array.Fill(_state, _state[0]);
                Array.Fill(_dxState, _dxState[0]);
                Array.Fill(_hasRespLab, _hasRespLab[0]);
                if (_hasRespLab[0])
                {
                    Array.Fill(_respLab, _respLab[0]);
                }

                var hasLab0 = _hasLab[0];
                Array.Fill(_hasLab, hasLab0);
                if (hasLab0)
                {
                    Array.Fill(_blend, _blend[0]);
                    Array.Fill(_committed, _committed[0]);
                    Array.Fill(_committedLinear, _committedLinear[0]);
                    Array.Fill(_committedLab, _committedLab[0]);
                    Array.Fill(_committedIsLinear, _committedIsLinear[0]);
                    Array.Fill(_blendMoving, _blendMoving[0]);
                }
                else
                {
                    Array.Clear(_committedIsLinear);
                    Array.Clear(_blendMoving);
                }
            }
            else
            {
                Array.Clear(_hasRespLab);
                Array.Clear(_hasLab);
                Array.Clear(_committedIsLinear);
                Array.Clear(_blendMoving);
            }
        }

        _stateUniform = false;
    }

    private void CopyChannelState(int source, int dest)
    {
        _state[dest] = _state[source];
        _dxState[dest] = _dxState[source];
        _hasState[dest] = _hasState[source];
        _hasRespLab[dest] = _hasRespLab[source];
        if (_hasRespLab[source])
        {
            _respLab[dest] = _respLab[source];
        }

        _lastPeak[dest] = _lastPeak[source];
        _hasLastPeak[dest] = _hasLastPeak[source];
        _hasLab[dest] = _hasLab[source];
        _blendMoving[dest] = _blendMoving[source];
        if (_hasLab[source])
        {
            _blend[dest] = _blend[source];
            _committed[dest] = _committed[source];
            _committedLinear[dest] = _committedLinear[source];
            _committedLab[dest] = _committedLab[source];
            _committedIsLinear[dest] = _committedIsLinear[source];
        }
        else
        {
            _committedIsLinear[dest] = false;
        }
    }

    private bool ChannelStateMatchesZero(int i, bool blend)
    {
        const float tolSq = 1e-10f;
        if (Vector3.DistanceSquared(_state[i], _state[0]) > tolSq ||
            Vector3.DistanceSquared(_dxState[i], _dxState[0]) > tolSq ||
            _hasLastPeak[i] != _hasLastPeak[0] ||
            (_hasLastPeak[0] && _lastPeak[i] != _lastPeak[0]))
        {
            return false;
        }

        if (blend)
        {
            if (_hasLab[i] != _hasLab[0] || _blendMoving[i] != _blendMoving[0])
            {
                return false;
            }

            if (_hasLab[0])
            {
                ref readonly var bi = ref _blend[i];
                ref readonly var b0 = ref _blend[0];
                var dL = bi.L - b0.L;
                var dLc = bi.Lc - b0.Lc;
                var dA = bi.A - b0.A;
                var dB = bi.B - b0.B;
                var dC = bi.C - b0.C;
                var dvL = bi.VL - b0.VL;
                var dvLc = bi.VLc - b0.VLc;
                var dvA = bi.VA - b0.VA;
                var dvB = bi.VB - b0.VB;
                var dvC = bi.VC - b0.VC;
                if ((dL * dL) + (dLc * dLc) + (dA * dA) + (dB * dB) + (dC * dC) > tolSq ||
                    (dvL * dvL) + (dvLc * dvLc) + (dvA * dvA) + (dvB * dvB) + (dvC * dvC) > tolSq ||
                    Vector3.DistanceSquared(_committedLab[i], _committedLab[0]) > tolSq)
                {
                    return false;
                }

                if (_committedIsLinear[i] && _committedIsLinear[0])
                {
                    if (Vector3.DistanceSquared(_committedLinear[i], _committedLinear[0]) > tolSq)
                    {
                        return false;
                    }
                }
                else if (Vector3.DistanceSquared(GetCommittedSrgb(i), GetCommittedSrgb(0)) > tolSq)
                {
                    return false;
                }
            }
        }
        else
        {
            if (_hasRespLab[i] != _hasRespLab[0])
            {
                return false;
            }

            if (_hasRespLab[0] && Vector3.DistanceSquared(_respLab[i], _respLab[0]) > tolSq)
            {
                return false;
            }
        }

        return true;
    }

    private FrameParams PrepareFrame(ColorSettings settings, DeviceColorAdjust adjust, double dtSeconds, in SceneMetrics scene)
    {
        var globalGamma = double.IsFinite(settings.Gamma) ? Math.Clamp(settings.Gamma, 0.2, 5.0) : 1.0;
        var deviceGamma = float.IsFinite(adjust.Gamma) && adjust.Gamma > 0f ? Math.Clamp(adjust.Gamma, 0.5f, 3.0f) : 1.0f;
        var effectiveGamma = (float)Math.Clamp(globalGamma * deviceGamma, 0.2, 6.0);
        var hasGamma = MathF.Abs(effectiveGamma - 1f) > 0.001f;

        var saturation = (float)(double.IsFinite(settings.Saturation) ? Math.Clamp(settings.Saturation, 0.0, 4.0) : 1.0);
        var rawBrightness = settings.Brightness * adjust.Brightness;
        var brightness = (float)(double.IsFinite(rawBrightness) ? Math.Clamp(rawBrightness, 0.0, 1.0) : 1.0);
        var minBrightness = float.IsFinite(settings.MinBrightness) ? Math.Clamp(settings.MinBrightness, 0f, 0.25f) : 0f;
        var effectiveFloor = brightness > 0f ? MathF.Min(minBrightness, brightness) : 0f;
        var effectiveRelativeBrightness = CombineRelativeBrightness(settings.RelativeBrightness, adjust.RelativeBrightness);

        var sceneAdaptation = float.IsFinite(settings.SceneAdaptation) ? Math.Clamp(settings.SceneAdaptation, 0f, 1f) : 0f;
        var vibrance = float.IsFinite(settings.Vibrance) ? Math.Clamp(settings.Vibrance, 0f, 1f) : 0f;
        var sceneCutBoost = float.IsFinite(settings.SceneCutBoost) ? Math.Clamp(settings.SceneCutBoost, 0f, 1f) : 0f;

        var darkLiftStrength = 0f;
        var sceneChromaFactor = 0f;
        var rbExponent = RelativeBrightnessVividExponent;
        if (scene.HasFrameMetrics && sceneAdaptation > 0f)
        {
            var darkFactor = (1f - SmoothStep(0.28f, 0.52f, scene.MeanL)) *
                             (1f - SmoothStep(0.70f, 0.92f, scene.P90L));
            darkLiftStrength = 0.35f * sceneAdaptation * darkFactor;
            sceneChromaFactor = 0.25f * sceneAdaptation * darkFactor * (1f - SmoothStep(0.08f, 0.16f, scene.MeanC));

            // On bright desktops, soften RelativeBrightness dark-corner boost toward 0.65 exponent.
            var brightDesktopAtten = sceneAdaptation * SmoothStep(0.50f, 0.85f, scene.MeanL);
            rbExponent = RelativeBrightnessVividExponent + (0.21f * brightDesktopAtten);
        }

        var chromaBoostStrength = (0.60f * vibrance) + sceneChromaFactor;

        var kelvin = adjust.ColorTemperatureK > 0
            ? Math.Clamp(adjust.ColorTemperatureK, ColorTemperature.MinKelvin, ColorTemperature.MaxKelvin)
            : ColorTemperature.NeutralKelvin;
        var kelvinGains = ColorTemperature.ToRgbGains(kelvin);

        var wbSrgb = new Vector3(
            kelvinGains.X * SanitizeGain(adjust.RedGain),
            kelvinGains.Y * SanitizeGain(adjust.GreenGain),
            kelvinGains.Z * SanitizeGain(adjust.BlueGain));

        var wbLinear = new Vector3(
            Srgb.ToLinearUnit(wbSrgb.X),
            Srgb.ToLinearUnit(wbSrgb.Y),
            Srgb.ToLinearUnit(wbSrgb.Z));
        var hasWhiteBalance = wbLinear != Vector3.One;

        var wbClamped = Vector3.Clamp(wbSrgb, Vector3.Zero, Vector3.One);
        var floorTint = wbClamped * effectiveFloor;

        // Per-channel maximum reachable output scale, used to normalize fast-change detection at low brightness.
        var scaleX = MathF.Min(brightness * wbClamped.X, 1f);
        var scaleY = MathF.Min(brightness * wbClamped.Y, 1f);
        var scaleZ = MathF.Min(brightness * wbClamped.Z, 1f);

        var tau = double.IsFinite(settings.SmoothingMs) ? settings.SmoothingMs / 1000.0 : 0.0;
        var smoothingEnabled = tau > 0 && dtSeconds > 0 && double.IsFinite(dtSeconds);
        var dt = (float)(double.IsFinite(dtSeconds) ? Math.Max(0.0, dtSeconds) : 0.0);
        var emaAlpha = smoothingEnabled ? (float)(1.0 - Math.Exp(-dtSeconds / tau)) : 1f;
        var minCutoffHz = smoothingEnabled ? OneEuroFilter.MinCutoffFromTau((float)tau) : float.PositiveInfinity;
        var velocityScale = brightness > 1e-4f ? 1f / brightness : 1f;
        var okLabVelocityScale = velocityScale;
        var fastThreshold = Math.Clamp(settings.FastChangeThreshold, 1, 256) / 255f;
        var blend = settings.Transition == TransitionStyle.Blend;
        var baseBlendOmega = smoothingEnabled ? CriticallyDampedBlend.OmegaFromTau((float)tau) : float.PositiveInfinity;

        var isCut = scene.HasFrameMetrics && scene.IsCut;
        if (isCut)
        {
            _timeSinceCut = 0f;
            _cutStrength = Math.Clamp(scene.CutScore, 0f, 1f);
        }
        else if (dt > 0f)
        {
            _timeSinceCut = MathF.Min(10f, _timeSinceCut + dt);
        }

        var cutMultiplier = blend && sceneCutBoost > 0f && _cutStrength > 0f && _timeSinceCut < 2.5f
            ? 1f + (1.5f * sceneCutBoost * _cutStrength * MathF.Exp(-_timeSinceCut / 0.25f))
            : 1f;
        var blendOmega = float.IsFinite(baseBlendOmega) ? baseBlendOmega * cutMultiplier : baseBlendOmega;

        var blendLeak = blend && smoothingEnabled && dt > 0f ? 1f - MathF.Exp(-dt * 4f) : 0f;
        var deadband = float.IsFinite(settings.BlendDeadband) ? Math.Clamp(settings.BlendDeadband, 0f, ColorSettings.MaxBlendDeadband) : 0f;
        if (blend != _wasBlend)
        {
            // The two styles keep different velocity state: start the new one from rest where the light is now.
            Array.Clear(_dxState);
            Array.Clear(_hasRespLab);
            Array.Clear(_committedIsLinear);
            Array.Clear(_hasLab);
            Array.Clear(_blendMoving);
            _wasBlend = blend;
        }

        // Precompute linear knee bounds so segments below black or above the knee skip Srgb.FromLinearUnit.
        var blackThreshold = settings.BlackThreshold;
        var blackLowLin = 0f;
        var blackHighLin = 0f;
        if (blackThreshold > 0)
        {
            var kneeWidth = Math.Max(blackThreshold, 12);
            blackLowLin = (float)Srgb.ToLinearUnit(Math.Max(0.0, (blackThreshold - 1e-5) / 255.0));
            blackHighLin = (float)Srgb.ToLinearUnit(Math.Max(0.0, (blackThreshold + kneeWidth + 1e-5) / 255.0));
        }

        // When Blend runs at full brightness and the pipeline naturally ends in linear space (neutral tone or post-tone WB),
        // pass linear RGB straight into OkLab.FromLinear instead of encoding to sRGB and decoding back.
        var canUseLinearBlend = blend && smoothingEnabled && brightness == 1f && ((!hasGamma && effectiveRelativeBrightness <= 0f) || hasWhiteBalance);
        var floorLinThreshold = effectiveFloor > 0f ? (float)Srgb.ToLinearUnit(effectiveFloor) + 1e-6f : 0f;

        var allowSegmentSnap = !scene.HasFrameMetrics || scene.Moved > 0.25f;
        var eyeComfortDamping = settings.EyeComfortDamping;
        var hasBlendDecay = blend && dt > 0f && float.IsFinite(blendOmega) && blendOmega > 0f;
        var blendDecayLUp = hasBlendDecay ? MathF.Exp(-(eyeComfortDamping ? 0.72f * blendOmega : blendOmega) * dt) : 0f;
        var blendDecayLDown = hasBlendDecay ? MathF.Exp(-(eyeComfortDamping ? 0.80f * blendOmega : blendOmega) * dt) : 0f;
        var blendDecayAb = hasBlendDecay ? MathF.Exp(-(eyeComfortDamping ? 1.25f * blendOmega : blendOmega) * dt) : 0f;

        return new FrameParams(
            effectiveGamma,
            hasGamma,
            saturation,
            darkLiftStrength,
            chromaBoostStrength,
            rbExponent,
            brightness,
            effectiveFloor,
            effectiveRelativeBrightness,
            wbLinear,
            hasWhiteBalance,
            floorTint,
            scaleX,
            scaleY,
            scaleZ,
            smoothingEnabled,
            emaAlpha,
            minCutoffHz,
            okLabVelocityScale,
            fastThreshold,
            blend,
            blendOmega,
            blendLeak,
            deadband,
            dt,
            blackThreshold,
            blackLowLin,
            blackHighLin,
            canUseLinearBlend,
            floorLinThreshold,
            isCut,
            allowSegmentSnap,
            sceneCutBoost > 0f,
            eyeComfortDamping,
            blendDecayLUp,
            blendDecayLDown,
            blendDecayAb);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static Vector3 ComputeTarget(Vector3 linearColor, bool allowLinearBlend, in FrameParams p, out bool targetIsLinear)
    {
        var lin = Vector3.Clamp(linearColor, Vector3.Zero, Vector3.One);
        double blackScale;
        if (p.BlackThreshold <= 0)
        {
            blackScale = 1.0;
        }
        else
        {
            var maxLin = MathF.Max(lin.X, MathF.Max(lin.Y, lin.Z));
            if (maxLin < p.BlackLowLin)
            {
                blackScale = 0.0;
            }
            else if (maxLin >= p.BlackHighLin)
            {
                blackScale = 1.0;
            }
            else
            {
                var maxSrgb255 = Srgb.FromLinearUnit(maxLin) * 255.0;
                blackScale = SoftKneeBlackScale(maxSrgb255, p.BlackThreshold);
            }
        }

        if (allowLinearBlend && p.CanUseLinearBlend)
        {
            var correctedLin = blackScale > 0.0
                ? CorrectLinearToLinear(
                    lin,
                    blackScale,
                    p.Saturation,
                    p.DarkLiftStrength,
                    p.ChromaBoostStrength,
                    p.EffectiveGamma,
                    p.HasGamma,
                    p.WbLinear,
                    p.HasWhiteBalance,
                    p.EffectiveRelativeBrightness,
                    p.RelativeBrightnessExponent)
                : Vector3.Zero;

            if (p.EffectiveFloor > 0f && MathF.Max(correctedLin.X, MathF.Max(correctedLin.Y, correctedLin.Z)) < p.FloorLinThreshold)
            {
                var floored = ApplyMinimumFloor(FromLinearUnit3(correctedLin), p.EffectiveFloor, p.FloorTint);
                targetIsLinear = false;
                return Vector3.Clamp(floored, Vector3.Zero, Vector3.One);
            }

            targetIsLinear = true;
            return correctedLin;
        }

        var corrected = blackScale > 0.0
            ? CorrectLinearCore(
                lin,
                blackScale,
                p.Saturation,
                p.DarkLiftStrength,
                p.ChromaBoostStrength,
                p.EffectiveGamma,
                p.WbLinear,
                p.EffectiveRelativeBrightness,
                p.RelativeBrightnessExponent)
            : Vector3.Zero;
        var target = corrected * p.Brightness;

        if (p.EffectiveFloor > 0f)
        {
            target = ApplyMinimumFloor(target, p.EffectiveFloor, p.FloorTint);
        }

        targetIsLinear = false;
        return Vector3.Clamp(target, Vector3.Zero, Vector3.One);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Vector3 StepChannel(int i, Vector3 target, bool targetIsLinear, ColorSettings settings, in FrameParams p, out bool snapped, out bool blendArrived)
    {
        snapped = false;
        blendArrived = false;
        var settleTarget = target;
        if (!_hasState[i] || !p.SmoothingEnabled)
        {
            var srgbTarget = targetIsLinear ? FromLinearUnit3(target) : target;
            _state[i] = srgbTarget;
            _dxState[i] = Vector3.Zero;
            _hasState[i] = true;
            _hasRespLab[i] = false;
            _committedIsLinear[i] = false;
            _hasLab[i] = false;
            _blendMoving[i] = false;
            snapped = true;
            return srgbTarget;
        }

        if (p.Blend)
        {
            return BlendStep(i, target, targetIsLinear, in p, out blendArrived);
        }

        var delta = target - _state[i];
        var normDeltaX = p.ScaleX > 1e-4f ? MathF.Abs(delta.X) / p.ScaleX : 0f;
        var normDeltaY = p.ScaleY > 1e-4f ? MathF.Abs(delta.Y) / p.ScaleY : 0f;
        var normDeltaZ = p.ScaleZ > 1e-4f ? MathF.Abs(delta.Z) / p.ScaleZ : 0f;
        var maxNormDelta = MathF.Max(normDeltaX, MathF.Max(normDeltaY, normDeltaZ));

        if (p.IsCut || (p.AllowSegmentSnap && maxNormDelta >= p.FastThreshold))
        {
            _state[i] = target;
            _dxState[i] = Vector3.Zero;
            _hasRespLab[i] = false;
            snapped = true;
        }
        else if (settings.AdaptiveSmoothing)
        {
            if (!_hasRespLab[i])
            {
                _respLab[i] = OkLab.FromSrgb(_state[i]);
                _dxState[i] = Vector3.Zero;
                _hasRespLab[i] = true;
            }

            var targetLab = OkLab.FromSrgb(target);
            var targetIsNeutral = MathF.Abs(target.X - target.Y) < 1e-6f && MathF.Abs(target.Y - target.Z) < 1e-6f;
            if (targetIsNeutral)
            {
                targetLab = new Vector3(targetLab.X, 0f, 0f);
            }

            OneEuroFilter.StepOkLab(
                ref _respLab[i],
                ref _dxState[i],
                targetLab,
                p.Dt,
                p.MinCutoffHz,
                beta: OneEuroFilter.DefaultOkLabBeta * p.OkLabVelocityScale);

            if (OkLab.Distance(_respLab[i], targetLab) < 2e-4f && _dxState[i].LengthSquared() < 1e-6f)
            {
                _respLab[i] = targetLab;
                _dxState[i] = Vector3.Zero;
                _state[i] = target;
            }
            else if (MathF.Abs(_respLab[i].Y) < 1e-6f && MathF.Abs(_respLab[i].Z) < 1e-6f)
            {
                var l = Math.Clamp(_respLab[i].X, 0f, 1f);
                var greySrgb = Srgb.FromLinearUnit(l * l * l);
                _state[i] = new Vector3(greySrgb, greySrgb, greySrgb);
            }
            else
            {
                _state[i] = OkLab.ToSrgb(_respLab[i]);
            }
        }
        else
        {
            _state[i] += delta * p.EmaAlpha;
            _dxState[i] = Vector3.Zero;
            _hasRespLab[i] = false;
        }

        return settleTarget;
    }

    private bool IsChannelSettled(int i, Vector3 settleTarget, Rgb quantized, bool blend, bool blendArrived)
    {
        if (blend)
        {
            if (blendArrived)
            {
                return true;
            }

            ref readonly var b = ref _blend[i];
            var velSq = (b.VL * b.VL) + (b.VLc * b.VLc) + (b.VA * b.VA) + (b.VB * b.VB) + (b.VC * b.VC);
            if (velSq >= 1e-8f)
            {
                return false;
            }

            settleTarget = GetCommittedSrgb(i);
            var s = _state[i];
            var rem = settleTarget - s;
            var converged = (rem.X * rem.X) < 1e-8f &&
                            (rem.Y * rem.Y) < 1e-8f &&
                            (rem.Z * rem.Z) < 1e-8f;
            return converged && quantized == QuantizeExact(settleTarget);
        }
        else
        {
            var s = _state[i];
            var rem = settleTarget - s;
            var dx = _dxState[i];
            var converged = (rem.X * rem.X) + (dx.X * dx.X) < 1e-8f &&
                            (rem.Y * rem.Y) + (dx.Y * dx.Y) < 1e-8f &&
                            (rem.Z * rem.Z) + (dx.Z * dx.Z) < 1e-8f;
            return converged && quantized == QuantizeExact(settleTarget);
        }
    }

    private readonly record struct FrameParams(
        float EffectiveGamma,
        bool HasGamma,
        float Saturation,
        float DarkLiftStrength,
        float ChromaBoostStrength,
        float RelativeBrightnessExponent,
        float Brightness,
        float EffectiveFloor,
        float EffectiveRelativeBrightness,
        Vector3 WbLinear,
        bool HasWhiteBalance,
        Vector3 FloorTint,
        float ScaleX,
        float ScaleY,
        float ScaleZ,
        bool SmoothingEnabled,
        float EmaAlpha,
        float MinCutoffHz,
        float OkLabVelocityScale,
        float FastThreshold,
        bool Blend,
        float BlendOmega,
        float BlendLeak,
        float Deadband,
        float Dt,
        int BlackThreshold,
        float BlackLowLin,
        float BlackHighLin,
        bool CanUseLinearBlend,
        float FloorLinThreshold,
        bool IsCut,
        bool AllowSegmentSnap,
        bool HasSceneCutBoost,
        bool EyeComfortDamping,
        float BlendDecayLUp,
        float BlendDecayLDown,
        float BlendDecayAb);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float GoldenDitherOffset(int segmentIndex)
    {
        var raw = (segmentIndex + 0.5f) * GoldenRatioConjugate;
        return (raw - (int)raw) - 0.5f;
    }

    /// <summary>
    /// Peak-first proportional quantization with dim-region sticky hysteresis (keeps all 3 channels stepping in lockstep
    /// on dim colours so hue does not wobble at RGB codes 1..20, while fading hysteresis out cleanly above code 16..48
    /// so bright targets settle to exact 8-bit values).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Rgb QuantizeChannel(int i, Vector3 srgb, bool sticky, float ditherOffset)
    {
        var r = Math.Clamp(srgb.X, 0f, 1f);
        var g = Math.Clamp(srgb.Y, 0f, 1f);
        var b = Math.Clamp(srgb.Z, 0f, 1f);
        var vNorm = MathF.Max(r, MathF.Max(g, b));
        if (vNorm <= 0f)
        {
            _lastPeak[i] = 0;
            _hasLastPeak[i] = true;
            return Rgb.Black;
        }

        var v255 = vNorm * 255f;
        var heldBySticky = false;
        byte vq;
        if (sticky && _hasLastPeak[i] && v255 < 48f)
        {
            var stickyBand = StickyQuantizeThreshold * (1f - SmoothStep(16f, 48f, v255));
            if (MathF.Abs(v255 - _lastPeak[i]) <= stickyBand)
            {
                vq = _lastPeak[i];
                heldBySticky = true;
            }
            else
            {
                vq = (byte)Math.Clamp((int)MathF.Round(v255), 0, 255);
                _lastPeak[i] = vq;
            }
        }
        else
        {
            if (ditherOffset != 0f)
            {
                var ditherFade = 1f - SmoothStep(20f, 48f, v255);
                v255 += ditherOffset * ditherFade;
            }

            vq = (byte)Math.Clamp((int)MathF.Round(v255), 0, 255);
            _lastPeak[i] = vq;
            _hasLastPeak[i] = true;
        }

        if (vq == 0)
        {
            return Rgb.Black;
        }

        // Use peak-first proportional scaling whenever sticky/dithered or in dim smoothing regime (< code 20);
        // otherwise round each channel directly to its exact nearest sRGB byte.
        if (heldBySticky || ditherOffset != 0f || (sticky && v255 < 20f))
        {
            var scale = vq / vNorm;
            return new Rgb(
                (byte)Math.Clamp((int)MathF.Round(r * scale), 0, 255),
                (byte)Math.Clamp((int)MathF.Round(g * scale), 0, 255),
                (byte)Math.Clamp((int)MathF.Round(b * scale), 0, 255));
        }

        return Rgb.FromUnit(r, g, b);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Rgb QuantizeChannelStateless(Vector3 srgb, float ditherOffset, byte? stickyPeak)
    {
        var r = Math.Clamp(srgb.X, 0f, 1f);
        var g = Math.Clamp(srgb.Y, 0f, 1f);
        var b = Math.Clamp(srgb.Z, 0f, 1f);
        var vNorm = MathF.Max(r, MathF.Max(g, b));
        if (vNorm <= 0f)
        {
            return Rgb.Black;
        }

        var v255 = vNorm * 255f;
        var ditherFade = 1f - SmoothStep(20f, 48f, v255);
        var appliedDither = ditherOffset * ditherFade;
        var dithered = v255 + appliedDither;

        byte vq;
        var heldBySticky = false;
        if (stickyPeak is byte prev && v255 < 48f)
        {
            var stickyBand = StickyQuantizeThreshold * (1f - SmoothStep(16f, 48f, v255));
            if (MathF.Abs(dithered - prev) <= stickyBand)
            {
                vq = prev;
                heldBySticky = true;
            }
            else
            {
                vq = (byte)Math.Clamp((int)MathF.Round(dithered), 0, 255);
            }
        }
        else
        {
            vq = (byte)Math.Clamp((int)MathF.Round(dithered), 0, 255);
        }

        if (vq == 0)
        {
            return Rgb.Black;
        }

        if (heldBySticky || MathF.Abs(appliedDither) > 1e-4f || (stickyPeak.HasValue && v255 < 20f))
        {
            var scale = vq / vNorm;
            return new Rgb(
                (byte)Math.Clamp((int)MathF.Round(r * scale), 0, 255),
                (byte)Math.Clamp((int)MathF.Round(g * scale), 0, 255),
                (byte)Math.Clamp((int)MathF.Round(b * scale), 0, 255));
        }

        return Rgb.FromUnit(r, g, b);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Rgb QuantizeExact(Vector3 srgb) => Rgb.FromUnit(srgb.X, srgb.Y, srgb.Z);

    /// <summary>
    /// One Smooth blend step for segment <paramref name="i"/> using decoupled-ratio OKLab springs:
    /// lightness L runs on the lightness clock while (Lc, a, b, C) run together on the chroma clock.
    /// Fades to/from black and partial dims stay strictly on the exact hue ray regardless of EyeComfortDamping,
    /// while cross-hue glides repair chroma cancellation via rho = |ab| / C without angular discontinuities.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Vector3 BlendStep(
        int i,
        Vector3 target,
        bool targetIsLinear,
        in FrameParams p,
        out bool arrived)
    {
        var deadband = p.Deadband;
        var dt = p.Dt;
        var blendLeak = p.BlendLeak;
        var omega = p.BlendOmega;
        var eyeComfortDamping = p.EyeComfortDamping;
        var cutTriggered = p.IsCut && p.HasSceneCutBoost;

        var targetLab = targetIsLinear ? OkLab.FromLinear(target) : OkLab.FromSrgb(target);
        if (!_hasLab[i])
        {
            var curLab = OkLab.FromSrgb(_state[i]);
            var curC = MathF.Sqrt((curLab.Y * curLab.Y) + (curLab.Z * curLab.Z));
            _blend[i] = new BlendState
            {
                L = curLab.X,
                Lc = curLab.X,
                A = curLab.Y,
                B = curLab.Z,
                C = curC,
            };
            _committed[i] = _state[i];
            _committedLab[i] = curLab;
            _committedIsLinear[i] = false;
            _dxState[i] = Vector3.Zero;
            _hasLab[i] = true;
            _blendMoving[i] = false;
        }

        var dist = OkLab.Distance(targetLab, _committedLab[i]);
        if (!_blendMoving[i])
        {
            var wakeThreshold = cutTriggered ? 0.25f * deadband : deadband;
            if (dist > wakeThreshold)
            {
                _blendMoving[i] = true;
                SetCommitted(i, target, targetIsLinear);
                _committedLab[i] = targetLab;
            }
        }
        else
        {
            var activeDeadband = 0.25f * deadband;
            if (dist > activeDeadband)
            {
                SetCommitted(i, target, targetIsLinear);
                _committedLab[i] = targetLab;
            }
            else if (dt > 0f)
            {
                // Soft leaky convergence while moving so slow pans finish on the exact screen colour.
                _committedLab[i] = Vector3.Lerp(_committedLab[i], targetLab, blendLeak);
                if (targetIsLinear && _committedIsLinear[i])
                {
                    _committedLinear[i] = Vector3.Lerp(_committedLinear[i], target, blendLeak);
                }
                else
                {
                    var committedSrgb = GetCommittedSrgb(i);
                    var targetSrgb = targetIsLinear ? FromLinearUnit3(target) : target;
                    _committed[i] = Vector3.Lerp(committedSrgb, targetSrgb, blendLeak);
                    _committedIsLinear[i] = false;
                }
            }
        }

        ref var s = ref _blend[i];
        var committedLab = _committedLab[i];
        var targetC = MathF.Sqrt((committedLab.Y * committedLab.Y) + (committedLab.Z * committedLab.Z));

        float omegaL;
        float decayL;
        float omegaAb;
        float decayAb;
        if (eyeComfortDamping && float.IsFinite(omega))
        {
            var deltaL = committedLab.X - s.L;
            if (deltaL > 0.35f)
            {
                // Gentle flash/slew softening on large upward luminance spikes.
                var flashFactor = Math.Clamp(1f - ((deltaL - 0.35f) * 0.35f), 0.85f, 1f);
                omegaL = 0.72f * omega * flashFactor;
                decayL = dt > 0f && omegaL > 0f ? MathF.Exp(-omegaL * dt) : 0f;
            }
            else if (deltaL >= 0f)
            {
                omegaL = 0.72f * omega;
                decayL = p.BlendDecayLUp;
            }
            else
            {
                omegaL = 0.80f * omega;
                decayL = p.BlendDecayLDown;
            }

            omegaAb = 1.25f * omega;
            decayAb = p.BlendDecayAb;
        }
        else
        {
            omegaL = omega;
            decayL = p.BlendDecayLUp;
            omegaAb = omega;
            decayAb = p.BlendDecayAb;
        }

        if (!(dt > 0f) || !float.IsFinite(omegaL) || omegaL <= 0f)
        {
            s.L = committedLab.X;
            s.VL = 0f;
        }
        else
        {
            SpringGuarded(ref s.L, ref s.VL, committedLab.X, omegaL, decayL, dt);
        }

        if (!(dt > 0f) || !float.IsFinite(omegaAb) || omegaAb <= 0f)
        {
            s.Lc = committedLab.X;
            s.A = committedLab.Y;
            s.B = committedLab.Z;
            s.C = targetC;
            s.VLc = s.VA = s.VB = s.VC = 0f;
        }
        else
        {
            SpringGuarded(ref s.Lc, ref s.VLc, committedLab.X, omegaAb, decayAb, dt);
            SpringGuarded(ref s.A, ref s.VA, committedLab.Y, omegaAb, decayAb, dt);
            SpringGuarded(ref s.B, ref s.VB, committedLab.Z, omegaAb, decayAb, dt);
            SpringGuarded(ref s.C, ref s.VC, targetC, omegaAb, decayAb, dt);
        }

        // Reconstruct OKLab output: ratio (A,B)/Lc stays constant on any fade to/from black,
        // while rho = |ab| / C repairs cross-hue desaturation cleanly without polar singularities.
        Vector3 outLab;
        var c = MathF.Sqrt((s.A * s.A) + (s.B * s.B));
        if (s.Lc < 1e-4f || c < 1e-6f)
        {
            outLab = new Vector3(s.L, 0f, 0f);
        }
        else
        {
            var rho = MathF.Min(1f, c / MathF.Max(s.C, c));
            var keep = SmoothStep(0.08f, 0.30f, rho);
            var gain = (1f + (keep * ((1f / rho) - 1f))) * (s.L / s.Lc);
            outLab = new Vector3(s.L, s.A * gain, s.B * gain);
        }

        var velSq = (s.VL * s.VL) + (s.VLc * s.VLc) + (s.VA * s.VA) + (s.VB * s.VB) + (s.VC * s.VC);
        if (OkLab.Distance(outLab, committedLab) < 2e-4f && MathF.Abs(s.Lc - committedLab.X) < 2e-4f && velSq < 1e-6f)
        {
            // Arrived: show exactly the committed colour, so rounding can't keep it flickering by one step.
            var committedSrgb = GetCommittedSrgb(i);
            s.L = committedLab.X;
            s.Lc = committedLab.X;
            s.A = committedLab.Y;
            s.B = committedLab.Z;
            s.C = targetC;
            s.VL = s.VLc = s.VA = s.VB = s.VC = 0f;
            _state[i] = committedSrgb;
            _blendMoving[i] = false;
            arrived = true;
            return committedSrgb;
        }
        else
        {
            _state[i] = OkLab.ToSrgb(outLab);
            arrived = false;
            return default;
        }
    }

    /// <summary>
    /// Exact critically damped spring step with overshoot velocity guard so a decaying natural frequency
    /// (such as <see cref="ColorSettings.SceneCutBoost"/>) can never carry the trajectory past its target.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SpringGuarded(ref float x, ref float v, float target, float w, float decay, float dt)
    {
        var e = x - target;
        if (MathF.Abs(e) > 1e-7f && (-v / e) > w)
        {
            v = -w * e;
        }

        var j = (v + (w * e)) * dt;
        x = target + ((e + j) * decay);
        v = (v - (w * j)) * decay;
    }

    private void SetCommitted(int i, Vector3 target, bool targetIsLinear)
    {
        if (targetIsLinear)
        {
            _committedLinear[i] = target;
            _committedIsLinear[i] = true;
        }
        else
        {
            _committed[i] = target;
            _committedIsLinear[i] = false;
        }
    }

    private Vector3 GetCommittedSrgb(int i)
    {
        if (_committedIsLinear[i])
        {
            _committed[i] = FromLinearUnit3(_committedLinear[i]);
            _committedIsLinear[i] = false;
        }

        return _committed[i];
    }

    /// <summary>
    /// In-place density-scaled, edge-preserving (bilateral) OKLab spatial smoothing along a contiguous run of segments,
    /// converted back to linear sRGB via constant-L, constant-hue gamut projection.
    /// </summary>
    public static void SpatialBlend(Span<Vector3> linearColors, int start, int count, float strength)
        => SpatialBlend(linearColors, start, count, strength, closedLoop: false);

    /// <summary>
    /// In-place density-scaled, edge-preserving (bilateral) OKLab spatial smoothing along a contiguous run of segments,
    /// optionally wrapping segment <c>0</c> with segment <c>count - 1</c> for closed four-sided TV perimeters.
    /// Allocation-free up to 256 segments.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void SpatialBlend(Span<Vector3> linearColors, int start, int count, float strength, bool closedLoop)
    {
        if (count < 2 || start < 0 || start + count > linearColors.Length)
        {
            return;
        }

        var s = float.IsFinite(strength) ? Math.Clamp(strength, 0f, 1f) : 0f;
        if (s <= 1e-5f)
        {
            return;
        }

        var w = 0.25f * s;
        var slice = linearColors.Slice(start, count);
        var labs = count <= 256 ? stackalloc Vector3[count] : new Vector3[count];
        var scratch = count <= 256 ? stackalloc Vector3[count] : new Vector3[count];

        for (var i = 0; i < count; i++)
        {
            labs[i] = OkLab.FromLinear(Vector3.Clamp(slice[i], Vector3.Zero, Vector3.One));
        }

        SpatialBlendLab(labs, scratch, w, closedLoop);

        for (var i = 0; i < count; i++)
        {
            slice[i] = OkLab.ToLinearGamut(labs[i]);
        }
    }

    /// <summary>
    /// In-place density-scaled, edge-preserving (bilateral) OKLab spatial smoothing along an ordered chain of segment
    /// indices (used for wrapped open chains around a centered TV perimeter stand gap).
    /// </summary>
    internal static void SpatialBlendWrapped(Span<Vector3> linearColors, ReadOnlySpan<int> indices, float strength)
    {
        var count = indices.Length;
        if (count < 2)
        {
            return;
        }

        var s = float.IsFinite(strength) ? Math.Clamp(strength, 0f, 1f) : 0f;
        if (s <= 1e-5f)
        {
            return;
        }

        var w = 0.25f * s;
        var labs = count <= 256 ? stackalloc Vector3[count] : new Vector3[count];
        var scratch = count <= 256 ? stackalloc Vector3[count] : new Vector3[count];

        for (var i = 0; i < count; i++)
        {
            var idx = indices[i];
            labs[i] = OkLab.FromLinear(Vector3.Clamp(linearColors[idx], Vector3.Zero, Vector3.One));
        }

        SpatialBlendLab(labs, scratch, w, closedLoop: false);

        for (var i = 0; i < count; i++)
        {
            linearColors[indices[i]] = OkLab.ToLinearGamut(labs[i]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void SpatialBlendLab(Span<Vector3> labs, Span<Vector3> src, float w, bool closedLoop)
    {
        var n = labs.Length;
        var scale = MathF.Max(1f, n / 15f);
        var need = 2f * w * scale * scale; // target spatial variance in segments^2

        for (var d = 1; need > 1e-4f && (2 * d) <= n; d *= 2)
        {
            var wd = MathF.Min(0.25f, need / (2f * d * d));
            need -= 2f * wd * d * d;
            labs.CopyTo(src);

            var pairs = closedLoop ? n : n - d;
            for (var i = 0; i < pairs; i++)
            {
                var j = i + d;
                if (j >= n)
                {
                    j -= n;
                }

                var delta = src[j] - src[i];
                var t = delta.LengthSquared() / SpatialEdgeScaleSq;
                var flow = delta * (wd / (1f + (t * t)));
                labs[i] += flow;
                labs[j] -= flow;
            }
        }
    }

    /// <summary>
    /// Combines global and per-device relative brightness boosts (each clamped to 0..1) via screen blend
    /// <c>1 - (1 - g) * (1 - d)</c> so either being 0 acts as an identity and both smoothly approach 1.
    /// </summary>
    public static float CombineRelativeBrightness(float global, float device)
    {
        var g = float.IsFinite(global) ? Math.Clamp(global, 0f, 1f) : 0f;
        var d = float.IsFinite(device) ? Math.Clamp(device, 0f, 1f) : 0f;
        return 1f - ((1f - g) * (1f - d));
    }

    /// <summary>
    /// Stateless linear-light colour correction pipeline: applies <paramref name="blackScale"/>,
    /// saturation (linear-light Rec.709 desaturation for &lt;= 1, cusp-aware OKLab chroma shaping for &gt; 1),
    /// output gamma and relative brightness boost, and finally hardware white balance.
    /// </summary>
    public static Vector3 CorrectLinear(
        Vector3 linearRgb,
        double blackScale,
        float saturation,
        float gamma,
        Vector3 whiteBalanceLinear,
        float relativeBrightness) =>
        CorrectLinearCore(
            linearRgb,
            blackScale,
            saturation,
            darkLiftStrength: 0f,
            chromaBoostStrength: 0f,
            gamma,
            whiteBalanceLinear,
            relativeBrightness,
            RelativeBrightnessVividExponent);

    private static Vector3 CorrectLinearCore(
        Vector3 linearRgb,
        double blackScale,
        float saturation,
        float darkLiftStrength,
        float chromaBoostStrength,
        float gamma,
        Vector3 whiteBalanceLinear,
        float relativeBrightness,
        float rbExponent)
    {
        if (blackScale <= 0.0)
        {
            return Vector3.Zero;
        }

        var rgb = ApplyBlackLiftAndSaturationLinear(linearRgb, blackScale, saturation, darkLiftStrength, chromaBoostStrength);
        var hasGamma = MathF.Abs(gamma - 1f) > 0.001f;
        var boost = float.IsFinite(relativeBrightness) ? Math.Clamp(relativeBrightness, 0f, 1f) : 0f;

        if (!hasGamma && boost <= 0f)
        {
            if (whiteBalanceLinear != Vector3.One)
            {
                rgb = Vector3.Clamp(rgb * whiteBalanceLinear, Vector3.Zero, Vector3.One);
            }

            return FromLinearUnit3(rgb);
        }

        var c = ApplyToneSrgb(rgb, gamma, hasGamma, boost, rbExponent);

        // Apply hardware white balance (Kelvin temperature * per-device RGB gains) after tone shaping
        // so changing Gamma never alters the calibrated white point.
        if (whiteBalanceLinear != Vector3.One)
        {
            var lin = Vector3.Clamp(ToLinearUnit3(c) * whiteBalanceLinear, Vector3.Zero, Vector3.One);
            c = FromLinearUnit3(lin);
        }

        return c;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static Vector3 CorrectLinearToLinear(
        Vector3 linearRgb,
        double blackScale,
        float saturation,
        float darkLiftStrength,
        float chromaBoostStrength,
        float gamma,
        bool hasGamma,
        Vector3 whiteBalanceLinear,
        bool hasWhiteBalance,
        float boost,
        float rbExponent)
    {
        if (blackScale <= 0.0)
        {
            return Vector3.Zero;
        }

        var rgb = ApplyBlackLiftAndSaturationLinear(linearRgb, blackScale, saturation, darkLiftStrength, chromaBoostStrength);

        if (hasGamma || boost > 0f)
        {
            var c = ApplyToneSrgb(rgb, gamma, hasGamma, boost, rbExponent);
            rgb = ToLinearUnit3(c);
        }

        if (hasWhiteBalance)
        {
            rgb = Vector3.Clamp(rgb * whiteBalanceLinear, Vector3.Zero, Vector3.One);
        }

        return rgb;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static Vector3 ApplyBlackLiftAndSaturationLinear(
        Vector3 linearRgb,
        double blackScale,
        float saturation,
        float darkLiftStrength,
        float chromaBoostStrength)
    {
        var rgb = Vector3.Clamp(linearRgb, Vector3.Zero, Vector3.One) * (float)blackScale;

        // Scene-adaptive dark-scene shadow lift (bounded <= 1.35x lightness, zero noise below code 1).
        if (darkLiftStrength > 1e-5f)
        {
            var v = MathF.Max(rgb.X, MathF.Max(rgb.Y, rgb.Z));
            if (v > 1e-6f)
            {
                var l = OkLab.FastCbrt(v);
                var g = 1f + (darkLiftStrength * SmoothStep(0.06f, 0.22f, l) * (1f - SmoothStep(0.35f, 0.75f, l)));
                var g3 = g * g * g;
                rgb *= g3;
                var peak = MathF.Max(rgb.X, MathF.Max(rgb.Y, rgb.Z));
                if (peak > 1f)
                {
                    rgb /= peak;
                }
            }
        }

        if (saturation < 1f - 1e-5f)
        {
            // Desaturation around Rec.709 luminance in linear light; preserves perceived brightness and greys.
            var luma = (0.2126f * rgb.X) + (0.7152f * rgb.Y) + (0.0722f * rgb.Z);
            rgb = Vector3.Clamp(
                new Vector3(
                    luma + ((rgb.X - luma) * saturation),
                    luma + ((rgb.Y - luma) * saturation),
                    luma + ((rgb.Z - luma) * saturation)),
                Vector3.Zero,
                Vector3.One);
        }

        if (saturation > 1f + 1e-5f || (chromaBoostStrength > 1e-5f && saturation > 1e-5f))
        {
            // Neutral guard: skip OKLab round trip completely for greys so rounding never introduces a 1-LSB tint.
            var maxCh = MathF.Max(rgb.X, MathF.Max(rgb.Y, rgb.Z));
            var minCh = MathF.Min(rgb.X, MathF.Min(rgb.Y, rgb.Z));
            if (maxCh - minCh > 1e-6f)
            {
                var lab = OkLab.FromLinear(rgb);
                var c = MathF.Sqrt((lab.Y * lab.Y) + (lab.Z * lab.Z));
                if (c > 1e-4f)
                {
                    var vibranceMult = chromaBoostStrength > 1e-5f
                        ? 1f + (SmoothStep(0.015f, 0.05f, c) * chromaBoostStrength)
                        : 1f;
                    var q = MathF.Max(1f, saturation) * vibranceMult;
                    if (q > 1f + 1e-5f)
                    {
                        var cMax = OkLab.FindMaxChroma(lab.X, lab.Y / c, lab.Z / c);
                        if (cMax > 1e-5f)
                        {
                            // Cusp-aware rational chroma shaping: slope = q for dull/pastel colours, asymptote = 1 at boundary.
                            var r = MathF.Min(1f, c / cMax);
                            var rOut = (q * r) / (1f + ((q - 1f) * r));
                            var scale = (rOut * cMax) / c;
                            rgb = OkLab.ToLinearGamut(new Vector3(lab.X, lab.Y * scale, lab.Z * scale));
                        }
                    }
                }
            }
        }

        return rgb;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static Vector3 ApplyToneSrgb(Vector3 linearRgb, float gamma, bool hasGamma, float boost, float rbExponent)
    {
        // Encode back to sRGB unit space for tone shaping (gamma + relative brightness) before hardware white balance.
        var c = FromLinearUnit3(linearRgb);
        var srgbPre = boost > 0f ? MathF.Max(c.X, MathF.Max(c.Y, c.Z)) : 0f;

        if (hasGamma)
        {
            c = new Vector3(MathF.Pow(c.X, gamma), MathF.Pow(c.Y, gamma), MathF.Pow(c.Z, gamma));
        }

        if (boost > 0f && srgbPre > 1e-6f)
        {
            var curMax = MathF.Max(c.X, MathF.Max(c.Y, c.Z));
            if (curMax > 1e-6f)
            {
                // Smooth Hermite rolloff near black keeps fades and compression noise from popping,
                // while scaling RGB uniformly preserves exact hue and saturation.
                var t = Math.Clamp(srgbPre / RelativeBrightnessKnee, 0f, 1f);
                var rolloff = t * t * (3f - (2f * t));
                var vVivid = FastPowUnit(srgbPre, rbExponent);
                var vTarget = curMax + (boost * rolloff * (MathF.Max(vVivid, curMax) - curMax));
                var gain = vTarget / curMax;
                if (curMax * gain > 1f)
                {
                    gain = 1f / curMax;
                }

                c = Vector3.Clamp(c * gain, Vector3.Zero, Vector3.One);
            }
        }

        return c;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float SmoothStep(float e0, float e1, float x)
    {
        var t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f);
        return t * t * (3f - (2f * t));
    }

    /// <summary>Fast inline x^p for x in (0, 1] and p &gt; 0 (max error &lt; 8e-5, ~0.02 LSB, zero libm calls).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float FastPowUnit(float x, float p)
    {
        if (x >= 1f)
        {
            return 1f;
        }

        if (x <= 1e-12f)
        {
            return 0f;
        }

        var bits = BitConverter.SingleToUInt32Bits(x);
        var e = (int)((bits >> 23) & 0xFFu) - 127;
        var m = BitConverter.UInt32BitsToSingle((bits & 0x007FFFFFu) | 0x3F800000u);
        var log2X = e + (-2.4983531f + (m * (4.0292114f + (m * (-2.0783352f + (m * (0.6260322f - (0.0784407f * m))))))));
        var y = p * log2X;
        var k = (int)MathF.Floor(y);
        if (k < -126)
        {
            return 0f;
        }

        var f = y - k;
        var pow2F = 0.9999003f + (f * (0.6963248f + (f * (0.2246932f + (0.0789673f * f)))));
        return pow2F * BitConverter.UInt32BitsToSingle((uint)(k + 127) << 23);
    }

    private static Vector3 FromLinearUnit3(Vector3 linear) => new(
        Srgb.FromLinearUnit(linear.X),
        Srgb.FromLinearUnit(linear.Y),
        Srgb.FromLinearUnit(linear.Z));

    private static Vector3 ToLinearUnit3(Vector3 srgb) => new(
        Srgb.ToLinearUnit(srgb.X),
        Srgb.ToLinearUnit(srgb.Y),
        Srgb.ToLinearUnit(srgb.Z));

    /// <summary>Continuous sRGB (0..255) soft-knee black level attenuation for linear-light inputs.</summary>
    public static double SoftKneeBlackScale(double maxSrgb255, int blackThreshold)
    {
        if (blackThreshold <= 0)
        {
            return 1.0;
        }

        if (maxSrgb255 < blackThreshold - 1e-6)
        {
            return 0.0;
        }

        var kneeWidth = Math.Max(blackThreshold, 12);
        if (maxSrgb255 >= blackThreshold + kneeWidth - 1e-6)
        {
            return 1.0;
        }

        var t = (maxSrgb255 - (blackThreshold - 1)) / (double)(kneeWidth + 1);
        return Math.Clamp(t * t * (3.0 - (2.0 * t)), 0.0, 1.0);
    }

    private static Vector3 ApplyMinimumFloor(Vector3 target, float floor, Vector3 floorTint)
    {
        var maxC = MathF.Max(target.X, MathF.Max(target.Y, target.Z));
        if (maxC >= floor)
        {
            return target;
        }

        if (maxC <= 1e-6f)
        {
            return floorTint;
        }

        // Smoothly transition from white-balanced ambient floor at black to the actual dark colour at maxC == floor.
        var t = maxC / floor;
        var lifted = target * (floor / maxC);
        return Vector3.Lerp(floorTint, lifted, t);
    }

    private static float SanitizeGain(double gain) =>
        double.IsFinite(gain) ? (float)Math.Clamp(gain, 0.0, 4.0) : 1f;
}
