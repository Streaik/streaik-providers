using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class Token360Provider : IStreamingImagesProvider
{
    private static readonly HashSet<string> ImageEditControls = new(StringComparer.OrdinalIgnoreCase) { "images", "mask" };

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageAsync(NativeOptionsPayload.Build(request, Id, Json, false, mediaOptions: true, legacyMetadata: true), headers, ct);

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => await ImageAsync(await EditPayloadAsync(request, false, ct), headers, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageStreamAsync(NativeOptionsPayload.Build(request, Id, Json, true, mediaOptions: true, legacyMetadata: true), false, headers, ct);

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var part in ImageStreamAsync(await EditPayloadAsync(request, true, ct), true, headers, ct)) yield return part;
    }

    private static async Task<Dictionary<string, JsonElement>> EditPayloadAsync(OpenAIImageEditRequest request, bool stream, CancellationToken ct)
    {
        var fields = NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);
        foreach (var name in fields.Keys.Where(ImageEditControls.Contains).ToArray()) fields.Remove(name);
        var images = new List<string>();
        foreach (var file in request.ImageFiles ?? []) images.Add(await CompatibleImageGeneration.DataImageAsync(file, ct));
        foreach (var image in request.Images ?? [])
            if (image.ImageUrl is { Length: > 0 } url) images.Add(url);
        if (images.Count == 0) throw new ProviderRequestException("An image file or URL is required for editing.");
        NativeMediaOptions.Set(fields, "images", images);
        var mask = request.MaskFile is { } fileMask ? await CompatibleImageGeneration.DataImageAsync(fileMask, ct) : request.Mask?.ImageUrl;
        if (mask is not null) NativeMediaOptions.Set(fields, "mask", mask);
        return fields;
    }

    private async Task<OpenAIImagesResponse> ImageAsync(Dictionary<string, JsonElement> payload, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var explicitUrl = StringField(payload, "response_format") == "url";
        if (!explicitUrl) NativeMediaOptions.Set(payload, "response_format", "b64_json");
        var key = ApiKey();
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Post, "images/generations", JsonContent.Create(payload, options: Json), "Bearer", key, headers, ct);
        using var delivery = CreateClient(Assets);
        return await ReadImagesAsync(response, payload, key, delivery, explicitUrl, ct);
    }

    private static async Task<OpenAIImagesResponse> ReadImagesAsync(HttpResponseMessage response, Dictionary<string, JsonElement> payload,
        string key, HttpClient delivery, bool explicitUrl, CancellationToken ct)
    {
        var native = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
        var result = CompatibleImageGeneration.ReadResult(native, Id, StringField(payload, "output_format") ?? "png", wrapProviderMetadata: true);
        if (!explicitUrl) await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
        return result;
    }

    private async IAsyncEnumerable<JsonElement> ImageStreamAsync(Dictionary<string, JsonElement> payload, bool edit,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        NativeMediaOptions.Set(payload, "response_format", "b64_json");
        var key = ApiKey();
        using var client = CreateClient();
        using var delivery = CreateClient(Assets);
        using var request = NativeHttp.Post("images/generations", payload, Bearer(key), headers, Json, "text/event-stream");
        using var response = await NativeHttp.SendAsync(client, request, ct);
        if (response.Content.Headers.ContentType?.MediaType == "application/json")
        {
            var result = await ReadImagesAsync(response, payload, key, delivery, false, ct);
            await foreach (var completed in CompatibleImageGeneration.CompleteBatchAsync(Task.FromResult(result), edit, ct)) yield return completed;
            yield break;
        }

        await foreach (var (eventName, data) in NativeHttp.ReadNamedSseAsync(response, ct))
        {
            using var json = JsonDocument.Parse(data);
            var frame = json.RootElement;
            var type = String(frame, "type") ?? eventName;
            var url = String(frame, "url");
            var outbound = ToObject(NativeMediaOptions.SafeMediaResult(frame, key, url is null ? [] : [url]));
            if (type is not null)
                outbound["type"] = edit && type.StartsWith("image_generation.", StringComparison.Ordinal) ? "image_edit." + type[17..] : type;
            if (url is not null)
            {
                if (string.IsNullOrWhiteSpace(String(frame, "b64_json")))
                {
                    var format = String(frame, "output_format") ?? StringField(payload, "output_format") ?? "png";
                    var (base64, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url, $"image/{(format == "jpg" ? "jpeg" : format)}", 20 * 1024 * 1024, ct);
                    outbound["b64_json"] = base64;
                    outbound["output_format"] = mime[6..];
                }
                outbound.Remove("url");
            }
            yield return JsonSerializer.SerializeToElement(outbound, Json);
            if (type == "error") yield break;
        }
    }

    private static string? StringField(Dictionary<string, JsonElement> fields, string name)
        => fields.GetValueOrDefault(name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
}
