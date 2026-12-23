using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class VeniceProvider
{
    private static void TranscriptFields(Dictionary<string, JsonElement> fields)
    {
        var timestamps = fields.Remove("timestamp_granularities") | fields.Remove("timestamp_granularities[]");
        var format = fields.GetValueOrDefault("response_format");
        var name = format.ValueKind == JsonValueKind.String ? format.GetString() : null;
        if (timestamps || name == "verbose_json") Set(fields, "timestamps", true);
        Set(fields, "response_format", name == "text" ? "text" : "json");
    }

    private static IEnumerable<JsonElement> TranscriptSegments(JsonElement body)
    {
        var native = Property(Property(body, "timestamps"), "segment");
        return Array(native.ValueKind == JsonValueKind.Array ? native : Property(body, "segments"));
    }

    private static string? TranscriptText(JsonElement body)
        => TranscriptSegments(body).Select(segment => String(segment, "text")).Where(text => !string.IsNullOrWhiteSpace(text)).ToArray() is { Length: > 0 } pieces
            ? string.Join(" ", pieces) : null;

    public override async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var response = await base.TranscribeNativeAsync(model, request, headers, ct);
        if (request["response_format"] != "verbose_json" || request["stream"] == "true") return response;
        using (response)
        {
            var raw = SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), ApiKey());
            var body = ToObject(raw);
            body["text"] ??= TranscriptText(raw) ?? "";
            body["task"] ??= "transcribe";
            body["segments"] ??= JsonSerializer.SerializeToNode(TranscriptSegments(raw).Select((item, i) => new
            {
                id = i, start = Property(item, "start"), end = Property(item, "end"), text = String(item, "text") ?? ""
            }).Where(item => item.start.ValueKind == JsonValueKind.Number && item.end.ValueKind == JsonValueKind.Number), Json);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(body, options: Json) };
        }
    }
}
