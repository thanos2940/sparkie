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
/// linear-light saturation and white balance (Kelvin + RGB gains), global + per-light output gamma,
/// Govee-style relative brightness boost, brightness / minimum backlight floor, and temporal smoothing
/// (vector-coupled One-Euro or EMA). Keeps per-segment smoothing state, so use one instance per device.
/// </summary>
public sealed class ColorProcessor
{
    // Pre-gamma perceptual brightness where relative-brightness rolloff reaches full strength (~41/255 sRGB).
    private const float RelativeBrightnessKnee = 0.16f;

    // Power exponent defining the full-strength vivid target (srgb^0.15) so scene dynamics stay ordered.
    private const float RelativeBrightnessVividExponent = 0.15f;

    private Vector3[] _state = [];
    private Vector3[] _dxState = [];
    private bool[] _hasState = [];
    private bool _isSettled;

    /// <summary>
    /// True once all channels have been processed and temporal smoothing has converged to the latest targets
    /// (or smoothing is disabled). Reset whenever state is cleared or channel count changes.
    /// </summary>
    public bool IsSettled => _isSettled;

    public void Reset()
    {
        Array.Clear(_hasState);
        Array.Clear(_dxState);
        _isSettled = false;
    }

    public void Process(ReadOnlySpan<Rgb> input, Span<Rgb> output, ColorSettings settings, DeviceColorAdjust adjust, double dtSeconds)
    {
        if (_state.Length != input.Length)
        {
            _state = new Vector3[input.Length];
            _dxState = new Vector3[input.Length];
            _hasState = new bool[input.Length];
            _isSettled = false;
        }

        var globalGamma = double.IsFinite(settings.Gamma) ? Math.Clamp(settings.Gamma, 0.2, 5.0) : 1.0;
        var deviceGamma = float.IsFinite(adjust.Gamma) && adjust.Gamma > 0f ? Math.Clamp(adjust.Gamma, 0.5f, 3.0f) : 1.0f;
        var effectiveGamma = (float)Math.Clamp(globalGamma * deviceGamma, 0.2, 6.0);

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
            (float)Srgb.ToLinearUnit(wbSrgb.X),
            (float)Srgb.ToLinearUnit(wbSrgb.Y),
            (float)Srgb.ToLinearUnit(wbSrgb.Z));

        var floorTint = Vector3.Clamp(wbSrgb, Vector3.Zero, Vector3.One) * effectiveFloor;

        // Per-channel maximum reachable output scale, used to normalize fast-change detection at low brightness.
        var scaleX = MathF.Min(brightness * wbSrgb.X, 1f);
        var scaleY = MathF.Min(brightness * wbSrgb.Y, 1f);
        var scaleZ = MathF.Min(brightness * wbSrgb.Z, 1f);

        var tau = double.IsFinite(settings.SmoothingMs) ? settings.SmoothingMs / 1000.0 : 0.0;
        var smoothingEnabled = tau > 0 && dtSeconds > 0 && double.IsFinite(dtSeconds);
        var emaAlpha = smoothingEnabled ? (float)(1.0 - Math.Exp(-dtSeconds / tau)) : 1f;
        var minCutoffHz = smoothingEnabled ? OneEuroFilter.MinCutoffFromTau((float)tau) : float.PositiveInfinity;
        var velocityScale = brightness > 1e-4f ? 1f / brightness : 1f;
        var fastThreshold = Math.Clamp(settings.FastChangeThreshold, 1, 256) / 255f;
        var allSettled = true;

        for (var i = 0; i < input.Length; i++)
        {
            var corrected = Correct(input[i], settings.BlackThreshold, saturation, effectiveGamma, wbLinear, effectiveRelativeBrightness);
            var target = corrected * brightness;

            if (effectiveFloor > 0f)
            {
                target = ApplyMinimumFloor(target, effectiveFloor, floorTint);
            }

            target = Vector3.Clamp(target, Vector3.Zero, Vector3.One);

            var snapped = false;
            if (!_hasState[i] || !smoothingEnabled)
            {
                _state[i] = target;
                _dxState[i] = Vector3.Zero;
                _hasState[i] = true;
                snapped = true;
            }
            else
            {
                var delta = target - _state[i];
                var normDeltaX = scaleX > 1e-4f ? MathF.Abs(delta.X) / scaleX : 0f;
                var normDeltaY = scaleY > 1e-4f ? MathF.Abs(delta.Y) / scaleY : 0f;
                var normDeltaZ = scaleZ > 1e-4f ? MathF.Abs(delta.Z) / scaleZ : 0f;
                var maxNormDelta = MathF.Max(normDeltaX, MathF.Max(normDeltaY, normDeltaZ));

                if (maxNormDelta >= fastThreshold)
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
                        (float)dtSeconds,
                        minCutoffHz,
                        velocityScale: velocityScale);
                }
                else
                {
                    _state[i] += delta * emaAlpha;
                    _dxState[i] = Vector3.Zero;
                }
            }

            var s = _state[i];
            var quantized = Rgb.FromUnit(s.X, s.Y, s.Z);
            output[i] = quantized;

            if (!snapped && allSettled)
            {
                var rem = target - s;
                var dx = _dxState[i];
                var converged = (rem.X * rem.X) + (dx.X * dx.X) < 1e-8f &&
                                (rem.Y * rem.Y) + (dx.Y * dx.Y) < 1e-8f &&
                                (rem.Z * rem.Z) + (dx.Z * dx.Z) < 1e-8f;
                if (!converged || quantized != Rgb.FromUnit(target.X, target.Y, target.Z))
                {
                    allSettled = false;
                }
            }
        }

        _isSettled = allSettled;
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
    /// Stateless colour correction pipeline: soft-knee black level, linear-light saturation and white balance,
    /// sRGB re-encoding, and output gamma.
    /// </summary>
    public static Vector3 Correct(Rgb color, int blackThreshold, float saturation, float gamma, Vector3 whiteBalanceLinear) =>
        Correct(color, blackThreshold, saturation, gamma, whiteBalanceLinear, 0f);

    /// <summary>
    /// Stateless colour correction pipeline: soft-knee black level, linear-light saturation and white balance,
    /// sRGB re-encoding, output gamma, and optional hue-preserving Govee-style relative brightness boost.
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

        // Convert to linear light for physically accurate saturation and white balance.
        var r = Srgb.ToLinear(color.R) * blackScale;
        var g = Srgb.ToLinear(color.G) * blackScale;
        var b = Srgb.ToLinear(color.B) * blackScale;

        // Saturation around Rec.709 luminance in linear light; preserves perceived brightness and greys.
        if (MathF.Abs(saturation - 1f) > 1e-5f)
        {
            var luma = (0.2126 * r) + (0.7152 * g) + (0.0722 * b);
            r = Math.Clamp(luma + ((r - luma) * saturation), 0.0, 1.0);
            g = Math.Clamp(luma + ((g - luma) * saturation), 0.0, 1.0);
            b = Math.Clamp(luma + ((b - luma) * saturation), 0.0, 1.0);
        }

        // Pre-white-balance linear peak, used so relative brightness lifts dim scenes without undoing white-balance calibration.
        var maxLinearPreWb = Math.Max(r, Math.Max(g, b));

        // Linear-light white balance (Kelvin temperature * per-device RGB gains).
        r = Math.Clamp(r * whiteBalanceLinear.X, 0.0, 1.0);
        g = Math.Clamp(g * whiteBalanceLinear.Y, 0.0, 1.0);
        b = Math.Clamp(b * whiteBalanceLinear.Z, 0.0, 1.0);

        // Encode back to sRGB unit space before applying output gamma.
        var c = new Vector3(
            (float)Srgb.FromLinearUnit(r),
            (float)Srgb.FromLinearUnit(g),
            (float)Srgb.FromLinearUnit(b));

        if (MathF.Abs(gamma - 1f) > 0.001f)
        {
            c = new Vector3(MathF.Pow(c.X, gamma), MathF.Pow(c.Y, gamma), MathF.Pow(c.Z, gamma));
        }

        var boost = float.IsFinite(relativeBrightness) ? Math.Clamp(relativeBrightness, 0f, 1f) : 0f;
        if (boost > 0f && maxLinearPreWb > 1e-7)
        {
            var curMax = MathF.Max(c.X, MathF.Max(c.Y, c.Z));
            if (curMax > 1e-6f)
            {
                var srgbPre = (float)Srgb.FromLinearUnit(maxLinearPreWb);
                var vPost = MathF.Abs(gamma - 1f) > 0.001f ? MathF.Pow(srgbPre, gamma) : srgbPre;
                if (vPost > 1e-6f)
                {
                    // Smooth Hermite rolloff near black keeps fades and compression noise from popping,
                    // while scaling RGB uniformly preserves exact hue and saturation.
                    var t = Math.Clamp(srgbPre / RelativeBrightnessKnee, 0f, 1f);
                    var rolloff = t * t * (3f - (2f * t));
                    var vVivid = MathF.Pow(srgbPre, RelativeBrightnessVividExponent);
                    var vTarget = vPost + (boost * rolloff * (MathF.Max(vVivid, vPost) - vPost));
                    var gain = vTarget / vPost;
                    if (curMax * gain > 1f)
                    {
                        gain = 1f / curMax;
                    }

                    c = Vector3.Clamp(c * gain, Vector3.Zero, Vector3.One);
                }
            }
        }

        return c;
    }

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
