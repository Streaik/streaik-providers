using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class BytePlusProvider
{
    private const string ImagesPath = "images/generations";
    private const int ImageLimit = 20 * 1024 * 1024;
    private static readonly HashSet<string> ImageFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "size", "stream", "partial_images", "images", "mask", "n" };

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => RunImageAsync(ImagePayload(request.Model, request.Prompt, request.Size, request.AdditionalProperties), headers, ct);

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => await RunImageAsync(await EditPayloadAsync(request, ct), headers, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamImagesCoreAsync(ImagePayload(request.Model, request.Prompt, request.Size, request.AdditionalProperties), request.Model, false, headers, ct);

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var part in StreamImagesCoreAsync(await EditPayloadAsync(request, ct), request.Model, true, headers, ct)) yield return part;
    }

    private static Dictionary<string, object?> ImagePayload(string model, string prompt, string? size, Dictionary<string, JsonElement>? options)
    {
        if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("BytePlus image requests require a prompt.");
        var body = NativeMediaOptions.Read(Id, options, ImageFields).ToDictionary(pair => pair.Key, pair => (object?)pair.Value);
        body["model"] = model;
        body["prompt"] = prompt;
        if (!string.IsNullOrWhiteSpace(size)) body["size"] = size;
        body.TryAdd("response_format", "b64_json");
        return body;
    }

    private static async Task<Dictionary<string, object?>> EditPayloadAsync(OpenAIImageEditRequest request, CancellationToken ct)
    {
        var payload = ImagePayload(request.Model, request.Prompt, request.Size, request.AdditionalProperties);
        var inputs = new List<string>();
        if (request.Mask is not null || request.MaskFile is not null)
            throw new ProviderRequestException("BytePlus image edits do not support a mask.", 422);
        foreach (var reference in request.Images ?? [])
            inputs.Add(reference.ImageUrl is { Length: > 0 } url ? url : throw new ProviderRequestException("BytePlus image edits require image_url, not file_id.", 422));
        var max = request.Model.Contains("seededit", StringComparison.OrdinalIgnoreCase) ? 1
            : request.Model.Contains("seedream-5", StringComparison.OrdinalIgnoreCase) ? 10 : 14;
        if (inputs.Count + (request.ImageFiles?.Length ?? 0) > max)
            throw new ProviderRequestException($"This BytePlus model supports at most {max} reference images.", 422);
        var remaining = ImageLimit;
        foreach (var file in request.ImageFiles ?? [])
        {
            if (!file.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                throw new ProviderRequestException("BytePlus requires an image upload.", 415);
            if (file.Length > remaining) throw new ProviderRequestException("BytePlus image inputs exceed the size limit.", 413);
            await using var input = file.OpenReadStream();
            inputs.Add($"data:{file.ContentType};base64,{await BoundedBase64Async(input, remaining, ct)}");
            remaining -= (int)file.Length;
        }
        if (request.Model.Contains("seedream-3.0", StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("BytePlus Seedream 3.0 only supports text-to-image generation.", 422);
        if (inputs.Count > 0) payload["image"] = inputs.Count == 1 ? inputs[0] : inputs;
        else if (!payload.ContainsKey("image")) throw new ProviderRequestException("BytePlus image edits require a reference image.");
        return payload;
    }

    private async Task<OpenAIImagesResponse> RunImageAsync(Dictionary<string, object?> payload, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        var body = await NativeHttp.PostAsync<Dictionary<string, object?>, JsonElement>(client, ImagesPath, payload, ChatAuth(), headers, Json, ct);
        return CompatibleImageGeneration.ReadResult(body, Id, "jpeg");
    }

    private async IAsyncEnumerable<JsonElement> StreamImagesCoreAsync(Dictionary<string, object?> payload, string model, bool edit,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var delivery = CreateClient(Delivery);
        if (!model.Contains("seedream", StringComparison.OrdinalIgnoreCase) || model.Contains("seedream-3.0", StringComparison.OrdinalIgnoreCase))
        {
            yield return await CompatibleImageGeneration.CompleteAsStreamAsync(delivery, await RunImageAsync(payload, headers, ct), edit, ct);
            yield break;
        }

        using var client = CreateClient();
        payload["stream"] = true;
        JsonElement? pending = null;
        await foreach (var part in NativeHttp.StreamAsync<Dictionary<string, object?>, JsonElement>(client, ImagesPath, payload,
            ChatAuth(), headers, Json, evt => String(evt, "type") == "image_generation.completed", ct))
        {
            var type = String(part, "type");
            if (type is "error" or "image_generation.partial_failed" || Property(part, "error").ValueKind == JsonValueKind.Object)
                throw new JsonException(String(Property(part, "error"), "message") ?? "BytePlus image generation failed.");
            if (type == "image_generation.partial_succeeded")
            {
                if (pending is { } previous) yield return await ImageEventAsync(delivery, previous, null, edit, ct);
                pending = part;
            }
            else if (type == "image_generation.completed" && pending is { } last)
            {
                yield return await ImageEventAsync(delivery, last, part, edit, ct);
                yield break;
            }
        }
        if (pending is not { } image) throw new JsonException("BytePlus returned no streamed images.");
        yield return await ImageEventAsync(delivery, image, null, edit, ct);
    }

    private static async Task<JsonElement> ImageEventAsync(HttpClient delivery, JsonElement part, JsonElement? terminal, bool edit, CancellationToken ct)
    {
        var data = String(part, "b64_json");
        var format = String(part, "output_format") ?? "jpeg";
        if (string.IsNullOrWhiteSpace(data) && String(part, "url") is { Length: > 0 } url)
        {
            var output = await PublicMediaDelivery.DownloadAsync(delivery, url, $"image/{format}", ImageLimit, ct);
            data = output.Data;
            format = output.Mime[6..];
        }
        if (string.IsNullOrWhiteSpace(data)) throw new JsonException("BytePlus returned an empty image event.");
        var raw = ToObject(part);
        raw.Remove("b64_json");
        raw.Remove("url");
        if (terminal is { } final) raw["terminal"] = Copy(final);
        var usage = terminal is { } evt ? Property(evt, "usage") : default;
        return NativeMediaOptions.CompletedImage(new()
        {
            Created = Property(part, "created") is { ValueKind: JsonValueKind.Number } created && created.TryGetInt64(out var timestamp)
                ? timestamp : DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Data = [new() { B64Json = data }], Size = String(part, "size"), OutputFormat = format,
            Usage = usage.ValueKind == JsonValueKind.Object ? usage.Deserialize<OpenAIImageUsage>(Json) : null,
            AdditionalProperties = NativeMediaOptions.Metadata("providerMetadata", NativeMediaOptions.Metadata(Id, raw))
        }, edit);
    }
}
