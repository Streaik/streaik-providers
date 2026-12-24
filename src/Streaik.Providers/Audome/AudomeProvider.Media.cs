using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class AudomeProvider
{
    private const int MediaLimit = 32 * 1024 * 1024;

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = ImageBody(request);
        return SendImageAsync("images/generations", JsonContent.Create(body, options: Json), body["response_format"]?.GetValue<string>() == "url", headers, ct);
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = ImageBody(request);
        body.Remove("images");
        var explicitUrl = body["response_format"]?.GetValue<string>() == "url";
        if (request.ImageFiles is { Length: > 0 } || request.MaskFile is not null)
        {
            if (request.Images is { Length: > 0 } || request.Mask is not null || body.ContainsKey("image"))
                throw new ProviderRequestException("Use either Audome multipart image uploads or JSON image references.", 422);
            var form = new MultipartFormDataContent();
            try
            {
                body.Remove("mask");
                AddFields(form, body);
                foreach (var file in request.ImageFiles ?? []) AddFile(form, request.ImageFiles?.Length == 1 ? "image" : "image[]", file);
                if (request.MaskFile is { } mask) AddFile(form, "mask", mask);
                return SendImageAsync("images/edits", form, explicitUrl, headers, ct);
            }
            catch { form.Dispose(); throw; }
        }
        if (request.Images is { Length: > 0 } images)
            body["image"] = new JsonArray(images.Select(image => (JsonNode?)JsonValue.Create(image.ImageUrl
                ?? throw new ProviderRequestException("Audome JSON image edits require URLs, not file IDs.", 422))).ToArray());
        if (request.Mask is { } reference) body["mask"] = reference.ImageUrl;
        if (body["image"] is null) throw new ProviderRequestException("Audome image edits require at least one source image.", 422);
        return SendImageAsync("images/edits", JsonContent.Create(body, options: Json), explicitUrl, headers, ct);
    }

    private static JsonObject ImageBody<T>(T request)
    {
        var body = ToObject(NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true));
        if (body["stream"] is JsonValue stream && stream.TryGetValue<bool>(out var enabled) && enabled)
            throw new ProviderRequestException("Audome uses batch image generation and editing.", 422);
        body.Remove("stream");
        body.Remove("partial_images");
        body["response_format"] ??= "b64_json";
        return body;
    }

    private async Task<OpenAIImagesResponse> SendImageAsync(string path, HttpContent content, bool urlDelivery,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using (content)
        using (var response = await SendMediaAsync(path, content, headers, ct))
        {
            var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
            var result = body.Deserialize<OpenAIImagesResponse>(Json) ?? throw new JsonException("Missing Audome image response.");
            using var delivery = CreateClient(Assets);
            var remaining = MediaLimit;
            foreach (var image in result.Data ?? [])
            {
#pragma warning disable CS0618
                if (image.Url is not { Length: > 0 } url) continue;
                if (urlDelivery) _ = PublicMediaDelivery.RequirePublicHttpsUri(url);
                else
                {
                    var (bytes, _) = await PublicMediaDelivery.DownloadBytesAsync(delivery, url, "image/png", remaining, ct);
                    remaining -= bytes.Count;
                    image.B64Json = Convert.ToBase64String(bytes.AsSpan());
                    image.Url = null;
                }
#pragma warning restore CS0618
            }
            return ImageProviderUsage.Capture(result, NativeMediaOptions.SafeResult(body, ApiKey()), ChargeHeaders(response), Usage(body, response));
        }
    }

    Task<HttpResponseMessage> ISpeechProvider.SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        body.Remove("stream_format");
        return SpeakAsync(body, headers, ct);
    }

    public Task<HttpResponseMessage> SpeakNativeAsync(string model, JsonElement request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("Audome requires a JSON speech request.");
        var body = request.EnumerateObject().ToDictionary(field => field.Name, field => field.Value, StringComparer.Ordinal);
        NativeMediaOptions.Set(body, "model", model);
        return SpeakAsync(body, headers, ct);
    }

    private async Task<HttpResponseMessage> SpeakAsync(Dictionary<string, JsonElement> body,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var response = await SendMediaAsync("audio/speech", JsonContent.Create(body, options: Json), headers, ct);
        try
        {
            var metadata = ChargeHeaders(response);
            var raw = response.Content.Headers.ContentType?.MediaType == "application/json"
                ? await NativeHttp.ReadAsync<JsonElement>(response, Json, ct) : default;
            var usage = Usage(raw, response);
            var safe = raw.ValueKind == JsonValueKind.Object ? NativeMediaOptions.SafeResult(raw, ApiKey()) : (JsonElement?)null;
            var extensions = NativeMediaOptions.Metadata(Id, new { usage, headers = metadata, result = safe });
            AddGatewayCost(extensions, usage);
            var content = safe is { } json ? JsonContent.Create(json, options: Json) : response.Content;
            if (safe is null) response.Content = null;
            var result = new SpeechProviderResponse(content, extensions) { ResponseBody = safe, ResponseHeaders = metadata };
            foreach (var pair in metadata) result.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
            return result;
        }
        finally { response.Dispose(); }
    }

    internal async Task<(List<Dictionary<string, object>> Audio, JsonElement Result, JsonElement Usage)> GenerateAudioAsync(string model,
        string type, string prompt, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var path = type switch { "music" => "audio/music", "sfx" => "audio/sfx", _ => throw new ProviderRequestException("Unknown Audome audio capability.", 422) };
        var body = NativeMediaOptions.ReadScoped(Id, options, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "model", "prompt" });
        NativeMediaOptions.Set(body, "model", model);
        NativeMediaOptions.Set(body, "prompt", prompt);
        using var response = await SendMediaAsync(path, JsonContent.Create(body, options: Json), headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        using var assets = CreateClient(Assets);
        var remaining = MediaLimit;
        var audio = new List<Dictionary<string, object>>();
        foreach (var item in Array(Property(raw, "data")))
        {
            if (String(item, "url") is not { Length: > 0 } url) continue;
            var (bytes, mime) = await PublicMediaDelivery.DownloadBytesAsync(assets, url, "audio/mpeg", remaining, ct);
            remaining -= bytes.Count;
            audio.Add(new() { ["type"] = "audio", ["mimeType"] = mime, ["data"] = Convert.ToBase64String(bytes.AsSpan()) });
        }
        if (audio.Count == 0) throw new JsonException("Audome did not return an audio result.");
        return (audio, NativeMediaOptions.SafeResult(WithUsage(raw, response), ApiKey()), Usage(raw, response));
    }

    internal Task<HttpResponseMessage> TranscribeJsonAsync(string model, JsonElement request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = request.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
        if (!body.ContainsKey("audio_url") && !body.ContainsKey("input_audio"))
            throw new ProviderRequestException("Audome JSON transcription requires audio_url or input_audio.", 422);
        NativeMediaOptions.Set(body, "model", model);
        return SendMediaAsync("audio/transcriptions", JsonContent.Create(body, options: Json), headers, ct);
    }

    private async Task<HttpResponseMessage> SendMediaAsync(string path, HttpContent content,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
        Bearer(ApiKey())(request.Headers);
        NativeHttp.ApplyHeaders(request, headers);
        return await NativeHttp.SendAsync(client, request, ct);
    }

    internal static Dictionary<string, string> ChargeHeaders(HttpResponseMessage response)
    {
        var fields = NativeHttp.SafeResponseMetadataHeaders(response);
        foreach (var name in new[] { "x-audome-credits-charged", "x-audome-cost-usd", "x-audome-balance", "x-request-id", "idempotent-replayed", "x-audome-url" })
            if (response.Headers.TryGetValues(name, out var values) && values.FirstOrDefault() is { } value) fields[name] = value;
        return fields;
    }

    internal static JsonElement Usage(JsonElement body, HttpResponseMessage response)
    {
        var value = Property(body, "usage");
        var usage = value.ValueKind == JsonValueKind.Object ? ToObject(value) : new JsonObject();
        var headers = ChargeHeaders(response);
        CopyCharge("cost", "x-audome-cost-usd");
        CopyCharge("credits", "x-audome-credits-charged");
        CopyCharge("balance_credits", "x-audome-balance");
        return JsonSerializer.SerializeToElement(usage, Json);

        void CopyCharge(string field, string header)
        {
            if (usage[field] is null && decimal.TryParse(headers.GetValueOrDefault(header), NumberStyles.Float, CultureInfo.InvariantCulture, out var amount) && amount >= 0)
                usage[field] = amount;
        }
    }

    private static JsonElement WithUsage(JsonElement body, HttpResponseMessage response)
    {
        var usage = Usage(body, response);
        if (!usage.EnumerateObject().Any()) return body;
        var enriched = ToObject(body);
        enriched["usage"] = Copy(usage);
        return JsonSerializer.SerializeToElement(enriched, Json);
    }

    private static decimal? ReportedHeaderCost(HttpResponseMessage response)
        => Property(Usage(default, response), "cost") is { ValueKind: JsonValueKind.Number } cost && cost.TryGetDecimal(out var amount) ? amount : null;

    internal static void AddGatewayCost(Dictionary<string, JsonElement> metadata, JsonElement usage)
    {
        if (Property(usage, "cost") is { ValueKind: JsonValueKind.Number } cost && cost.TryGetDecimal(out var amount) && amount >= 0)
            metadata["gateway"] = JsonSerializer.SerializeToElement(new { cost = amount, currency = "USD" }, Json);
    }
}
