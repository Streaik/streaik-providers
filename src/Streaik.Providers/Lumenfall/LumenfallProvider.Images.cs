using System.Net.Http.Json;
using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class LumenfallProvider
{
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "n", "size", "image", "image[]", "image_url", "images", "mask", "mask_url", "stream", "partial_images" };

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => GenerateAsync(request, false, headers, ct);

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => EditAsync(request, false, headers, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateAsync(request, true, headers, ct), edit: false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(EditAsync(request, true, headers, ct), edit: true, ct);

    private Task<OpenAIImagesResponse> GenerateAsync(OpenAIImageGenerationRequest request, bool inline, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = ImageFields(request, request.AdditionalProperties, request.Model, request.Prompt, request.N, request.Size);
        return ImageBatchAsync("images/generations", fields, JsonContent.Create(fields, options: Json), inline, headers, ct);
    }

    private Task<OpenAIImagesResponse> EditAsync(OpenAIImageEditRequest request, bool inline, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = ImageFields(request, request.AdditionalProperties, request.Model, request.Prompt, request.N, request.Size);
        return ImageBatchAsync("images/edits", fields, EditContent(request, fields), inline, headers, ct);
    }

    private static Dictionary<string, JsonElement> ImageFields<T>(T request, Dictionary<string, JsonElement>? options, string model, string prompt, int? count, string? size)
    {
        var fields = Read(Id, options, ImageControls, legacyMetadata: true);
        var source = JsonSerializer.SerializeToElement(request, Json);
        foreach (var property in Json.GetTypeInfo(typeof(T)).Properties)
            if (!property.IsExtensionData && !ImageControls.Contains(property.Name) && source.TryGetProperty(property.Name, out var value))
                Set(fields, property.Name, value);
        Set(fields, "model", model);
        Set(fields, "prompt", prompt);
        if (count.HasValue) Set(fields, "n", count.Value);
        if (!string.IsNullOrWhiteSpace(size)) Set(fields, "size", size);
        if (!fields.Keys.Any(name => name.Equals("response_format", StringComparison.OrdinalIgnoreCase))) Set(fields, "response_format", "b64_json");
        return fields;
    }

    private static HttpContent EditContent(OpenAIImageEditRequest request, Dictionary<string, JsonElement> fields)
    {
        var references = request.Images ?? [];
        if (request.ImageFiles is not { Length: > 0 } && request.MaskFile is null
            && !references.Any(IsInline) && !IsInline(request.Mask))
        {
            if (references.Length > 0) Set(fields, "images", references);
            if (request.Mask is { } mask) Set(fields, "mask", mask);
            return JsonContent.Create(fields, options: Json);
        }

        var form = new MultipartFormDataContent();
        try
        {
            AddNativeParts(form, fields);
            var imageField = (request.ImageFiles?.Length ?? 0) + references.Count(IsInline) > 1 ? "image[]" : "image";
            foreach (var file in request.ImageFiles ?? []) AddFile(form, imageField, file);
            foreach (var image in references.Where(IsInline)) AddDataImage(form, imageField, image.ImageUrl);
            var remote = references.Where(image => !IsInline(image)).ToArray();
            if (remote.Length > 0) AddNativePart(form, "images", JsonSerializer.SerializeToElement(remote, Json));
            if (request.MaskFile is { } upload) AddFile(form, "mask", upload);
            else if (IsInline(request.Mask)) AddDataImage(form, "mask", request.Mask!.ImageUrl);
            else if (request.Mask is { } mask) AddNativePart(form, "mask", JsonSerializer.SerializeToElement(mask, Json));
            return form;
        }
        catch { form.Dispose(); throw; }
    }

    private static bool IsInline(OpenAIImageReference? image) => image?.ImageUrl?.StartsWith("data:", StringComparison.OrdinalIgnoreCase) == true;

    private async Task<OpenAIImagesResponse> ImageBatchAsync(string path, Dictionary<string, JsonElement> fields, HttpContent content,
        bool inline, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using (content)
        using (var client = CreateClient())
        {
            var key = ApiKey();
            var body = await JsonAsync<JsonElement>(client, HttpMethod.Post, path, content, "Bearer", key, headers, ct);
            var result = CompatibleImageGeneration.ReadResult(SafeResult(body, key), Id, Field("output_format") ?? "png", wrapProviderMetadata: true);
            if (result.Usage is { } usage)
            {
                usage.InputTokens ??= Integer(Property(body, "usage"), "prompt_tokens");
                usage.OutputTokens ??= Integer(Property(body, "usage"), "completion_tokens");
            }
            if (inline || Field("response_format") != "url") await InlineImagesAsync(result, ct);
            return result;
        }

        string? Field(string name) => fields.FirstOrDefault(entry => entry.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value is
            { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    }

    internal async Task InlineImagesAsync(OpenAIImagesResponse result, CancellationToken ct)
    {
        using var delivery = CreateClient(Assets);
        await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
    }

    private static void AddNativeParts(MultipartFormDataContent form, Dictionary<string, JsonElement> fields)
    {
        foreach (var (name, value) in fields) AddNativePart(form, name, value);
    }

    private static void AddNativePart(MultipartFormDataContent form, string name, JsonElement value)
        => form.Add(value.ValueKind == JsonValueKind.String ? new StringContent(value.GetString()!)
            : new StringContent(value.GetRawText(), System.Text.Encoding.UTF8, "application/json"), name);
}
