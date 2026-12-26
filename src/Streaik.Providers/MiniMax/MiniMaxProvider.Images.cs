using System.Buffers.Text;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class MiniMaxProvider : IStreamingImagesProvider
{
    private const int ImageLimit = 64 * 1024 * 1024;
    private static readonly HashSet<string> ImageFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "stream", "partial_images", "images", "image", "mask" };

    private static bool IsH3Image(string model) => model is "MiniMax-H3-Image" or "MiniMax-H3-Image-Highspeed";

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageAsync(ImagePayload(request.Model, request.Prompt, request.Size, request.N, request.OutputFormat,
            request.ResponseFormat, request.AdditionalProperties, false), false, headers, ct);

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => await ImageAsync(await EditPayloadAsync(request, false, ct), true, headers, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageEventsAsync(ImagePayload(request.Model, request.Prompt, request.Size, request.N, request.OutputFormat,
            request.ResponseFormat, request.AdditionalProperties, true), false, headers, ct);

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var item in ImageEventsAsync(await EditPayloadAsync(request, true, ct), true, headers, ct))
            yield return item;
    }

    private static JsonObject ImagePayload(string model, string prompt, string? size, int? count, string? format, string? responseFormat,
        IReadOnlyDictionary<string, JsonElement>? options, bool stream)
    {
        if (!IsH3Image(model)) throw new ProviderRequestException("Unsupported MiniMax image model.");
        if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("An image prompt is required.");
        var payload = ToObject(NativeMediaOptions.Read(Id, options, ImageFields));
        payload["model"] = model;
        payload["prompt"] = prompt;
        payload["stream"] = stream;
        if (stream) payload["response_format"] = "url";
        else if (responseFormat is not null) payload["response_format"] = responseFormat;
        if (count is not null) payload["n"] = count.Value;
        if (size is not null) payload["size"] = size;
        if (format is not null) payload["output_format"] = format;
        return payload;
    }

    private static async Task<JsonObject> EditPayloadAsync(OpenAIImageEditRequest request, bool stream, CancellationToken ct)
    {
        if (request.MaskFile is not null || request.Mask is not null) throw new ProviderRequestException("MiniMax H3 image edits do not support masks.");
        var payload = ImagePayload(request.Model, request.Prompt, request.Size, request.N, request.OutputFormat,
            request.AdditionalProperties?.GetValueOrDefault("response_format") is { ValueKind: JsonValueKind.String } format ? format.GetString() : null,
            request.AdditionalProperties, stream);
        var images = new JsonArray();
        foreach (var file in request.ImageFiles ?? []) images.Add(new JsonObject { ["image_url"] = await CompatibleImageGeneration.DataImageAsync(file, ct) });
        foreach (var reference in request.Images ?? [])
        {
            var url = reference.ImageUrl ?? (reference.FileId is { Length: > 0 } id ? "mm_file://" + id : null);
            if (string.IsNullOrWhiteSpace(url)) throw new ProviderRequestException("MiniMax image edits require a reference image.");
            images.Add(new JsonObject { ["image_url"] = url });
        }
        if (images.Count is < 1 or > 16) throw new ProviderRequestException("MiniMax image edits require 1 to 16 reference images.");
        payload["images"] = images;
        return payload;
    }

    private async Task<OpenAIImagesResponse> ImageAsync(JsonObject payload, bool edit, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        client.Timeout = TimeSpan.FromMinutes(11);
        var key = ApiKey();
        var (raw, _) = await NativeHttp.PostJsonAsync(client, ImagePath(edit), payload, Bearer(key), headers, Json, ct);
        using var delivery = CreateClient(Assets);
        var urls = payload["response_format"]?.GetValue<string>() == "url";
        var format = String(raw, "output_format") ?? "jpeg";
        var images = new List<OpenAIImageData>();
        var items = Array(Property(raw, "data")).ToArray();
        var remaining = ImageLimit;
        foreach (var item in items)
        {
            if (Property(item, "error").ValueKind == JsonValueKind.Object) continue;
            var image = new OpenAIImageData { RevisedPrompt = ProviderErrorText.Sanitize(String(item, "revised_prompt"), [key]) };
            if (urls && String(item, "url") is { } url && !url.Contains(key, StringComparison.Ordinal))
            {
#pragma warning disable CS0618 // The existing client contract explicitly requested URLs.
                image.Url = PublicMediaDelivery.RequirePublicHttpsUri(url).AbsoluteUri;
#pragma warning restore CS0618
            }
            else
            {
                var (data, length) = await InlineImageAsync(delivery, item, format, key, remaining, ct);
                remaining -= length;
                image.B64Json = data;
            }
            images.Add(image);
        }
        if (images.Count == 0) throw new JsonException("MiniMax returned no images.");
        var safe = SafeMediaResult(raw, key, items.SelectMany(item => new[] { String(item, "url"), String(item, "b64_json") }).OfType<string>());
        return new() { Created = ProviderModelJson.ReadCreated(raw) ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Data = images, OutputFormat = format,
            Usage = Property(raw, "usage") is { ValueKind: JsonValueKind.Object } usage ? usage.Deserialize<OpenAIImageUsage>(Json) : null,
            AdditionalProperties = Metadata("providerMetadata", Metadata(Id, safe)) };
    }

    private async IAsyncEnumerable<JsonElement> ImageEventsAsync(JsonObject payload, bool edit, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(11));
        var token = deadline.Token;
        using var client = CreateClient();
        client.Timeout = TimeSpan.FromMinutes(11);
        using var delivery = CreateClient(Assets);
        var key = ApiKey();
        using var response = await SendAsync(client, HttpMethod.Post, ImagePath(edit), JsonContent.Create(payload, options: Json), "Bearer", key, headers, token);
        var prefix = edit ? "image_edit." : "image_generation.";
        var sizes = new List<string?>();
        var remaining = ImageLimit;
        await foreach (var item in NativeHttp.ReadSseAsync<JsonElement>(response, Json, value => String(value, "type") is "error" ||
            String(value, "type") == prefix + "completed", token))
        {
            var type = String(item, "type");
            var safe = SafeResult(item, key, String(item, "url"));
            if (type == prefix + "partial_succeeded")
            {
                var (data, length) = await InlineImageAsync(delivery, item, String(item, "output_format") ?? "jpeg", key, remaining, token);
                remaining -= length;
                sizes.Add(String(item, "size"));
                var frame = ToObject(safe);
                frame.Remove("url");
                frame["type"] = prefix + "partial_image";
                frame["partial_image_index"] = Copy(Property(item, "image_index"));
                frame["b64_json"] = data;
                yield return JsonSerializer.SerializeToElement(frame, Json);
            }
            else if (type == prefix + "completed")
            {
                var frame = ToObject(safe);
                frame["providerMetadata"] = ToObject(Metadata(Id, new { completion = safe, sizes }));
                yield return JsonSerializer.SerializeToElement(frame, Json);
            }
            else if (type == prefix + "partial_failed" || type == "error") yield return safe;
        }
    }

    private static string ImagePath(bool edit) => edit ? "v1/images/edits" : "v1/images/generations";

    private static async Task<(string Data, int Length)> InlineImageAsync(HttpClient delivery, JsonElement item, string format,
        string key, int remaining, CancellationToken ct)
    {
        var data = String(item, "b64_json");
        if (data is null && String(item, "url") is { } url && !url.Contains(key, StringComparison.Ordinal))
            (data, _) = await PublicMediaDelivery.DownloadAsync(delivery, url, format switch
            { "webp" => "image/webp", "png" => "image/png", _ => "image/jpeg" }, remaining, ct);
        if (data is null || !Base64.IsValid(data, out var length) || length <= 0 || length > remaining)
            throw new JsonException("MiniMax returned invalid or oversized image data.");
        return (data, length);
    }

    private static void EnsureSuccess(JsonElement raw, string key)
    {
        var status = Property(raw, "base_resp");
        if (Property(status, "status_code") is { ValueKind: JsonValueKind.Number } code && code.TryGetInt32(out var number) && number != 0)
            throw new UpstreamHttpException(System.Net.HttpStatusCode.BadGateway,
                ProviderErrorText.Sanitize(String(status, "status_msg"), [key]) ?? "MiniMax rejected the request.");
    }
}
