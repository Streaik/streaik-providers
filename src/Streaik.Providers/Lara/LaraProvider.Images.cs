using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.Lara;

internal sealed partial class LaraProvider
{
    private const int ImageLimit = 20 * 1024 * 1024;
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
        { "target", "q", "image", "images", "files", "image_url", "mask", "prompt", "action", "stream", "partial_images", "n", "size",
            "output_format", "response_format", "seed", "aspect_ratio", "aspectRatio", "token" };

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Lara translates an existing image; it does not generate images.", 422);

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var target = Target(request.Model);
        if ((request.Images?.Length ?? 0) + (request.ImageFiles?.Length ?? 0) != 1 || request.MaskFile is not null || request.Mask is not null || request.N is not (null or 1))
            throw new ProviderRequestException("Lara requires one input image, one output, and no mask.", 422);
        var payload = Read(Id, request.AdditionalProperties, ImageControls, legacyMetadata: true);
        if (string.IsNullOrWhiteSpace(StringOption(payload, "source"))) throw new ProviderRequestException("Lara image translation requires the native source language.");
        Alias(payload, "adaptTo", "adapt_to");
        Alias(payload, "noTrace", "no_trace");
        if (payload.Remove("imageModel", out var model))
            payload.TryAdd("model", model.ValueKind == JsonValueKind.String ? JsonSerializer.SerializeToElement(
                model.GetString()!.ToLowerInvariant() switch { "generativefast" => "generative_fast", var name => name }, Json) : model);
        Set(payload, "target", target);

        using var form = new MultipartFormDataContent();
        foreach (var (name, value) in payload)
            if (name != "no_trace") form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
        string inputMime;
        if (request.ImageFiles is [var file])
        {
            inputMime = file.ContentType.Split(';')[0].ToLowerInvariant();
            if (Format(inputMime) is null) throw new ProviderRequestException("Lara requires a PNG, JPEG, WebP, or GIF image.", 415);
            if (file.Length is <= 0 or > ImageLimit) throw new ProviderRequestException("Invalid Lara image upload size.", 413);
            AddFile(form, "image", file);
        }
        else
        {
            var inline = request.Images![0].ImageUrl;
            if (inline?.Length > ImageLimit / 3 * 4 + 128) throw new ProviderRequestException("Lara image exceeds the inline size limit.", 413);
            AddDataImage(form, "image", inline);
            inputMime = form.Last().Headers.ContentType?.MediaType ?? "image/png";
        }

        var access = Access();
        using var client = clients.CreateClient(Id);
        var token = await AuthenticateAsync(client, access, ct);
        using var message = new HttpRequestMessage(HttpMethod.Post, "v2/images/translate") { Content = form };
        NativeHttp.ApplyHeaders(message, headers);
        NativeHttp.Bearer(token)(message.Headers);
        ApplyNoTrace(message, payload.GetValueOrDefault("no_trace"));
        using var response = await NativeHttp.SendAsync(client, message, ct);
        var mime = response.Content.Headers.ContentType?.MediaType;
        var format = Format(mime is null or "application/octet-stream" ? inputMime : mime)
            ?? throw new JsonException("Lara returned an unsupported image format.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var image = await BoundedBase64Async(stream, ImageLimit, ct);
        var metadata = Safe(JsonSerializer.SerializeToElement(new { headers = NativeHttp.SafeResponseMetadataHeaders(response) }, Json), access, token);
        return new() { Created = clock.GetUtcNow().ToUnixTimeSeconds(), OutputFormat = format, Data = [new() { B64Json = image }],
            AdditionalProperties = NativeTextTask.Metadata(Id, metadata) };
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    { yield return CompletedImage(await EditImageAsync(request, headers, ct), edit: true); }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Lara translates an existing image; it does not generate images.", 422);

    private static string? Format(string? mime) => mime?.ToLowerInvariant() switch
    {
        "image/png" => "png", "image/jpeg" or "image/jpg" => "jpeg", "image/webp" => "webp", "image/gif" => "gif", _ => null
    };
}
