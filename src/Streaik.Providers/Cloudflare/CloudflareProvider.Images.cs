using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class CloudflareProvider
{
    private static readonly HashSet<string> ReservedImageFields = new(StringComparer.OrdinalIgnoreCase)
    { "model", "prompt", "size", "n", "stream", "partial_images", "response_format", "output_format" };

    public Task<bool> IsImageModelAsync(string model, CancellationToken ct) => Task.FromResult(IsImageModel(model));

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Stream == true || request.PartialImages is > 0)
            throw new ProviderRequestException("Cloudflare Workers AI does not stream image generation.");
        if (request.N is > 1)
            throw new ProviderRequestException("Cloudflare Workers AI currently returns one image per request.", 422);
        if (!string.IsNullOrWhiteSpace(request.ResponseFormat) && !request.ResponseFormat.Equals("b64_json", StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("Cloudflare Workers AI image generation returns inline base64 images only.", 422);
        if (!IsImageModel(request.Model))
            throw new ProviderRequestException("Cloudflare image generation requires a Workers AI image model.");
        if (string.IsNullOrWhiteSpace(request.Prompt))
            throw new ProviderRequestException("Cloudflare image generation requires a prompt.");

        var payload = NativeMediaOptions.Read(Id, request.AdditionalProperties, ReservedImageFields, legacyMetadata: true);
        NativeMediaOptions.Set(payload, "prompt", request.Prompt);
        if (!string.IsNullOrWhiteSpace(request.Size)) ApplySize(payload, request.Size!);
        if (request.OutputFormat is { Length: > 0 } format) NativeMediaOptions.Set(payload, "output_format", format);

        using var client = CreateClient();
        var key = ApiKey();
        var (body, _) = await NativeHttp.PostJsonAsync(client, $"../run/{request.Model}",
            payload, NativeHttp.Bearer(key), headers, Json, ct);
        var safe = NativeMediaOptions.SafeResult(body, key);
        var root = Property(safe, "result").ValueKind == JsonValueKind.Object ? Property(safe, "result") : safe;
        var image = String(root, "image");
        if (string.IsNullOrWhiteSpace(image)) throw new JsonException("Cloudflare image generation did not return image output.");

        return new()
        {
            Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Data = [new() { B64Json = image }],
            OutputFormat = request.OutputFormat ?? "jpeg",
            Size = request.Size,
            AdditionalProperties = NativeMediaOptions.Metadata("providerMetadata", NativeMediaOptions.Metadata(Id, safe))
        };
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Cloudflare image edits are not yet supported through this provider.");

    private static bool IsImageModel(string model)
        => model.StartsWith("@cf/black-forest-labs/flux-", StringComparison.OrdinalIgnoreCase)
            || model.StartsWith("@cf/leonardo/", StringComparison.OrdinalIgnoreCase);

    private static void ApplySize(Dictionary<string, JsonElement> payload, string size)
    {
        var pieces = size.Split(['x', 'X'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (pieces.Length != 2 || !int.TryParse(pieces[0], out var width) || !int.TryParse(pieces[1], out var height)
            || width <= 0 || height <= 0)
            throw new ProviderRequestException("Cloudflare image size must use WIDTHxHEIGHT.");
        NativeMediaOptions.Set(payload, "width", width);
        NativeMediaOptions.Set(payload, "height", height);
    }
}
