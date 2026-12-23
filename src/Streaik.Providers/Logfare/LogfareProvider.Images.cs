using System.Net.Http.Json;
using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class LogfareProvider
{
    private static readonly HashSet<string> ImageFields = new(StringComparer.OrdinalIgnoreCase)
        { "stream", "partial_images", "response_format", "image", "image[]", "images", "images[]", "mask" };

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        using var client = CreateClient();
        using var delivery = CreateClient(Assets);
        return await CompatibleImageGeneration.GenerateInlineByDefaultAsync(client, delivery, Id, key, request, headers, ct);
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => EditAsync(request, headers, primitive: false, ct);

    internal Task<OpenAIImagesResponse> EditPrimitiveImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => EditAsync(request, headers, primitive: true, ct);

    private async Task<OpenAIImagesResponse> EditAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers,
        bool primitive, CancellationToken ct)
    {
        var key = ApiKey();
        var fields = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        var urls = !primitive && request.Stream != true
            && fields.GetValueOrDefault("response_format") is { ValueKind: JsonValueKind.String } format && format.GetString() == "url";
        foreach (var name in fields.Keys.Where(ImageFields.Contains).ToArray()) fields.Remove(name);
        NativeMediaOptions.Set(fields, "response_format", urls ? "url" : "b64_json");
        if (request.ImageFiles is not { Length: > 0 } && request.Images is not { Length: > 0 })
            throw new ProviderRequestException("Logfare image editing requires at least one source image.");

        using var client = CreateClient();
        JsonElement body;
        if (primitive || request.ImageFiles is { Length: > 0 } || request.MaskFile is not null)
        {
            if (!primitive && (request.Images is { Length: > 0 } || request.Mask is not null))
                throw new ProviderRequestException("Do not mix file uploads and JSON image references.");
            using var form = new MultipartFormDataContent();
            foreach (var (name, value) in fields)
                form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
            foreach (var file in request.ImageFiles ?? []) AddFile(form, "image[]", file);
            foreach (var image in request.Images ?? []) AddDataImage(form, "image", image.ImageUrl);
            if (request.MaskFile is { } maskFile) AddFile(form, "mask", maskFile);
            if (request.Mask is { } mask) AddDataImage(form, "mask", mask.ImageUrl);
            body = await JsonAsync<JsonElement>(client, HttpMethod.Post, "images/edits", form, "Bearer", key, headers, ct);
        }
        else
        {
            NativeMediaOptions.Set(fields, "images", request.Images);
            if (request.Mask is { } mask) NativeMediaOptions.Set(fields, "mask", mask);
            using var content = JsonContent.Create(fields, options: Json);
            body = await JsonAsync<JsonElement>(client, HttpMethod.Post, "images/edits", content, "Bearer", key, headers, ct);
        }

        var result = CompatibleImageGeneration.ReadResult(NativeMediaOptions.SafeResult(body, key), Id, request.OutputFormat ?? "png", wrapProviderMetadata: true);
        if (!urls)
        {
            using var delivery = CreateClient(Assets);
            await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
        }
        return result;
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), edit: false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(EditImageAsync(request, headers, ct), edit: true, ct);
}
