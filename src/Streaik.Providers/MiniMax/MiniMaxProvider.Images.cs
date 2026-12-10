using System.Buffers.Text;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class MiniMaxProvider : IStreamingImagesProvider
{
    private const int ImageLimit = 20 * 1024 * 1024;
    private static readonly HashSet<string> ImageFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "response_format", "stream", "partial_images" };
    private static readonly (string Name, double Ratio)[] ImageRatios =
        [("1:1", 1), ("16:9", 16d / 9), ("4:3", 4d / 3), ("3:2", 3d / 2), ("2:3", 2d / 3), ("3:4", 3d / 4), ("9:16", 9d / 16), ("21:9", 21d / 9)];

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageAsync(request.Model, request.Prompt, request.Size, request.N, request.AdditionalProperties, null, headers, ct);

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        string reference;
        if (request.ImageFiles?.FirstOrDefault() is { } file)
            reference = await CompatibleImageGeneration.DataImageAsync(file, ct);
        else if (request.Images?.FirstOrDefault() is { FileId: null, ImageUrl: { Length: > 0 } url }
            && (url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) || Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"))
            reference = url;
        else throw new ProviderRequestException("MiniMax image edits require an image upload or URL.");

        var response = await ImageAsync(request.Model, request.Prompt, request.Size, request.N, request.AdditionalProperties, reference, headers, ct);
        var warnings = new List<object>();
        if ((request.ImageFiles?.Length ?? 0) + (request.Images?.Length ?? 0) > 1) warnings.Add(new { type = "unsupported", feature = "files", details = "Only the first image is used." });
        if (request.MaskFile is not null || request.Mask is not null) warnings.Add(new { type = "unsupported", feature = "mask" });
        if (warnings.Count > 0) response.AdditionalProperties!["warnings"] = JsonSerializer.SerializeToElement(warnings, Json);
        return response;
    }

    private async Task<OpenAIImagesResponse> ImageAsync(string model, string prompt, string? size, int? n,
        IReadOnlyDictionary<string, JsonElement>? options, string? reference, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("An image prompt is required.");
        var fields = NativeMediaOptions.Read(Id, options, ImageFields);
        var payload = ToObject(fields);
        payload["model"] = model;
        payload["prompt"] = prompt;
        payload["response_format"] = "base64";
        if (n is { } count) payload["n"] = count;
        if (reference is not null) payload["subject_reference"] = new JsonArray(ToObject(new { type = "character", image_file = reference }));
        var dimensions = size?.Split('x', 'X', ':');
        if (dimensions is { Length: 2 } && int.TryParse(dimensions[0], out var width) && int.TryParse(dimensions[1], out var height) && width > 0 && height > 0)
        {
            payload["width"] = width;
            payload["height"] = height;
            payload["aspect_ratio"] ??= ImageRatios.MinBy(ratio => Math.Abs(ratio.Ratio - (double)width / height)).Name;
        }
        using var client = CreateClient();
        var key = ApiKey();
        var (raw, _) = await NativeHttp.PostJsonAsync(client, "v1/image_generation", payload, Bearer(key), headers, Json, ct);
        EnsureSuccess(raw, key);
        var sanitized = ToObject(NativeMediaOptions.SafeResult(raw, key));
        if (sanitized["data"] is JsonObject data) data.Remove("image_base64");
        var remaining = ImageLimit;
        var images = new List<OpenAIImageData>();
        foreach (var image in Array(Property(Property(raw, "data"), "image_base64")))
        {
            if (image.ValueKind != JsonValueKind.String || image.GetString() is not { } encoded
                || !Base64.IsValid(encoded, out var length) || length == 0 || length > remaining)
                throw new JsonException("MiniMax returned invalid or oversized image data.");
            remaining -= length;
            images.Add(new() { B64Json = encoded });
        }
        if (images.Count == 0) throw new JsonException("MiniMax returned no images.");
        return new() { Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Data = images, OutputFormat = "png",
            AdditionalProperties = NativeMediaOptions.Metadata("providerMetadata", NativeMediaOptions.Metadata(Id, sanitized)) };
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (request.N is not (null or 1)) throw new ProviderRequestException("MiniMax image streaming requires one image.");
        yield return NativeMediaOptions.CompletedImage(await GenerateImageAsync(request, headers, ct), edit: false);
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (request.N is not (null or 1)) throw new ProviderRequestException("MiniMax image streaming requires one image.");
        yield return NativeMediaOptions.CompletedImage(await EditImageAsync(request, headers, ct), edit: true);
    }

    private static void EnsureSuccess(JsonElement raw, string key)
    {
        var status = Property(raw, "base_resp");
        if (Property(status, "status_code") is { ValueKind: JsonValueKind.Number } code && code.TryGetInt32(out var number) && number != 0)
        {
            var message = ProviderErrorText.Sanitize(String(status, "status_msg"), [key]);
            throw new UpstreamHttpException(System.Net.HttpStatusCode.BadGateway, message ?? "MiniMax rejected the request.");
        }
    }
}
