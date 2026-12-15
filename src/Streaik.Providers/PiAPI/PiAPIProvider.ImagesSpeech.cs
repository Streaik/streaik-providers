using System.Buffers.Text;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class PiAPIProvider
{
    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => MakeImagesAsync(request.Model, "txt2img", ImageInput(request.Prompt, request.Size, request.N), request.AdditionalProperties,
            request.Size, request.OutputFormat, request.Background, request.Quality, headers, ct);

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var input = ImageInput(request.Prompt, request.Size, request.N);
        var references = new List<string>();
        var remaining = ImageLimit;
        foreach (var reference in request.Images ?? []) references.Add(ImageReference(reference, ref remaining));
        foreach (var file in request.ImageFiles ?? [])
        {
            var data = await UploadDataAsync(file, remaining, ct);
            references.Add(ImageReference(new() { ImageUrl = data }, ref remaining));
        }
        if (references.Count > 0) NativeMediaOptions.Set(input, "image_urls", references);
        if (request.Mask is { } mask) NativeMediaOptions.Set(input, "mask", ImageReference(mask, ref remaining));
        if (request.MaskFile is { } maskFile) NativeMediaOptions.Set(input, "mask",
            ImageReference(new() { ImageUrl = await UploadDataAsync(maskFile, remaining, ct) }, ref remaining));
        return await MakeImagesAsync(request.Model, "img2img", input, request.AdditionalProperties,
            request.Size, request.OutputFormat, request.Background, request.Quality, headers, ct);
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await GenerateImageAsync(request, headers, ct);
        foreach (var image in result.Data!) yield return NativeMediaOptions.CompletedImage(result, edit: false, image.B64Json!);
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await EditImageAsync(request, headers, ct);
        foreach (var image in result.Data!) yield return NativeMediaOptions.CompletedImage(result, edit: true, image.B64Json!);
    }

    private async Task<OpenAIImagesResponse> MakeImagesAsync(string model, string taskType, Dictionary<string, JsonElement> input,
        IReadOnlyDictionary<string, JsonElement>? options, string? size, string? format, string? background, string? quality,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        var payload = TaskPayload(model, taskType, input, options);
        // The shared Vercel bridge provides seed and aspectRatio as extension fields.
        foreach (var field in new[] { "seed", "aspect_ratio" })
            if (Take(payload, field, out var value)) input.TryAdd(field, value);
        NativeMediaOptions.Set(payload, "input", input);
        var (create, final) = await WaitAsync(payload, key, headers, ct);
        using var delivery = CreateClient(Assets);
        var data = new List<OpenAIImageData>();
        var remaining = ImageLimit;
        string? actualFormat = null;
        var fallback = format?.ToLowerInvariant() switch { "jpeg" or "jpg" => "image/jpeg", "webp" => "image/webp", _ => "image/png" };
        foreach (var output in Outputs(final.Raw, ImageOutputs))
        {
            var asset = await ReadAssetAsync(delivery, output, fallback, remaining, ct);
            remaining -= asset.Length;
            actualFormat ??= asset.Mime["image/".Length..];
            data.Add(new() { B64Json = asset.Data });
        }
        if (data.Count == 0) throw new JsonException("PiAPI completed without images.");
        return new() { Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Data = data, Size = size, Background = background,
            OutputFormat = actualFormat, Quality = quality,
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(Metadata(create, final, key), Json) } };
    }

    private static Dictionary<string, JsonElement> ImageInput(string prompt, string? size, int? count)
    {
        if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("PiAPI requires an image prompt.");
        var input = new Dictionary<string, JsonElement>();
        NativeMediaOptions.Set(input, "prompt", prompt);
        SetIf(input, "batch_size", count);
        if (!string.IsNullOrWhiteSpace(size))
        {
            var dimensions = size.Split(['x', 'X'], StringSplitOptions.TrimEntries);
            if (dimensions.Length == 2 && int.TryParse(dimensions[0], out var width) && width > 0 && int.TryParse(dimensions[1], out var height) && height > 0)
            {
                NativeMediaOptions.Set(input, "width", width);
                NativeMediaOptions.Set(input, "height", height);
            }
            else NativeMediaOptions.Set(input, "size", size);
        }
        return input;
    }

    private static async Task<string> UploadDataAsync(IFormFile file, int limit, CancellationToken ct)
    {
        if (!IsImageMime(file.ContentType)) throw new ProviderRequestException("PiAPI requires an image upload.", 415);
        if (file.Length > limit) throw new ProviderRequestException("PiAPI image input exceeds the inline size limit.", 413);
        await using var stream = file.OpenReadStream();
        return $"data:{file.ContentType};base64,{await BoundedBase64Async(stream, limit, ct)}";
    }

    private static bool IsImageMime(string? mime) => mime is { Length: > 6 } && mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
        && mime.AsSpan(6).IndexOfAnyExcept("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789.+-") < 0;

    private static string ImageReference(OpenAIImageReference reference, ref int remaining)
    {
        if (reference.FileId is not null || reference.ImageUrl is not { Length: > 0 } url)
            throw new ProviderRequestException("PiAPI requires an image URL or inline image, not a file ID.", 422);
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0) return url;
        var comma = url.IndexOf(',');
        if (!url.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || comma is < 13 or > 128
            || !url.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase) || !IsImageMime(url[5..(comma - 7)])
            || !Base64.IsValid(url.AsSpan(comma + 1), out var length) || length == 0)
            throw new ProviderRequestException("PiAPI requires an image URL or valid inline base64 image.", 422);
        remaining -= length;
        if (remaining < 0) throw new ProviderRequestException("PiAPI image inputs exceed the inline size limit.", 413);
        return url;
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("PiAPI requires speech input.");
        var key = ApiKey();
        var input = new Dictionary<string, JsonElement>();
        NativeMediaOptions.Set(input, "gen_text", request.Input);
        SetIf(input, "voice", request.Voice);
        SetIf(input, "output_format", request.ResponseFormat);
        SetIf(input, "speed", request.Speed);
        SetIf(input, "instructions", request.Instructions);
        var (create, final) = await WaitAsync(TaskPayload(request.Model, "zero-shot", input, request.AdditionalProperties), key, headers, ct);
        var output = Outputs(final.Raw, AudioOutputs).FirstOrDefault() ?? throw new JsonException("PiAPI completed without audio.");
        var fallback = request.ResponseFormat?.Trim().ToLowerInvariant() switch
        {
            "wav" => "audio/wav", "opus" => "audio/opus", "flac" => "audio/flac", "aac" => "audio/aac", "pcm" => "audio/pcm", _ => "audio/mpeg"
        };
        using var delivery = CreateClient(Assets);
        var asset = await ReadAssetAsync(delivery, output, fallback, AudioLimit, ct);
        var content = new ByteArrayContent(Convert.FromBase64String(asset.Data));
        content.Headers.ContentType = new(asset.Mime);
        return new SpeechProviderResponse(content, Metadata(create, final, key));
    }

    // PiAPI emits a completed audio file, which the gateway frames as SSE when requested.
    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);
}
