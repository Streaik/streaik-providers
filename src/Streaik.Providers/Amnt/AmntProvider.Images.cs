using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class AmntProvider
{
    private const int ImageLimit = 20 * 1024 * 1024;
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "image", "images", "mask", "n", "stream", "partial_images", "output_format", "response_format", "size", "seed", "aspectRatio", "aspect_ratio" };

    public Task<bool> IsImageModelAsync(string model, CancellationToken ct) => Task.FromResult(model is Svg or Vectorize);

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Model != Svg || string.IsNullOrWhiteSpace(request.Prompt))
            throw new ProviderRequestException("Amnt SVG generation requires the amnt-svg-1.1 model and a prompt.", 422);
        ValidateImage(request.N, request.Size, request.OutputFormat, request.AdditionalProperties);
        var body = NativeMediaOptions.Read(Id, request.AdditionalProperties, ImageControls);
        NativeMediaOptions.Set(body, "model", Svg);
        NativeMediaOptions.Set(body, "prompt", request.Prompt);
        return ImageAsync("api/v1/svg/generate", body, ct);
    }

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Model != Vectorize || (request.Images?.Length ?? 0) + (request.ImageFiles?.Length ?? 0) != 1
            || request.Mask is not null || request.MaskFile is not null)
            throw new ProviderRequestException("Amnt vectorization requires svg/vectorize, one image, and no mask.", 422);
        ValidateImage(request.N, request.Size, request.OutputFormat, request.AdditionalProperties);
        var body = NativeMediaOptions.Read(Id, request.AdditionalProperties, ImageControls);
        var image = request.Images is [var reference] && reference.FileId is null ? reference.ImageUrl
            : request.ImageFiles is [var file] ? await CompatibleImageGeneration.DataImageAsync(file, ct) : null;
        if (image is null || !(image.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)
            || Uri.TryCreate(image, UriKind.Absolute, out var remote) && remote.Scheme == Uri.UriSchemeHttps && remote.UserInfo.Length == 0))
            throw new ProviderRequestException("Amnt vectorization accepts a data URL or an HTTPS image URL.");
        NativeMediaOptions.Set(body, "image", image);
        if (!string.IsNullOrWhiteSpace(request.Prompt)) NativeMediaOptions.Set(body, "prompt", request.Prompt);
        return await ImageAsync("api/v1/svg/vectorize", body, ct);
    }

    private async Task<OpenAIImagesResponse> ImageAsync(string path, Dictionary<string, JsonElement> payload, CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(310));
        var key = RequiredKey(credentials, Id);
        var (body, headers) = await NativeHttp.PostJsonAsync(client, path, payload, NativeHttp.Bearer(key), EmptyHeaders, Json, deadline.Token);
        var png = String(Property(body, "files"), "png");
        if (!Uri.TryCreate(png, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0
            || uri.IdnHost != "www.amnt.io" || !uri.AbsolutePath.StartsWith("/s/", StringComparison.Ordinal) || !uri.AbsolutePath.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Amnt did not return a trusted PNG delivery URL.");
        using var delivery = clients.CreateClient(Delivery);
        using var image = await delivery.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        image.EnsureSuccessStatusCode();
        if (image.Content.Headers.ContentType?.MediaType != "image/png" || image.Content.Headers.ContentLength > ImageLimit)
            throw new IOException("Invalid Amnt PNG media type or size.");
        await using var stream = await image.Content.ReadAsStreamAsync(deadline.Token);
        var b64 = await BoundedBase64Async(stream, ImageLimit, deadline.Token);
        var safe = NativeMediaOptions.SafeResult(body, key, png);
        return new() { Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), OutputFormat = "png", Data = [new() { B64Json = b64 }],
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(NativeMediaOptions.Metadata(Id,
                new { raw = safe, headers = NativeHttp.SafeResponseMetadataHeaders(headers) }), Json) } };
    }

    private static void ValidateImage(int? n, string? size, string? format, Dictionary<string, JsonElement>? options)
    {
        if (n is not (null or 1) || size is not null || format is not (null or "png")
            || options?.Keys.Any(name => name is "seed" or "aspectRatio" or "aspect_ratio") == true)
            throw new ProviderRequestException("Amnt returns one PNG and does not support seed, size, or aspect ratio.", 422);
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    { yield return NativeMediaOptions.CompletedImage(await GenerateImageAsync(request, headers, ct), edit: false); }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    { yield return NativeMediaOptions.CompletedImage(await EditImageAsync(request, headers, ct), edit: true); }
}
