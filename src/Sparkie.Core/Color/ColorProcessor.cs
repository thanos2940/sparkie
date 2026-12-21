using System.Numerics;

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
/// Turns raw zone averages into the colours sent to one device: soft-knee black level,
/// linear-light / OKLab saturation, global + per-light output gamma, filmic relative brightness boost,
/// post-tone white balance (Kelvin + RGB gains), brightness / minimum backlight floor, and temporal smoothing
/// (vector-coupled One-Euro, EMA, or OKLab critically damped blend). Keeps per-segment smoothing state,
/// so use one instance per device.
/// </summary>
public sealed class ColorProcessor
{
    // Pre-gamma perceptual brightness where relative-brightness rolloff reaches full strength.
    private const float RelativeBrightnessKnee = 0.25f;

    // Filmic power exponent defining the full-strength vivid target (srgb^0.44) so dim scenes lift richly without pumping noise.
    private const float RelativeBrightnessVividExponent = 0.44f;

    private Vector3[] _state = [];
    private Vector3[] _dxState = [];
    private bool[] _hasState = [];
    private bool _isSettled;
    private bool _stateUniform = true;

    // Smooth blend: position in OKLab (velocity in _dxState), and the target a fade is heading to, which uses
    // hysteresis + soft leaky deadband around it.
    private Vector3[] _lab = [];
    private Vector3[] _committed = [];
    private Vector3[] _committedLinear = [];
    private Vector3[] _committedLab = [];
    private bool[] _committedIsLinear = [];
    private bool[] _hasLab = [];
    private bool[] _blendMoving = [];
    private bool _wasBlend;

    /// <summary>
    /// True once all channels have been processed and temporal smoothing has converged to the latest targets
    /// (or smoothing is disabled). Reset whenever state is cleared or channel count changes.
    /// </summary>
    public bool IsSettled => _isSettled;

    public void Reset()
    {
        Array.Clear(_hasState);
        Array.Clear(_dxState);
        Array.Clear(_committedIsLinear);
        Array.Clear(_hasLab);
        Array.Clear(_blendMoving);
        _isSettled = false;
        _stateUniform = true;
    }

    public void Process(ReadOnlySpan<Rgb> input, Span<Rgb> output, ColorSettings settings, DeviceColorAdjust adjust, double dtSeconds)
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

        ProcessLinear(linear, output, settings, adjust, dtSeconds, spatialDither: false);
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
    {
        EnsureBuffers(output.Length);
        if (output.Length == 0)
        {
            _isSettled = true;
            return;
        }

        var p = PrepareFrame(settings, adjust, dtSeconds);
        var useDither = spatialDither && output.Length >= 16;

        if (_stateUniform || !p.SmoothingEnabled || output.Length == 1)
        {
            var target = ComputeTarget(linearColor, allowLinearBlend: _hasState[0], in p, out var targetIsLinear);
            var settleTarget = StepChannel(0, target, targetIsLinear, settings, in p, out var snapped, out var blendArrived);
            var s = _state[0];
            var quantized = Rgb.FromUnit(s.X, s.Y, s.Z);
            if (useDither)
            {
                var errR = 0f;
                var errG = 0f;
                var errB = 0f;
                for (var i = 0; i < output.Length; i++)
                {
                    output[i] = new Rgb(
                        DitherChannel(s.X, ref errR),
                        DitherChannel(s.Y, ref errG),
                        DitherChannel(s.Z, ref errB));
                }
            }
            else
            {
                output.Fill(quantized);
            }

            _stateUniform = true;
            _isSettled = snapped || IsChannelSettled(0, settleTarget, quantized, p.Blend, blendArrived);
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
        var ditherErrR = 0f;
        var ditherErrG = 0f;
        var ditherErrB = 0f;
        var allSettled = true;
        var allMatchZero = true;

        for (var i = 0; i < output.Length; i++)
        {
            var settleTarget = StepChannel(i, sharedTarget, sharedTargetIsLinear, settings, in p, out var snapped, out var blendArrived);
            var s = _state[i];
            var quantized = Rgb.FromUnit(s.X, s.Y, s.Z);
            output[i] = useDither
                ? new Rgb(
                    DitherChannel(s.X, ref ditherErrR),
                    DitherChannel(s.Y, ref ditherErrG),
                    DitherChannel(s.Z, ref ditherErrB))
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
    {
        EnsureBuffers(linearInput.Length);
        if (_stateUniform && linearInput.Length > 1)
        {
            BroadcastUniformState();
        }

        var p = PrepareFrame(settings, adjust, dtSeconds);
        var useDither = spatialDither && output.Length >= 16;
        var errR = 0f;
        var errG = 0f;
        var errB = 0f;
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
            var quantized = Rgb.FromUnit(s.X, s.Y, s.Z);
            output[i] = useDither
                ? new Rgb(
                    DitherChannel(s.X, ref errR),
                    DitherChannel(s.Y, ref errG),
                    DitherChannel(s.Z, ref errB))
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
            _hasState = new bool[count];
            _lab = new Vector3[count];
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
            if (hasState0)
            {
                Array.Fill(_state, _state[0]);
                Array.Fill(_dxState, _dxState[0]);
                var hasLab0 = _hasLab[0];
                Array.Fill(_hasLab, hasLab0);
                if (hasLab0)
                {
                    Array.Fill(_lab, _lab[0]);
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
        }

        _stateUniform = false;
    }

    private void CopyChannelState(int source, int dest)
    {
        _state[dest] = _state[source];
        _dxState[dest] = _dxState[source];
        _hasState[dest] = _hasState[source];
        _hasLab[dest] = _hasLab[source];
        _blendMoving[dest] = _blendMoving[source];
        if (_hasLab[source])
        {
            _lab[dest] = _lab[source];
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
            Vector3.DistanceSquared(_dxState[i], _dxState[0]) > tolSq)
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
                if (Vector3.DistanceSquared(_lab[i], _lab[0]) > tolSq ||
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

        return true;
    }

    private FrameParams PrepareFrame(ColorSettings settings, DeviceColorAdjust adjust, double dtSeconds)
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
        var dt = (float)dtSeconds;
        var emaAlpha = smoothingEnabled ? (float)(1.0 - Math.Exp(-dtSeconds / tau)) : 1f;
        var minCutoffHz = smoothingEnabled ? OneEuroFilter.MinCutoffFromTau((float)tau) : float.PositiveInfinity;
        var velocityScale = brightness > 1e-4f ? 1f / brightness : 1f;
        var fastThreshold = Math.Clamp(settings.FastChangeThreshold, 1, 256) / 255f;
        var blend = settings.Transition == TransitionStyle.Blend;
        var blendOmega = smoothingEnabled ? CriticallyDampedBlend.OmegaFromTau((float)tau) : float.PositiveInfinity;
        var blendLeak = blend && smoothingEnabled && dt > 0f ? 1f - MathF.Exp(-dt * 4f) : 0f;
        var deadband = float.IsFinite(settings.BlendDeadband) ? Math.Clamp(settings.BlendDeadband, 0f, ColorSettings.MaxBlendDeadband) : 0f;
        if (blend != _wasBlend)
        {
            // The two styles keep different velocity state: start the new one from rest where the light is now.
            Array.Clear(_dxState);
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

        return new FrameParams(
            effectiveGamma,
            hasGamma,
            saturation,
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
            velocityScale,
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
            floorLinThreshold);
    }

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
                ? CorrectLinearToLinear(lin, blackScale, p.Saturation, p.EffectiveGamma, p.HasGamma, p.WbLinear, p.HasWhiteBalance, p.EffectiveRelativeBrightness)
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
            ? CorrectLinear(lin, blackScale, p.Saturation, p.EffectiveGamma, p.WbLinear, p.EffectiveRelativeBrightness)
            : Vector3.Zero;
        var target = corrected * p.Brightness;

        if (p.EffectiveFloor > 0f)
        {
            target = ApplyMinimumFloor(target, p.EffectiveFloor, p.FloorTint);
        }

        targetIsLinear = false;
        return Vector3.Clamp(target, Vector3.Zero, Vector3.One);
    }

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
            _committedIsLinear[i] = false;
            _hasLab[i] = false;
            _blendMoving[i] = false;
            snapped = true;
            return srgbTarget;
        }

        if (p.Blend)
        {
            return BlendStep(i, target, targetIsLinear, p.Deadband, p.Dt, p.BlendLeak, p.BlendOmega, settings.EyeComfortDamping, out blendArrived);
        }

        var delta = target - _state[i];
        var normDeltaX = p.ScaleX > 1e-4f ? MathF.Abs(delta.X) / p.ScaleX : 0f;
        var normDeltaY = p.ScaleY > 1e-4f ? MathF.Abs(delta.Y) / p.ScaleY : 0f;
        var normDeltaZ = p.ScaleZ > 1e-4f ? MathF.Abs(delta.Z) / p.ScaleZ : 0f;
        var maxNormDelta = MathF.Max(normDeltaX, MathF.Max(normDeltaY, normDeltaZ));

        if (maxNormDelta >= p.FastThreshold)
        {
            _state[i] = target;
            _dxState[i] = Vector3.Zero;
            snapped = true;
        }
        else if (settings.AdaptiveSmoothing)
        {
            OneEuroFilter.Step(
                ref _state[i],
                ref _dxState[i],
                target,
                p.Dt,
                p.MinCutoffHz,
                velocityScale: p.VelocityScale);
        }
        else
        {
            _state[i] += delta * p.EmaAlpha;
            _dxState[i] = Vector3.Zero;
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

            var dx = _dxState[i];
            if ((dx.X * dx.X) >= 1e-8f || (dx.Y * dx.Y) >= 1e-8f || (dx.Z * dx.Z) >= 1e-8f)
            {
                return false;
            }

            settleTarget = GetCommittedSrgb(i);
            var s = _state[i];
            var rem = settleTarget - s;
            var converged = (rem.X * rem.X) + (dx.X * dx.X) < 1e-8f &&
                            (rem.Y * rem.Y) + (dx.Y * dx.Y) < 1e-8f &&
                            (rem.Z * rem.Z) + (dx.Z * dx.Z) < 1e-8f;
            return converged && quantized == Rgb.FromUnit(settleTarget.X, settleTarget.Y, settleTarget.Z);
        }
        else
        {
            var s = _state[i];
            var rem = settleTarget - s;
            var dx = _dxState[i];
            var converged = (rem.X * rem.X) + (dx.X * dx.X) < 1e-8f &&
                            (rem.Y * rem.Y) + (dx.Y * dx.Y) < 1e-8f &&
                            (rem.Z * rem.Z) + (dx.Z * dx.Z) < 1e-8f;
            return converged && quantized == Rgb.FromUnit(settleTarget.X, settleTarget.Y, settleTarget.Z);
        }
    }

    private readonly record struct FrameParams(
        float EffectiveGamma,
        bool HasGamma,
        float Saturation,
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
        float VelocityScale,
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
        float FloorLinThreshold);

    private static byte DitherChannel(float v, ref float err)
    {
        if (v <= 0f)
        {
            err = 0f;
            return 0;
        }

        var scaled = (v * 255f) + (err * 0.75f);
        var q = Math.Clamp((int)MathF.Round(scaled), 0, 255);
        err = scaled - q;
        return (byte)q;
    }

    /// <summary>
    /// One Smooth blend step for segment <paramref name="i"/>: uses hysteresis + soft leaky deadband
    /// (ignoring stationary noise within <paramref name="deadband"/> when settled, tightening to 0.25x deadband
    /// while moving so slow pans glide smoothly, and leaking toward the exact target before settling).
    /// When <paramref name="eyeComfortDamping"/> is true, decouples OKLab L vs (a, b) damping to soften sudden brightness spikes.
    /// </summary>
    private Vector3 BlendStep(
        int i,
        Vector3 target,
        bool targetIsLinear,
        float deadband,
        float dt,
        float blendLeak,
        float omega,
        bool eyeComfortDamping,
        out bool arrived)
    {
        var targetLab = targetIsLinear ? OkLab.FromLinear(target) : OkLab.FromSrgb(target);
        if (!_hasLab[i])
        {
            _lab[i] = OkLab.FromSrgb(_state[i]);
            _committed[i] = _state[i];
            _committedLab[i] = _lab[i];
            _committedIsLinear[i] = false;
            _dxState[i] = Vector3.Zero;
            _hasLab[i] = true;
            _blendMoving[i] = false;
        }

        var dist = OkLab.Distance(targetLab, _committedLab[i]);
        if (!_blendMoving[i])
        {
            if (dist > deadband)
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

        if (eyeComfortDamping && float.IsFinite(omega))
        {
            var curLab = _lab[i];
            var committedLab = _committedLab[i];
            var deltaL = committedLab.X - curLab.X;
            var omegaL = deltaL >= 0f ? 0.72f * omega : 0.80f * omega;
            if (deltaL > 0.35f)
            {
                // Gentle flash/slew softening on large upward luminance spikes.
                var flashFactor = Math.Clamp(1f - ((deltaL - 0.35f) * 0.35f), 0.85f, 1f);
                omegaL *= flashFactor;
            }

            var omegaAb = 1.25f * omega;
            if (deltaL < 0f && curLab.X > 1e-6f)
            {
                var curChroma = MathF.Sqrt((curLab.Y * curLab.Y) + (curLab.Z * curLab.Z));
                if (curChroma > 1e-6f)
                {
                    var targetChroma = MathF.Sqrt((committedLab.Y * committedLab.Y) + (committedLab.Z * committedLab.Z));
                    if (targetChroma < curChroma)
                    {
                        var lDropRatio = Math.Clamp(-deltaL / curLab.X, 0f, 1f);
                        var cDropRatio = Math.Clamp((curChroma - targetChroma) / curChroma, 0f, 1f);
                        var coupling = lDropRatio * cDropRatio;
                        omegaAb = ((1f - coupling) * omegaAb) + (coupling * omegaL);
                    }
                }
            }

            CriticallyDampedBlend.Step(
                ref _lab[i],
                ref _dxState[i],
                committedLab,
                dt,
                new Vector3(omegaL, omegaAb, omegaAb),
                clampToUnit: false);
        }
        else
        {
            CriticallyDampedBlend.Step(ref _lab[i], ref _dxState[i], _committedLab[i], dt, omega, clampToUnit: false);
        }

        if (OkLab.Distance(_lab[i], _committedLab[i]) < 2e-4f && _dxState[i].LengthSquared() < 1e-6f)
        {
            // Arrived: show exactly the committed colour, so rounding can't keep it flickering by one step.
            var committedSrgb = GetCommittedSrgb(i);
            _lab[i] = _committedLab[i];
            _dxState[i] = Vector3.Zero;
            _state[i] = committedSrgb;
            _blendMoving[i] = false;
            arrived = true;
            return committedSrgb;
        }
        else
        {
            _state[i] = OkLab.ToSrgb(_lab[i]);
            arrived = false;
            return default;
        }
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
    /// In-place OKLab spatial smoothing <c>[w, 1 - 2w, w]</c> along a contiguous run of segments,
    /// converted back to linear sRGB via constant-L, constant-hue gamut projection.
    /// </summary>
    public static void SpatialBlend(Span<Vector3> linearColors, int start, int count, float strength)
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
        var center = 1f - (2f * w);
        var slice = linearColors.Slice(start, count);
        var labs = count <= 256 ? stackalloc Vector3[count] : new Vector3[count];
        for (var i = 0; i < count; i++)
        {
            labs[i] = OkLab.FromLinear(Vector3.Clamp(slice[i], Vector3.Zero, Vector3.One));
        }

        for (var i = 0; i < count; i++)
        {
            var left = labs[i > 0 ? i - 1 : 0];
            var mid = labs[i];
            var right = labs[i + 1 < count ? i + 1 : count - 1];
            var blended = (left * w) + (mid * center) + (right * w);
            slice[i] = OkLab.ToLinearGamut(blended);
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

    /// <summary>Stateless part of the pipeline with neutral white balance (exposed for tests and previews).</summary>
    public static Vector3 Correct(Rgb color, int blackThreshold, float saturation, float gamma) =>
        Correct(color, blackThreshold, saturation, gamma, Vector3.One, 0f);

    /// <summary>
    /// Stateless colour correction pipeline: soft-knee black level, saturation,
    /// sRGB re-encoding, output gamma, and post-tone white balance.
    /// </summary>
    public static Vector3 Correct(Rgb color, int blackThreshold, float saturation, float gamma, Vector3 whiteBalanceLinear) =>
        Correct(color, blackThreshold, saturation, gamma, whiteBalanceLinear, 0f);

    /// <summary>
    /// Stateless colour correction pipeline: soft-knee black level, linear-light / OKLab saturation,
    /// sRGB re-encoding, output gamma, optional hue-preserving relative brightness boost, and post-tone white balance.
    /// </summary>
    public static Vector3 Correct(
        Rgb color,
        int blackThreshold,
        float saturation,
        float gamma,
        Vector3 whiteBalanceLinear,
        float relativeBrightness)
    {
        var blackScale = SoftKneeBlackScale(color.Max, blackThreshold);
        if (blackScale <= 0.0)
        {
            return Vector3.Zero;
        }

        var linearRgb = new Vector3(
            (float)Srgb.ToLinear(color.R),
            (float)Srgb.ToLinear(color.G),
            (float)Srgb.ToLinear(color.B));
        return CorrectLinear(linearRgb, blackScale, saturation, gamma, whiteBalanceLinear, relativeBrightness);
    }

    /// <summary>
    /// Stateless linear-light colour correction pipeline: applies <paramref name="blackScale"/>,
    /// saturation (linear-light Rec.709 desaturation for &lt;= 1, OKLab chroma scaling with constant-hue gamut
    /// projection for &gt; 1), output gamma and relative brightness boost, and finally hardware white balance.
    /// </summary>
    public static Vector3 CorrectLinear(
        Vector3 linearRgb,
        double blackScale,
        float saturation,
        float gamma,
        Vector3 whiteBalanceLinear,
        float relativeBrightness)
    {
        if (blackScale <= 0.0)
        {
            return Vector3.Zero;
        }

        var rgb = ApplyBlackAndSaturationLinear(linearRgb, blackScale, saturation);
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

        var c = ApplyToneSrgb(rgb, gamma, hasGamma, boost);

        // Apply hardware white balance (Kelvin temperature * per-device RGB gains) after tone shaping
        // so changing Gamma never alters the calibrated white point.
        if (whiteBalanceLinear != Vector3.One)
        {
            var lin = Vector3.Clamp(ToLinearUnit3(c) * whiteBalanceLinear, Vector3.Zero, Vector3.One);
            c = FromLinearUnit3(lin);
        }

        return c;
    }

    private static Vector3 CorrectLinearToLinear(
        Vector3 linearRgb,
        double blackScale,
        float saturation,
        float gamma,
        bool hasGamma,
        Vector3 whiteBalanceLinear,
        bool hasWhiteBalance,
        float boost)
    {
        if (blackScale <= 0.0)
        {
            return Vector3.Zero;
        }

        var rgb = ApplyBlackAndSaturationLinear(linearRgb, blackScale, saturation);

        if (hasGamma || boost > 0f)
        {
            var c = ApplyToneSrgb(rgb, gamma, hasGamma, boost);
            rgb = ToLinearUnit3(c);
        }

        if (hasWhiteBalance)
        {
            rgb = Vector3.Clamp(rgb * whiteBalanceLinear, Vector3.Zero, Vector3.One);
        }

        return rgb;
    }

    private static Vector3 ApplyBlackAndSaturationLinear(Vector3 linearRgb, double blackScale, float saturation)
    {
        var rgb = Vector3.Clamp(linearRgb, Vector3.Zero, Vector3.One) * (float)blackScale;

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
        else if (saturation > 1f + 1e-5f)
        {
            // OKLab chroma scaling with constant-L, constant-hue gamut projection avoids RGB channel clipping hue bends.
            var lab = OkLab.FromLinear(rgb);
            lab = new Vector3(lab.X, lab.Y * saturation, lab.Z * saturation);
            rgb = OkLab.ToLinearGamut(lab);
        }

        return rgb;
    }

    private static Vector3 ApplyToneSrgb(Vector3 linearRgb, float gamma, bool hasGamma, float boost)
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
                // Monotonic gamma guarantees curMax == MathF.Pow(srgbPre, gamma).
                var t = Math.Clamp(srgbPre / RelativeBrightnessKnee, 0f, 1f);
                var rolloff = t * t * (3f - (2f * t));
                var vVivid = MathF.Pow(srgbPre, RelativeBrightnessVividExponent);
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

    private static Vector3 FromLinearUnit3(Vector3 linear) => new(
        Srgb.FromLinearUnit(linear.X),
        Srgb.FromLinearUnit(linear.Y),
        Srgb.FromLinearUnit(linear.Z));

    private static Vector3 ToLinearUnit3(Vector3 srgb) => new(
        Srgb.ToLinearUnit(srgb.X),
        Srgb.ToLinearUnit(srgb.Y),
        Srgb.ToLinearUnit(srgb.Z));

    /// <summary>
    /// Smooth Hermite soft-knee attenuation for dark zones: returns 0 below <paramref name="blackThreshold"/>,
    /// smoothly ramps from 0 to 1 over the knee width above it, and returns 1 above the knee.
    /// </summary>
    public static double SoftKneeBlackScale(int maxChannel, int blackThreshold)
    {
        if (blackThreshold <= 0)
        {
            return 1.0;
        }

        if (maxChannel < blackThreshold)
        {
            return 0.0;
        }

        var kneeWidth = Math.Max(blackThreshold, 12);
        if (maxChannel >= blackThreshold + kneeWidth)
        {
            return 1.0;
        }

        var t = (maxChannel - (blackThreshold - 1)) / (double)(kneeWidth + 1);
        return t * t * (3.0 - (2.0 * t));
    }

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
