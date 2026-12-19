using System.Numerics;
using Sparkie.Core.Color;
using Sparkie.Core.Protocol;

namespace Sparkie.Core.Tests;

internal static class CoreTestHelpers
{
    internal static uint AllSegmentsMask(int count) =>
        count >= GoveeBle.MaxMaskSegments ? uint.MaxValue : count <= 0 ? 0u : (1u << count) - 1;

    internal static bool IsValidFrame(ReadOnlySpan<byte> frame) =>
        frame.Length == GoveeBle.FrameLength && GoveeBle.Checksum(frame[..^1]) == frame[^1];

    internal static Vector3 ToLinearGains(int kelvin)
    {
        var rgb = ColorTemperature.ToRgbGains(kelvin);
        return new Vector3(
            (float)Srgb.ToLinearUnit(rgb.X),
            (float)Srgb.ToLinearUnit(rgb.Y),
            (float)Srgb.ToLinearUnit(rgb.Z));
    }
}
