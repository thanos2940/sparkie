using Sparkie.Core.Ble;
using Xunit;

namespace Sparkie.Core.Tests;

public class BleAddressTests
{
    [Theory]
    [InlineData("A4:C1:38:12:34:56")]
    [InlineData("a4:c1:38:12:34:56")]
    [InlineData("A4-C1-38-12-34-56")]
    [InlineData(" A4C138123456 ")]
    public void Parses_common_forms(string text)
    {
        Assert.True(BleAddress.TryParse(text, out var address));
        Assert.Equal(0xA4C138123456UL, address);
        Assert.Equal("A4:C1:38:12:34:56", BleAddress.Format(address));
        Assert.Equal("A4:C1:38:12:34:56", BleAddress.Normalize(text));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("192.168.1.20")]
    [InlineData("A4:C1:38:12:34")]
    [InlineData("A4:C1:38:12:34:56:78")]
    [InlineData("G4:C1:38:12:34:56")]
    public void Rejects_non_addresses(string? text)
    {
        Assert.False(BleAddress.TryParse(text, out _));
    }

    [Fact]
    public void Formats_leading_zeros()
    {
        Assert.Equal("00:01:02:0A:0B:0C", BleAddress.Format(0x0001020A0B0CUL));
        Assert.Equal("192.168.1.20", BleAddress.Normalize(" 192.168.1.20 "));
    }
}
