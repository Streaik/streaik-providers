using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class AimlProvider
{
    private const int ImageLimit = 20 * 1024 * 1024;
    private const string ReferenceImageModel = "klingai/image-o1";

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => GenerateAsync(request, null, headers, ct);

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Model != ReferenceImageModel || request.Mask is not null || request.MaskFile is not null)
            throw new ProviderRequestException("AIML supports reference images with klingai/image-o1, without a mask.", 422);
        var references = new List<string>();
        foreach (var reference in request.Images ?? [])
            references.Add(reference.ImageUrl ?? throw new ProviderRequestException("AIML requires an image URL or inline image."));
        foreach (var file in request.ImageFiles ?? [])
        {
            await using var stream = file.OpenReadStream();
            references.Add($"data:{file.ContentType};base64,{await BoundedBase64Async(stream, ImageLimit, ct)}");
        }
        if (references.Count == 0) throw new ProviderRequestException("AIML requires reference images.");
        return await GenerateAsync(new OpenAIImageGenerationRequest { Model = request.Model, Prompt = request.Prompt, N = request.N,
            Size = request.Size, Quality = request.Quality, OutputFormat = request.OutputFormat, AdditionalProperties = request.AdditionalProperties },
            references, headers, ct);
    }

    private async Task<OpenAIImagesResponse> GenerateAsync(OpenAIImageGenerationRequest request, List<string>? references,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var native = Native(request.AdditionalProperties, "model", "prompt", "n", "stream", "partial_images");
        var model = request.Model;
        var providerNamespace = model.StartsWith("openai/", StringComparison.OrdinalIgnoreCase) ? "openai"
            : model.StartsWith("hunyuan/", StringComparison.OrdinalIgnoreCase) ? "hunyuan" : null;
        foreach (var name in new[] { "openai", "hunyuan" })
        {
            if (!native.Remove(name, out var fields) || fields.ValueKind == JsonValueKind.Null) continue;
            if (fields.ValueKind != JsonValueKind.Object) throw new ProviderRequestException($"AIML {name} options must be an object.");
            if (name != providerNamespace) continue;
            foreach (var field in Native(fields.EnumerateObject().ToDictionary(p => p.Name, p => p.Value), "model", "prompt", "stream", "partial_images"))
                native.TryAdd(field.Key, field.Value);
        }
        Set(native, "model", model);
        Set(native, "prompt", request.Prompt);
        var size = request.Size?.Split('x');
        if (size is { Length: 2 } && int.TryParse(size[0], out var width) && width > 0 && int.TryParse(size[1], out var height) && height > 0
            && (providerNamespace is not null || model == "hunyuan/hunyuan-image-v3-text-to-image"))
            Set(native, "image_size", new { width, height });

        // AIML's image models use different native parameter names and output switches.
        WhenSet(native, model == "x-ai/grok-2-image" ? "n" : "num_images", model == "reve/create-image" ? null : request.N);
        if (model is ReferenceImageModel or "reve/create-image")
        {
            WhenSet(native, "image_urls", references);
            if (model == "reve/create-image") Set(native, "convert_base64_to_url", false);
        }
        else if (model == "hunyuan/hunyuan-image-v3-text-to-image") Set(native, "sync_mode", true);
        else if (providerNamespace == "openai") Set(native, "output_format", request.OutputFormat ?? "png");
        else Set(native, "response_format", request.ResponseFormat ?? "b64_json");
        WhenSet(native, "quality", request.Quality);

        var key = ApiKey();
        using var client = CreateClient();
        var (raw, _) = await NativeHttp.PostJsonAsync(client, "v1/images/generations", native, Bearer(key), headers, Json, ct);
        var result = new List<OpenAIImageData>();
        var urls = new List<string>();
        string? outputFormat = String(raw, "output_format") ?? request.OutputFormat;
        foreach (var item in Array(Property(raw, "data")))
        {
            var data = String(item, "b64_json");
            if (data is null && String(item, "url") is { Length: > 0 } url)
            {
                urls.Add(url);
                var (download, mime) = await DownloadAsync(url, "image/png", ImageLimit, ct);
                data = download;
                if (mime.StartsWith("image/", StringComparison.Ordinal)) outputFormat ??= mime[6..];
            }
            if (string.IsNullOrEmpty(data)) throw new JsonException("AIML returned an image without data.");
            result.Add(new() { B64Json = data, RevisedPrompt = String(item, "revised_prompt") });
        }
        if (result.Count == 0) throw new JsonException("AIML did not return images.");
        var safe = SafeBody(raw, key, urls);
        return new() { Created = ProviderModelJson.ReadCreated(raw) ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Data = result,
            Size = String(raw, "size") ?? request.Size, OutputFormat = outputFormat,
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(MediaMetadata(safe), Json) } };
    }
}
