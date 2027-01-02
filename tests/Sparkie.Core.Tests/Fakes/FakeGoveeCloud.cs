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

    /// <summary>A reply from POST /router/api/v1/device/scenes.</summary>
    public static string DeviceScenesJson(string sku, string device, params (string Name, int Id, int? ParamId)[] scenes) =>
        $"{{\"requestId\":\"req-scenes\",\"msg\":\"success\",\"code\":200,\"payload\":{{\"sku\":\"{sku}\",\"device\":\"{device}\",\"capabilities\":[{{\"type\":\"devices.capabilities.dynamic_scene\",\"instance\":\"lightScene\",\"parameters\":{{\"dataType\":\"ENUM\",\"options\":[{string.Join(",", scenes.Select(s => s.ParamId.HasValue ? $"{{\"name\":\"{s.Name}\",\"value\":{{\"paramId\":{s.ParamId.Value},\"id\":{s.Id}}}}}" : $"{{\"name\":\"{s.Name}\",\"value\":{s.Id}}}")) }]}}}}]}}}}";

    /// <summary>A reply from POST /router/api/v1/device/diy-scenes.</summary>
    public static string DeviceDiyScenesJson(string sku, string device, params (string Name, int Id)[] scenes) =>
        $"{{\"requestId\":\"req-diy\",\"msg\":\"success\",\"code\":200,\"payload\":{{\"sku\":\"{sku}\",\"device\":\"{device}\",\"capabilities\":[{{\"type\":\"devices.capabilities.dynamic_scene\",\"instance\":\"diyScene\",\"parameters\":{{\"dataType\":\"ENUM\",\"options\":[{string.Join(",", scenes.Select(s => $"{{\"name\":\"{s.Name}\",\"value\":{s.Id}}}")) }]}}}}]}}}}";

    /// <summary>A successful reply from POST /router/api/v1/device/control.</summary>
    public static string ControlSuccessJson() =>
        """{"requestId":"req-ctrl","msg":"success","code":200,"capability":{"type":"devices.capabilities.dynamic_scene","instance":"lightScene","state":{"status":"success"}}}""";

    public Func<Uri, (HttpStatusCode Status, string Body)> Respond { get; set; } = _ => (HttpStatusCode.OK, DevicesJson());

    public Func<Uri, CancellationToken, Task<(HttpStatusCode Status, string Body)>>? RespondAsync { get; set; }

    public Func<HttpMethod, Uri, string?, (HttpStatusCode Status, string Body)>? RespondRequest { get; set; }

    public Func<HttpMethod, Uri, string?, CancellationToken, Task<(HttpStatusCode Status, string Body)>>? RespondRequestAsync { get; set; }

    public List<(Uri Uri, string? Key)> Requests { get; } = [];

    public List<(HttpMethod Method, Uri Uri, string? Key, string? Body)> DetailedRequests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var key = request.Headers.TryGetValues("Govee-API-Key", out var values) ? values.FirstOrDefault() : null;
        var requestBody = request.Content is not null
            ? await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
            : null;
        lock (Requests)
        {
            Requests.Add((request.RequestUri!, key));
            DetailedRequests.Add((request.Method, request.RequestUri!, key, requestBody));
        }

        var (status, body) = RespondRequestAsync is not null
            ? await RespondRequestAsync(request.Method, request.RequestUri!, requestBody, cancellationToken).ConfigureAwait(false)
            : RespondRequest is not null
                ? RespondRequest(request.Method, request.RequestUri!, requestBody)
                : RespondAsync is not null
                    ? await RespondAsync(request.RequestUri!, cancellationToken).ConfigureAwait(false)
                    : Respond(request.RequestUri!);
        return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
