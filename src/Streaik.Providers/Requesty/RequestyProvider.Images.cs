using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Requesty;

internal sealed partial class RequestyProvider : IImageProvider, IStreamingImagesProvider
{
    private static readonly HashSet<string> ImageOverrides = new(StringComparer.Ordinal) { "output_format", "quality", "background" };

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        using var delivery = CreateClient(Assets);
        return await CompatibleImageGeneration.GenerateInlineByDefaultAsync(client, delivery, Id, ApiKey(), request, headers, ct, scopedOverrides: ImageOverrides);
    }

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.ImageFiles is not { Length: > 0 } && request.Images is not { Length: > 0 })
            throw new ProviderRequestException("Requesty image edits require an input image.");
        var body = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true, scopedOverrides: ImageOverrides);
        body.Remove("images"); body.Remove("mask"); body.Remove("stream"); body.Remove("partial_images");
        foreach (var field in body.Keys.Where(key => key is "image" or "image[]" or "images[]").ToArray()) body.Remove(field);
        NativeMediaOptions.Set(body, "response_format", "b64_json");
        using var form = new MultipartFormDataContent();
        AddFields(form, ToObject(body));
        foreach (var file in request.ImageFiles ?? []) AddFile(form, "image[]", file);
        foreach (var image in request.Images ?? []) AddDataImage(form, "image[]", image.ImageUrl);
        if (request.MaskFile is { } mask) AddFile(form, "mask", mask);
        else if (request.Mask is { } reference) AddDataImage(form, "mask", reference.ImageUrl);
        var key = ApiKey();
        using var client = CreateClient();
        var raw = await JsonAsync<JsonElement>(client, HttpMethod.Post, "images/edits", form, "Bearer", key, headers, ct);
        var result = CompatibleImageGeneration.ReadResult(NativeMediaOptions.SafeResult(raw, key), Id, StringValue(body, "output_format") ?? "png", wrapProviderMetadata: true);
        using var delivery = CreateClient(Assets);
        await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
        return result;
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(EditImageAsync(request, headers, ct), true, ct);

    private static string? StringValue(IReadOnlyDictionary<string, JsonElement> body, string name)
        => body.GetValueOrDefault(name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
}
