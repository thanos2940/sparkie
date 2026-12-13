using Sparkie.Core.Protocol;

namespace Sparkie.Core.Tests.Fakes;

/// <summary>
/// Segment readback replies (AA A5 [page]) shaped like real lights': (64 R G B) per segment, then the 92 64 64 64 end
/// marker, then leftover bytes that look valid. Shared by the Core and App test fakes.
/// </summary>
public static class FakeReadback
{
    /// <summary>Readback page <paramref name="page"/> (1-based) of a light with <paramref name="count"/> segments.</summary>
    public static byte[] Page(int page, int count)
    {
        byte[] junk = [0x01, 0x08, 0x00, 0x00];
        var payload = new byte[3 + 16];
        payload[0] = GoveeBle.HeadQuery;
        payload[1] = GoveeBle.CmdSegmentReadback;
        payload[2] = (byte)page;
        for (var slot = 0; slot < 4; slot++)
        {
            var index = ((page - 1) * 4) + slot;
            var o = 3 + (slot * 4);
            (payload[o], payload[o + 1], payload[o + 2], payload[o + 3]) = index < count
                ? ((byte)0x64, (byte)0x98, (byte)0xAC, (byte)0xA6)
                : index == count ? ((byte)0x92, (byte)0x64, (byte)0x64, (byte)0x64) : (junk[slot], (byte)0x64, (byte)0x64, (byte)0x64);
        }

        return GoveeBle.Frame(payload);
    }
}
