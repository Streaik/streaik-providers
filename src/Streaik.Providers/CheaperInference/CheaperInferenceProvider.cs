using System.Buffers.Text;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class CheaperInferenceRegistration
{
    public static IServiceCollection AddCheaperInference(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, CheaperInferenceProvider.Id, (_, client) =>
        {
            client.BaseAddress = new Uri("https://api.cheaperinference.com/v1/");
            client.Timeout = TimeSpan.FromMinutes(5);
        });
        PublicMediaDelivery.AddClient(services, CheaperInferenceProvider.Assets);
        services.AddSingleton<CheaperInferenceVideos>();
        return services.AddProvider<CheaperInferenceProvider>(CheaperInferenceProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class CheaperInferenceProvider(IHttpClientFactory clients, IProviderCredentials credentials, CheaperInferenceVideos videos)
    : CompatibleTextProvider(clients, credentials, Id, "messages"), IImageModelRoutingProvider, IStreamingImagesProvider, IVideoProvider
{
    internal const string Id = "cheaperinference";
    internal const string Assets = "cheaperinference-assets";
    private const int ImageLimit = 25 * 1024 * 1024;
    private static readonly HashSet<string> ImageFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "stream", "partial_images", "response_format", "images", "image", "image[]", "mask", "mask[]", "input_references" };

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        var result = await FetchModelsAsync(key, ct);
        foreach (var item in Array(Property(result, "data")))
        {
            if (String(item, "id") is not { Length: > 0 } model || Property(item, "active").ValueKind == JsonValueKind.False) continue;
            var capabilities = Property(item, "capabilities");
            var endpoint = String(item, "endpoint");
            var type = String(item, "type")?.Trim().ToLowerInvariant() switch
            {
                "video" => "video",
                "image" => "image",
                "text" or "language" or "chat" => "language",
                "speech" or "transcription" => "audio",
                "embedding" => "embedding",
                "reranking" => "reranking",
                _ when Enabled(Property(capabilities, "video")) || endpoint?.Contains("/videos/", StringComparison.OrdinalIgnoreCase) == true => "video",
                _ when Enabled(Property(capabilities, "image_generation")) || Enabled(Property(capabilities, "image_edit"))
                    || endpoint?.Contains("/images/", StringComparison.OrdinalIgnoreCase) == true => "image",
                _ when LooksLikeImage(model) => "image",
                _ => "language"
            };
            var tags = capabilities.ValueKind == JsonValueKind.Object
                ? capabilities.EnumerateObject().Where(field => Enabled(field.Value)).Select(field => field.Name).ToList() : [];
            if (!string.IsNullOrWhiteSpace(endpoint)) tags.Add(endpoint);
            yield return new() { Id = model, Name = String(item, "display_name") ?? String(item, "name") ?? model, Type = type,
                OwnedBy = String(item, "owned_by") ?? Id, ContextWindow = Int(item, "context_length"), MaxTokens = Int(item, "max_output_tokens"),
                Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item), Tags = tags.Count > 0 ? tags : null };
        }
    }

    public Task<bool> IsImageModelAsync(string model, CancellationToken ct) => Task.FromResult(LooksLikeImage(model));

    private static bool LooksLikeImage(string model) => model.Contains("-image", StringComparison.OrdinalIgnoreCase)
        || model.StartsWith("flux", StringComparison.OrdinalIgnoreCase) || model.StartsWith("dall-e", StringComparison.OrdinalIgnoreCase);

    private static bool Enabled(JsonElement value) => value.ValueKind == JsonValueKind.True
        || value.ValueKind == JsonValueKind.String && bool.TryParse(value.GetString(), out var enabled) && enabled;

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = ImageOptions(request, request.AdditionalProperties, request.Model, request.Prompt);
        NativeMediaOptions.Set(payload, "response_format", "b64_json");
        var key = ApiKey();
        using var client = CreateClient();
        var (body, _) = await NativeHttp.PostJsonAsync(client, "images/generations", payload, Bearer(key), headers, Json, ct);
        return await ReadImagesAsync(body, key, request.Background, request.OutputFormat, request.Quality, request.Size, ct);
    }

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = ImageOptions(request, request.AdditionalProperties, request.Model, request.Prompt);
        var references = (request.Images ?? []).Select(image => ImageReference(image.ImageUrl)).ToArray();
        var mask = request.Mask is null ? null : ImageReference(request.Mask.ImageUrl);
        if (references.Length == 0 && request.ImageFiles is not { Length: > 0 }) throw new ProviderRequestException("An edit requires at least one image.");
        var multipart = request.ImageFiles is { Length: > 0 } || request.MaskFile is not null
            || references.Length > 0 && references.All(IsInline) && (mask is null || IsInline(mask));
        var key = ApiKey();
        using var client = CreateClient();
        JsonElement body;
        if (multipart)
        {
            using var form = new MultipartFormDataContent();
            AddFields(form, ToObject(payload));
            foreach (var file in request.ImageFiles ?? []) AddFile(form, "image", file);
            foreach (var reference in references) AddDataImage(form, "image", reference);
            if (request.MaskFile is { } upload) AddFile(form, "mask", upload);
            else if (mask is not null) AddDataImage(form, "mask", mask);
            body = await JsonAsync<JsonElement>(client, HttpMethod.Post, "images/edits", form, "Bearer", key, headers, ct);
        }
        else
        {
            NativeMediaOptions.Set(payload, "input_references", references);
            if (mask is not null) NativeMediaOptions.Set(payload, "mask", mask);
            using var content = JsonContent.Create(payload, options: Json);
            body = await JsonAsync<JsonElement>(client, HttpMethod.Post, "images/edits", content, "Bearer", key, headers, ct);
        }
        return await ReadImagesAsync(body, key, request.Background, request.OutputFormat, request.Quality, request.Size, ct);

        static bool IsInline(string reference) => reference.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase);
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(EditImageAsync(request, headers, ct), true, ct);

    private static Dictionary<string, JsonElement> ImageOptions<T>(T request, Dictionary<string, JsonElement>? extensions, string model, string prompt)
    {
        var payload = NativeMediaOptions.Read(Id, extensions, ImageFields);
        foreach (var field in JsonSerializer.SerializeToElement(request, Json).EnumerateObject())
            if (!ImageFields.Contains(field.Name) && extensions?.ContainsKey(field.Name) != true)
                NativeMediaOptions.Set(payload, field.Name, field.Value);
        NativeMediaOptions.Set(payload, "model", model);
        NativeMediaOptions.Set(payload, "prompt", prompt);
        return payload;
    }

    private async Task<OpenAIImagesResponse> ReadImagesAsync(JsonElement body, string key, string? background, string? format, string? quality, string? size, CancellationToken ct)
    {
        var usage = Property(body, "usage");
        var result = new OpenAIImagesResponse
        {
            Data = [], Created = Timestamp(body).ToUnixTimeSeconds(), Background = String(body, "background") ?? background,
            OutputFormat = String(body, "output_format") ?? format, Quality = String(body, "quality") ?? quality, Size = String(body, "size") ?? size,
            Usage = usage.ValueKind == JsonValueKind.Object ? new()
            {
                InputTokens = Int(usage, "input_tokens") ?? Int(usage, "prompt_tokens"),
                OutputTokens = Int(usage, "output_tokens") ?? Int(usage, "completion_tokens"), TotalTokens = Int(usage, "total_tokens")
            } : null,
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(RawMetadata(body, key, "data",
                "b64_json", "base64", "data", "url", "image_url"), Json) }
        };
        var remaining = ImageLimit;
        using var assets = CreateClient(Assets);
        foreach (var entry in Array(Property(body, "data")))
        {
            var value = First(entry, "b64_json", "base64", "data", "url", "image_url");
            if (value is null) continue;
            var mime = result.OutputFormat switch { "jpg" or "jpeg" => "image/jpeg", "webp" => "image/webp", _ => "image/png" };
            var asset = await ReadAssetAsync(assets, value, mime, remaining, ct);
            remaining -= asset.Bytes;
            result.OutputFormat ??= asset.Mime[6..];
            result.Data.Add(new() { B64Json = asset.Data, RevisedPrompt = String(entry, "revised_prompt") });
        }
        if (result.Data.Count == 0) throw new IOException("Cheaper Inference returned no images.");
        return result;
    }

    private static string ImageReference(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new ProviderRequestException("An image reference is required.");
        if (value.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)
            || Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0) return value;
        throw new ProviderRequestException("Image references must be HTTP URLs or inline images.");
    }

    private static async Task<(string Data, string Mime, int Bytes)> ReadAssetAsync(HttpClient assets, string value, string fallback, int limit, CancellationToken ct)
    {
        var mime = fallback;
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            (value, mime) = await PublicMediaDelivery.DownloadAsync(assets, value, fallback, limit, ct);
        else if (value.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && value.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase) is > 5 and var end)
            (value, mime) = (value[(end + 8)..], value[5..end]);
        if (!mime.StartsWith(fallback[..(fallback.IndexOf('/') + 1)], StringComparison.OrdinalIgnoreCase)
            || !Base64.IsValid(value.AsSpan(), out var bytes) || bytes == 0) throw new IOException("Cheaper Inference returned invalid media.");
        if (bytes > limit) throw new ProviderRequestException("Media exceeds the gateway's inline size limit.", 413);
        return (value, mime, bytes);
    }

    private static Dictionary<string, JsonElement> RawMetadata(JsonElement body, string key, string collection, params string[] assets)
    {
        var raw = ToObject(body);
        if (raw[collection] is System.Text.Json.Nodes.JsonArray items)
            for (var index = 0; index < items.Count; index++)
            {
                if (items[index] is System.Text.Json.Nodes.JsonObject item)
                    foreach (var asset in assets) item.Remove(asset);
                else items[index] = null;
            }
        return NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(raw, Json), key));
    }

    private static int? Int(JsonElement value, string field) => Property(value, field) is { ValueKind: JsonValueKind.Number } number
        && number.TryGetInt32(out var result) ? result : null;

    private static string? First(JsonElement value, params string[] fields)
        => fields.Select(field => String(value, field)).FirstOrDefault(field => !string.IsNullOrWhiteSpace(field));

    private static DateTimeOffset Timestamp(JsonElement value)
    {
        var created = Property(value, "created");
        if (created.ValueKind == JsonValueKind.Number && created.TryGetInt64(out var seconds) && seconds is >= -62135596800 and <= 253402300799)
            return DateTimeOffset.FromUnixTimeSeconds(seconds);
        return created.ValueKind == JsonValueKind.String && created.TryGetDateTimeOffset(out var timestamp) ? timestamp : DateTimeOffset.UtcNow;
    }
}
