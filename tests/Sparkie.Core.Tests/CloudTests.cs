using System.Net;
using Sparkie.Core.Cloud;
using Sparkie.Core.Tests.Fakes;
using Xunit;

namespace Sparkie.Core.Tests;

public class GoveeCloudClientTests
{
    [Fact]
    public void Parse_ReadsTheCurrentApi()
    {
        var names = GoveeCloudClient.Parse(FakeGoveeCloud.DevicesJson(
            ("11:22:A4:C1:38:12:E1:4F", "h6008", "Kitchen"),
            ("AA:BB:CC:DD:EE:FF:00:11", "H6056", "Desk bars")));
        Assert.Equal(2, names.Count);
        Assert.Equal(("11:22:A4:C1:38:12:E1:4F", "H6008", "Kitchen"), (names[0].DeviceId, names[0].Sku, names[0].Name));
        Assert.Equal("Desk bars", names[1].Name);
    }

    [Fact]
    public void Parse_ReadsTheOriginalApi_AndSkipsUnnamedLights()
    {
        const string json = """
            {"data":{"devices":[
              {"device":"99:E5:A4:C1:38:00:46:13","model":"H6008","deviceName":"Bedroom","controllable":true},
              {"device":"99:E5:A4:C1:38:00:47:85","model":"H6008","deviceName":"  "},
              "nonsense"
            ]},"message":"Success","code":200}
            """;
        var name = Assert.Single(GoveeCloudClient.Parse(json));
        Assert.Equal(("99:E5:A4:C1:38:00:46:13", "H6008", "Bedroom"), (name.DeviceId, name.Sku, name.Name));
    }

    [Theory]
    [InlineData("""{"code":401,"message":"Invalid API Key"}""", "didn't accept that API key")]
    [InlineData("""{"code":"429","message":"Too many requests"}""", "limiting requests")]
    [InlineData("""{"code":500,"message":"Server busy"}""", "Govee said: Server busy.")]
    [InlineData("""{"code":200,"message":"success"}""", "no list of lights")]
    [InlineData("<html>Bad gateway</html>", "couldn't be read")]
    public void Parse_ExplainsErrors(string json, string expected)
    {
        var problem = Assert.Throws<GoveeCloudException>(() => GoveeCloudClient.Parse(json));
        Assert.Contains(expected, problem.Message);
    }

    [Fact]
    public async Task GetNames_SendsTheKeyToTheCurrentApi()
    {
        var cloud = new FakeGoveeCloud { Respond = _ => (HttpStatusCode.OK, FakeGoveeCloud.DevicesJson(("AA:BB:CC:DD:EE:FF:00:11", "H6056", "Desk bars"))) };
        using var http = new HttpClient(cloud);
        var names = await new GoveeCloudClient(http).GetNamesAsync("  my-key  ", TestContext.Current.CancellationToken);
        Assert.Equal("Desk bars", Assert.Single(names).Name);
        Assert.Equal((GoveeCloudClient.DevicesUri, "my-key"), Assert.Single(cloud.Requests));
    }

    [Fact]
    public async Task GetNames_FallsBackToTheOriginalApi()
    {
        var cloud = new FakeGoveeCloud
        {
            Respond = uri => uri == GoveeCloudClient.DevicesUri
                ? (HttpStatusCode.BadGateway, "")
                : (HttpStatusCode.OK, """{"code":200,"data":{"devices":[{"device":"AA:BB","model":"H6056","deviceName":"Desk bars"}]}}"""),
        };
        using var http = new HttpClient(cloud);
        var names = await new GoveeCloudClient(http).GetNamesAsync("key", TestContext.Current.CancellationToken);
        Assert.Equal("Desk bars", Assert.Single(names).Name);
        Assert.Equal([GoveeCloudClient.DevicesUri, GoveeCloudClient.LegacyDevicesUri], cloud.Requests.Select(r => r.Uri));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Gone)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task GetNames_FallsBackOnEndpointErrors(HttpStatusCode status)
    {
        var cloud = new FakeGoveeCloud
        {
            Respond = uri => uri == GoveeCloudClient.DevicesUri
                ? (status, "")
                : (HttpStatusCode.OK, """{"code":200,"data":{"devices":[{"device":"AA:BB","model":"H6056","deviceName":"Desk bars"}]}}"""),
        };
        using var http = new HttpClient(cloud);
        var names = await new GoveeCloudClient(http).GetNamesAsync("key", TestContext.Current.CancellationToken);
        Assert.Equal("Desk bars", Assert.Single(names).Name);
        Assert.Equal([GoveeCloudClient.DevicesUri, GoveeCloudClient.LegacyDevicesUri], cloud.Requests.Select(r => r.Uri));
    }

    [Fact]
    public async Task GetNames_ReportsFirstErrorWhenFallbackAlsoFails()
    {
        var cloud = new FakeGoveeCloud
        {
            Respond = uri => uri == GoveeCloudClient.DevicesUri
                ? (HttpStatusCode.BadGateway, "")
                : (HttpStatusCode.Unauthorized, ""),
        };
        using var http = new HttpClient(cloud);
        var problem = await Assert.ThrowsAsync<GoveeCloudException>(() =>
            new GoveeCloudClient(http).GetNamesAsync("key", TestContext.Current.CancellationToken));
        Assert.Contains("Govee answered 502", problem.Message);
        Assert.Equal([GoveeCloudClient.DevicesUri, GoveeCloudClient.LegacyDevicesUri], cloud.Requests.Select(r => r.Uri));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "didn't accept that API key", 1)]
    [InlineData(HttpStatusCode.Forbidden, "didn't accept that API key", 1)]
    [InlineData(HttpStatusCode.TooManyRequests, "limiting requests", 1)]
    [InlineData(HttpStatusCode.BadRequest, "Govee answered 400", 1)]
    [InlineData(HttpStatusCode.InternalServerError, "Govee answered 500", 2)]
    public async Task GetNames_ExplainsRefusals(HttpStatusCode status, string expected, int expectedRequests)
    {
        var cloud = new FakeGoveeCloud { Respond = _ => (status, "") };
        using var http = new HttpClient(cloud);
        var problem = await Assert.ThrowsAsync<GoveeCloudException>(() =>
            new GoveeCloudClient(http).GetNamesAsync("key", TestContext.Current.CancellationToken));
        Assert.Contains(expected, problem.Message);
        Assert.Equal(expectedRequests, cloud.Requests.Count);
        Assert.Equal(GoveeCloudClient.DevicesUri, cloud.Requests[0].Uri);
    }

    [Theory]
    [InlineData("""{"code":401,"message":"Invalid API Key"}""", "didn't accept that API key")]
    [InlineData("""{"code":403,"message":"Forbidden"}""", "didn't accept that API key")]
    [InlineData("""{"code":429,"message":"Too many requests"}""", "limiting requests")]
    public async Task GetNames_DoesNotRetryJsonErrorCodes(string json, string expected)
    {
        var cloud = new FakeGoveeCloud { Respond = _ => (HttpStatusCode.OK, json) };
        using var http = new HttpClient(cloud);
        var problem = await Assert.ThrowsAsync<GoveeCloudException>(() =>
            new GoveeCloudClient(http).GetNamesAsync("key", TestContext.Current.CancellationToken));
        Assert.Contains(expected, problem.Message);
        Assert.Equal(GoveeCloudClient.DevicesUri, Assert.Single(cloud.Requests).Uri);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "didn't accept that API key")]
    [InlineData(HttpStatusCode.Forbidden, "didn't accept that API key")]
    [InlineData(HttpStatusCode.TooManyRequests, "limiting requests")]
    public async Task GetNames_DoesNotRetryLegacyEndpointOnHttpAuthOrRateLimit(HttpStatusCode status, string expected)
    {
        var cloud = new FakeGoveeCloud { Respond = _ => (status, "") };
        using var http = new HttpClient(cloud);
        var problem = await Assert.ThrowsAsync<GoveeCloudException>(() =>
            new GoveeCloudClient(http).GetNamesAsync("key", TestContext.Current.CancellationToken));
        Assert.Contains(expected, problem.Message);
        Assert.Equal([GoveeCloudClient.DevicesUri], cloud.Requests.Select(r => r.Uri));
    }

    [Theory]
    [InlineData("""{"code":401,"message":"Invalid API Key"}""", "didn't accept that API key")]
    [InlineData("""{"code":403,"message":"Forbidden"}""", "didn't accept that API key")]
    [InlineData("""{"code":429,"message":"Too many requests"}""", "limiting requests")]
    [InlineData("""{"code":"401","message":"Invalid API Key"}""", "didn't accept that API key")]
    [InlineData("""{"code":"403","message":"Forbidden"}""", "didn't accept that API key")]
    [InlineData("""{"code":"429","message":"Too many requests"}""", "limiting requests")]
    public async Task GetNames_DoesNotRetryLegacyEndpointOnJsonAuthOrRateLimit(string body, string expected)
    {
        var cloud = new FakeGoveeCloud { Respond = _ => (HttpStatusCode.OK, body) };
        using var http = new HttpClient(cloud);
        var problem = await Assert.ThrowsAsync<GoveeCloudException>(() =>
            new GoveeCloudClient(http).GetNamesAsync("key", TestContext.Current.CancellationToken));
        Assert.Contains(expected, problem.Message);
        Assert.Equal([GoveeCloudClient.DevicesUri], cloud.Requests.Select(r => r.Uri));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task GetNames_NeedsAKey(string key)
    {
        var cloud = new FakeGoveeCloud();
        using var http = new HttpClient(cloud);
        var problem = await Assert.ThrowsAsync<GoveeCloudException>(() =>
            new GoveeCloudClient(http).GetNamesAsync(key, TestContext.Current.CancellationToken));
        Assert.Contains("Paste your Govee API key", problem.Message);
        Assert.Empty(cloud.Requests);
    }

    [Fact]
    public async Task GetNames_ExplainsNetworkFailures()
    {
        var cloud = new FakeGoveeCloud { Respond = _ => throw new HttpRequestException("No such host is known.") };
        using var http = new HttpClient(cloud);
        var problem = await Assert.ThrowsAsync<GoveeCloudException>(() =>
            new GoveeCloudClient(http).GetNamesAsync("key", TestContext.Current.CancellationToken));
        Assert.Contains("Couldn't reach Govee (No such host is known.)", problem.Message);
        Assert.Equal(GoveeCloudClient.DevicesUri, Assert.Single(cloud.Requests).Uri);
    }

    [Fact]
    public async Task GetNames_StopsAfterOneRequestOnTimeout()
    {
        var cloud = new FakeGoveeCloud { Respond = _ => throw new TaskCanceledException("Request timed out.") };
        using var http = new HttpClient(cloud);
        var problem = await Assert.ThrowsAsync<GoveeCloudException>(() =>
            new GoveeCloudClient(http).GetNamesAsync("key", TestContext.Current.CancellationToken));
        Assert.Contains("didn't answer in time", problem.Message);
        Assert.Equal(GoveeCloudClient.DevicesUri, Assert.Single(cloud.Requests).Uri);
    }
}

public class GoveeNameMatcherTests
{
    private static readonly GoveeName[] Names =
    [
        new() { DeviceId = "11:22:A4:C1:38:12:E1:4F", Sku = "H6008", Name = "Kitchen" },
        new() { DeviceId = "33:44:A4:C1:38:12:47:85", Sku = "H6008", Name = "Hallway" },
        new() { DeviceId = "55:66:77:88:99:AA:46:13", Sku = "H6008", Name = "Bedroom" },
        new() { DeviceId = "AA:BB:CC:DD:EE:FF:00:11", Sku = "H6056", Name = "Desk bars" },
        new() { DeviceId = "77:88:99:AA:BB:CC:DD:EE", Sku = "H6022", Name = "Reading lamp" },
    ];

    [Fact]
    public void WifiLights_MatchByDeviceId()
    {
        var names = GoveeNameMatcher.Match(Names, [new("aa:bb:cc:dd:ee:ff:00:11", null, "H6056")]);
        AssertNames(names, "Desk bars");
    }

    [Fact]
    public void BluetoothLights_MatchByTheAddressInTheDeviceId()
    {
        // The same light over Bluetooth and over Wi-Fi gets its name both times.
        var names = GoveeNameMatcher.Match(Names,
        [
            new(null, "A4:C1:38:12:E1:4F", "H6008", "ihoment_H6008_E14F"),
            new("11:22:A4:C1:38:12:E1:4F", null, "H6008"),
        ]);
        AssertNames(names, "Kitchen", "Kitchen");
    }

    [Fact]
    public void BluetoothLights_MatchByModelAndTheEndOfTheAddress()
    {
        var names = GoveeNameMatcher.Match(Names,
        [
            new(null, "D0:C9:07:00:46:13", "H6008"),
            new(null, null, "H6008", "ihoment_H6008_4785"),
        ]);
        AssertNames(names, "Bedroom", "Hallway");
    }

    [Fact]
    public void TheOnlyLightOfAModel_GetsTheOnlyNameForIt()
    {
        var names = GoveeNameMatcher.Match(Names, [new(null, "11:22:33:44:55:66", "H6022"), new(null, "11:22:33:44:55:67", "H6008")]);
        AssertNames(names, "Reading lamp", null);
    }

    [Fact]
    public void Doubtful_MatchesAreLeftUnnamed()
    {
        // Two lights of one model and one name: no way to tell which it belongs to.
        var names = GoveeNameMatcher.Match(Names, [new(null, "11:22:33:44:55:66", "H6022"), new(null, "11:22:33:44:55:68", "H6022")]);
        AssertNames(names, null, null);

        // The end of the address only counts for the same model, on a byte boundary, and when only one name has it.
        names = GoveeNameMatcher.Match(Names,
        [
            new(null, "D0:C9:07:00:46:13", "H6199"),
            new(null, null, "H6008", "ihoment_H6008_122A"),
            new(null, null, "H6008", "ihoment_H6008_A4C1"),
        ]);
        AssertNames(names, null, null, null);
    }

    [Theory]
    [InlineData("ihoment_H6008_E14F", "H6008", true)]
    [InlineData("Govee_H617C_6B18", "H617C", true)]
    [InlineData("GBK_H6127_1A2B", null, true)]
    [InlineData("GVH5075_1234", null, true)]
    [InlineData("Govee H6008", "H6008", true)]
    [InlineData("Smart LED Bulb", "H6008", true)]
    [InlineData("Smart LED Bulb (E14F)", "H6008", true)]
    [InlineData("Govee H617C (6B18)", "H617C", true)]
    [InlineData("Light 3", "", true)]
    [InlineData("", "H6008", true)]
    [InlineData("Kitchen", "H6008", false)]
    [InlineData("Govee lamp 2024", "H6008", false)]
    [InlineData("Smart LED Bulb", "H6056", false)]
    public void LooksAutomatic_SpotsNamesNobodyChose(string name, string? sku, bool expected) =>
        Assert.Equal(expected, GoveeNameMatcher.LooksAutomatic(name, sku));

    [Theory]
    [InlineData("A4:C1:38:12:E1:4F", "E14F")]
    [InlineData("11:22:A4:C1:38:12:47:85", "4785")]
    [InlineData("a4c13812e14f", "E14F")]
    [InlineData("192.168.10.23", "")]
    [InlineData("", "")]
    [InlineData("12:34", "")]
    public void ShortId_IsTheEndOfTheAddress(string text, string expected) =>
        Assert.Equal(expected, GoveeNameMatcher.ShortId(text));

    private static void AssertNames(string?[] actual, params string?[] expected) =>
        Assert.Equal(string.Join(" | ", expected.Select(n => n ?? "(none)")), string.Join(" | ", actual.Select(n => n ?? "(none)")));
}
