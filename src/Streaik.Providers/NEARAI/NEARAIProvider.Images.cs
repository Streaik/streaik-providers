using System.Net.Http.Json;
using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.NEARAI;

internal sealed partial class NEARAIProvider
{
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
    { "model", "prompt", "n", "size", "response_format", "image", "image[]", "images", "mask", "stream", "partial_images" };

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ReadImagesAsync("images/generations", JsonContent.Create(ImageFields(request.Model, request.Prompt, request.N, request.Size,
            request.AdditionalProperties), options: Json), headers, ct);

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if ((request.ImageFiles?.Length ?? 0) + (request.Images?.Length ?? 0) == 0)
            throw new ProviderRequestException("NEAR AI image edits require at least one image.");
        var fields = ImageFields(request.Model, request.Prompt, request.N, request.Size, request.AdditionalProperties);
        using var form = new MultipartFormDataContent();
        foreach (var (name, value) in fields)
            form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
        foreach (var file in request.ImageFiles ?? []) AddFile(form, "image", file);
        foreach (var image in request.Images ?? []) AddDataImage(form, "image", image.ImageUrl);
        if (request.MaskFile is { } mask) AddFile(form, "mask", mask);
        if (request.Mask is { } reference) AddDataImage(form, "mask", reference.ImageUrl);
        return await ReadImagesAsync("images/edits", form, headers, ct);
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), edit: false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(EditImageAsync(request, headers, ct), edit: true, ct);

    private static Dictionary<string, JsonElement> ImageFields(string model, string prompt, int? n, string? size,
        IReadOnlyDictionary<string, JsonElement>? options)
    {
        if (string.IsNullOrWhiteSpace(prompt) || n is <= 0) throw new ProviderRequestException("NEAR AI requires an image prompt and a positive n when supplied.");
        var fields = Read(Id, options, ImageControls);
        Set(fields, "model", model);
        Set(fields, "prompt", prompt);
        Set(fields, "response_format", "b64_json");
        if (size is not null) Set(fields, "size", size);
        if (n is { } count) Set(fields, "n", count);
        return fields;
    }

    private async Task<OpenAIImagesResponse> ReadImagesAsync(string path, HttpContent content, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using (content)
        using (var client = CreateClient())
        {
            var key = ApiKey();
            using var upstream = await SendAsync(client, HttpMethod.Post, path, content, "Bearer", key, headers, ct);
            var raw = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
            var result = CompatibleImageGeneration.ReadResult(SafeResult(raw, key), Id, "png", wrapProviderMetadata: true);
            using var delivery = CreateClient(Assets);
            await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
            // Unknown upstream fields are surfaced only in the provider-scoped metadata.
            result.AdditionalProperties = new() { ["providerMetadata"] = result.AdditionalProperties!["providerMetadata"] };
            return result;
        }
    }
}
