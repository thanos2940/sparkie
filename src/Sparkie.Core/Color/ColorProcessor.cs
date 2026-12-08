using System.Numerics;

namespace Sparkie.Core.Color;

/// <summary>Per-device colour correction (white balance, brightness, gain).</summary>
public readonly record struct DeviceColorAdjust(double Brightness, double RedGain, double GreenGain, double BlueGain)
{
    public static DeviceColorAdjust Neutral => new(1, 1, 1, 1);
}

/// <summary>
/// Turns raw zone averages into the colours sent to one device: black cut-off, saturation,
/// gamma, brightness/white balance and temporal smoothing. Keeps per-segment smoothing state,
/// so use one instance per device.
/// </summary>
public sealed class ColorProcessor
{
    private Vector3[] _state = [];
    private bool[] _hasState = [];

    public void Reset()
    {
        Array.Clear(_hasState);
    }

    public void Process(ReadOnlySpan<Rgb> input, Span<Rgb> output, ColorSettings settings, DeviceColorAdjust adjust, double dtSeconds)
    {
        if (_state.Length != input.Length)
        {
            _state = new Vector3[input.Length];
            _hasState = new bool[input.Length];
        }

        var gamma = (float)Math.Clamp(settings.Gamma, 0.2, 5.0);
        var saturation = (float)Math.Clamp(settings.Saturation, 0.0, 4.0);
        var brightness = (float)Math.Clamp(settings.Brightness * adjust.Brightness, 0.0, 1.0);
        var gains = new Vector3((float)adjust.RedGain, (float)adjust.GreenGain, (float)adjust.BlueGain);
        var tau = settings.SmoothingMs / 1000.0;
        var alpha = tau <= 0 || dtSeconds <= 0 ? 1f : (float)(1 - Math.Exp(-dtSeconds / tau));
        var fastThreshold = Math.Clamp(settings.FastChangeThreshold, 1, 256) / 255f;

        for (var i = 0; i < input.Length; i++)
        {
            var target = Correct(input[i], settings.BlackThreshold, saturation, gamma) * brightness * gains;
            target = Vector3.Clamp(target, Vector3.Zero, Vector3.One);

            if (!_hasState[i])
            {
                _state[i] = target;
                _hasState[i] = true;
            }
            else
            {
                var delta = target - _state[i];
                var maxDelta = MathF.Max(MathF.Abs(delta.X), MathF.Max(MathF.Abs(delta.Y), MathF.Abs(delta.Z)));
                _state[i] = maxDelta >= fastThreshold ? target : _state[i] + delta * alpha;
            }

            var s = _state[i];
            output[i] = Rgb.FromUnit(s.X, s.Y, s.Z);
        }
    }

    /// <summary>Stateless part of the pipeline (exposed for tests and previews).</summary>
    public static Vector3 Correct(Rgb color, int blackThreshold, float saturation, float gamma)
    {
        if (color.Max < blackThreshold)
        {
            return Vector3.Zero;
        }

        var c = new Vector3(color.R, color.G, color.B) / 255f;

        // Saturation around Rec.709 luma; preserves perceived brightness.
        var luma = (0.2126f * c.X) + (0.7152f * c.Y) + (0.0722f * c.Z);
        c = new Vector3(luma) + ((c - new Vector3(luma)) * saturation);
        c = Vector3.Clamp(c, Vector3.Zero, Vector3.One);

        if (MathF.Abs(gamma - 1f) > 0.001f)
        {
            c = new Vector3(MathF.Pow(c.X, gamma), MathF.Pow(c.Y, gamma), MathF.Pow(c.Z, gamma));
        }

        return c;
    }
}
