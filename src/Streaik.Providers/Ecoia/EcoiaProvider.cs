using System.Buffers.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class EcoiaRegistration
{
    public static IServiceCollection AddEcoia(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, EcoiaProvider.Id, "https://api.ecoia.ai/v1/");
        PublicMediaDelivery.AddClient(services, EcoiaProvider.Assets);
        return services.AddProvider<EcoiaProvider>(EcoiaProvider.Id);
    }
}

internal sealed class EcoiaProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IImageModelRoutingProvider, IStreamingImagesProvider
{
    internal const string Id = "ecoia";
    internal const string Assets = "ecoia-assets";
    private const int ImageLimit = 25 * 1024 * 1024;
    private static readonly HashSet<string> ImageFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "messages", "prompt", "size", "n", "stream", "partial_images", "response_format", "images", "mask", "seed", "aspect_ratio", "aspectRatio" };

    protected override string ChatEndpointPath => "chat";

    public override IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => StaticModelListing.ListAsync(Id, ConfiguredApiKey(), ct);

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct)
    {
        await foreach (var entry in ListModelsAsync(ct))
            if (entry.Id == model) return entry.Type == "image";
        return false;
    }

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageAsync(request.Model, request.Prompt, request.Size, request.N, request.AdditionalProperties, [], false, headers, ct);

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var references = (request.Images ?? []).Select(image => ImageReference(image.ImageUrl)).ToList();
        foreach (var file in request.ImageFiles ?? []) references.Add(await CompatibleImageGeneration.DataImageAsync(file, ct));
        if (references.Count == 0) throw new ProviderRequestException("An edit requires at least one image.");
        if (request.Mask is { } mask) references.Add(ImageReference(mask.ImageUrl));
        if (request.MaskFile is { } maskFile) references.Add(await CompatibleImageGeneration.DataImageAsync(maskFile, ct));
        return await ImageAsync(request.Model, request.Prompt, request.Size, request.N, request.AdditionalProperties, references,
            request.Mask is not null || request.MaskFile is not null, headers, ct);
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(EditImageAsync(request, headers, ct), true, ct);

    private async Task<OpenAIImagesResponse> ImageAsync(string model, string prompt, string? size, int? count,
        Dictionary<string, JsonElement>? extensions, IReadOnlyList<string> references, bool mask,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var native = NativeMediaOptions.Read(Id, extensions, ImageFields);
        var settings = new JsonObject();
        if (size is not null) settings["size"] = size;
        if (extensions?.GetValueOrDefault("aspect_ratio") is { ValueKind: JsonValueKind.String } ratio)
            settings["aspectRatio"] = ratio.GetString();
        if (native.Remove("settings", out var settingsOption))
        {
            if (settingsOption.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("Ecoia settings must be an object.");
            foreach (var field in settingsOption.EnumerateObject()) settings[field.Name] = Copy(field.Value);
        }

        var content = new List<object> { new { type = "text", text = prompt } };
        content.AddRange(references.Select(url => new { type = "image_url", image_url = new { url } }));
        NativeMediaOptions.Set(native, "model", model);
        NativeMediaOptions.Set(native, "messages", new[] { new { role = "user", content } });
        NativeMediaOptions.Set(native, "settings", settings);

        using var client = CreateClient();
        var key = ApiKey();
        var (body, _) = await NativeHttp.PostJsonAsync(client, "image", native, Bearer(key), headers, Json, ct);
        if (Property(body, "success").ValueKind == JsonValueKind.False) throw new IOException("Ecoia reported image generation failure.");
        using var assets = CreateClient(Assets);
        var output = new List<OpenAIImageData>();
        var remaining = ImageLimit;
        string? outputFormat = null;
        foreach (var image in Array(Property(body, "images")))
        {
            if (image.ValueKind != JsonValueKind.String || image.GetString() is not { Length: > 0 } value) continue;
            string data, mime;
            if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
                (data, mime) = await PublicMediaDelivery.DownloadAsync(assets, value, "image/png", remaining, ct);
            else if (value.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)
                && value.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase) is > 5 and var end)
                (data, mime) = (value[(end + 8)..], value[5..end]);
            else (data, mime) = (value, "image/png");
            if (!mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase) || !Base64.IsValid(data.AsSpan(), out var bytes)
                || bytes == 0) throw new IOException("Ecoia returned invalid image data.");
            if ((remaining -= bytes) < 0) throw new ProviderRequestException("Media exceeds the gateway's inline size limit.", 413);
            output.Add(new() { B64Json = data });
            outputFormat ??= mime[6..];
        }
        if (output.Count == 0) throw new IOException("Ecoia returned no images.");

        var metadata = ToObject(body);
        metadata.Remove("images");
        var result = new OpenAIImagesResponse
        {
            Data = output, OutputFormat = outputFormat, Size = size, Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(
                NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(metadata, Json), key)), Json) }
        };
        var usage = Property(body, "usage");
        var input = Number(usage, "input_tokens", "inputTokens");
        var outputTokens = Number(usage, "output_tokens", "outputTokens");
        var total = Number(usage, "total_tokens", "totalTokens") ?? (input.HasValue || outputTokens.HasValue ? input.GetValueOrDefault() + outputTokens.GetValueOrDefault() : null);
        if (total.HasValue) result.Usage = new() { InputTokens = input, OutputTokens = outputTokens, TotalTokens = total };

        var warnings = new List<object>();
        if (mask) warnings.Add(new { type = "compatibility", feature = "mask", details = "The mask was included as an additional image input." });
        if (count is > 1) warnings.Add(new { type = "unsupported", feature = "n", details = "Ecoia determines the image count." });
        if (extensions?.ContainsKey("seed") == true) warnings.Add(new { type = "unsupported", feature = "seed" });
        if (warnings.Count > 0) result.AdditionalProperties["warnings"] = JsonSerializer.SerializeToElement(warnings, Json);
        return result;
    }

    private static string ImageReference(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new ProviderRequestException("An image reference is required.");
        if (value.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)
            || Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0) return value;
        throw new ProviderRequestException("Image references must be HTTP URLs or inline images.");
    }

    private static int? Number(JsonElement obj, string snake, string camel)
    {
        var value = Property(obj, snake);
        if (value.ValueKind == JsonValueKind.Undefined) value = Property(obj, camel);
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            || value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out number)) return number;
        return null;
    }
}
