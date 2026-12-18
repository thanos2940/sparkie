using System.Net;
using System.Text;

namespace Sparkie.Core.Tests.Fakes;

/// <summary>Stands in for Govee's cloud: answers each request from <see cref="Respond"/> and records what was asked.</summary>
public sealed class FakeGoveeCloud : HttpMessageHandler
{
    /// <summary>A reply from the current API listing <paramref name="devices"/> (device id, model, name).</summary>
    public static string DevicesJson(params (string Device, string Sku, string Name)[] devices) =>
        "{\"code\":200,\"message\":\"success\",\"data\":[" +
        string.Join(",", devices.Select(d =>
            $"{{\"sku\":\"{d.Sku}\",\"device\":\"{d.Device}\",\"deviceName\":\"{d.Name}\",\"type\":\"devices.types.light\",\"capabilities\":[]}}")) +
        "]}";

    public Func<Uri, (HttpStatusCode Status, string Body)> Respond { get; set; } = _ => (HttpStatusCode.OK, DevicesJson());

    public Func<Uri, CancellationToken, Task<(HttpStatusCode Status, string Body)>>? RespondAsync { get; set; }

    public List<(Uri Uri, string? Key)> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var key = request.Headers.TryGetValues("Govee-API-Key", out var values) ? values.FirstOrDefault() : null;
        lock (Requests)
        {
            Requests.Add((request.RequestUri!, key));
        }

        var (status, body) = RespondAsync is not null
            ? await RespondAsync(request.RequestUri!, cancellationToken).ConfigureAwait(false)
            : Respond(request.RequestUri!);
        return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
