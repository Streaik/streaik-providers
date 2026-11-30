using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Mammouth;

public static class MammouthProviderRegistration
{
    public static IServiceCollection AddMammouth(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, MammouthProvider.Id, "https://api.mammouth.ai/");
        return services.AddProvider<MammouthProvider>(MammouthProvider.Id);
    }
}

internal sealed class MammouthProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, "v1/"), IImageModelRoutingProvider
{
    internal const string Id = "mammouth";
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "prompt", "messages", "response_format", "stream", "partial_images", "image", "images", "files", "mask", "input"
    };

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        using var client = CreateClient();
        var root = await NativeHttp.GetAsync<JsonElement>(client, "public/models", static _ => { }, ct);
        var data = Property(root, "data");
        if (data.ValueKind != JsonValueKind.Array) throw new JsonException("Mammouth model discovery must contain a data array.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in data.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            if (String(entry, "id") is not { Length: > 0 } model || string.IsNullOrWhiteSpace(model) || !seen.Add(model)) continue;
            if (ModelType(model) is not { } type) continue;
            yield return new Model { Id = model, Name = model, OwnedBy = "Mammouth", Type = type };
        }
    }

    public Task<bool> IsImageModelAsync(string model, CancellationToken ct) => Task.FromResult(ModelType(model) == "image");

    private static string? ModelType(string model)
    {
        model = model.ToLowerInvariant();
        if (Contains("whisper", "transcribe", "-asr", "speech-to-text", "voxtral", "tts", "text-to-speech", "cartesia",
            "orpheus", "kokoro", "chatterbox", "rerank")) return null;
        if (Contains("embed", "bge-m3", "bge-multilingual")) return "embedding";
        if (Contains("sora", "seedance", "veo-", "wan-", "wan2", "wan3", "kling", "pixverse", "runway", "hailuo",
            "t2v", "i2v", "r2v", "video")) return null;
        if (Contains("image", "flux", "stable-diffusion", "sdxl", "sd3.5", "dall-e", "dalle", "imagen", "ideogram",
            "riverflow", "kandinsky", "dreamshaper", "bria", "seedream", "recraft", "hidream", "upscale")) return "image";
        return Contains("realtime", "-live") ? null : "language";

        bool Contains(params string[] markers) => markers.Any(model.Contains);
    }

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Stream == true) throw new ProviderRequestException("Mammouth does not support streaming image generation.", 422);
        if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("A Mammouth image prompt is required.");
        var payload = NativeMediaOptions.Read(Id, request.AdditionalProperties, ImageControls);
        var standard = JsonSerializer.SerializeToElement(request, Json);
        foreach (var key in new[] { "n", "size", "quality", "output_format", "output_compression", "background", "moderation", "user" })
            if (Property(standard, key) is { ValueKind: not JsonValueKind.Undefined } value)
                payload[key] = value;
        payload["model"] = JsonSerializer.SerializeToElement(request.Model);
        payload["messages"] = JsonSerializer.SerializeToElement(new[] { new { role = "user", content = request.Prompt } });
        payload["stream"] = JsonSerializer.SerializeToElement(false);
        using var client = CreateClient();
        using var upstream = await SendAsync(client, HttpMethod.Post, CompatiblePath("chat/completions"), JsonContent.Create(payload, options: Json),
            "Bearer", ApiKey(), headers, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        return ReadImageResult(body, request.ResponseFormat, request.OutputFormat);
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Mammouth image editing is not supported.", 422);

    private static OpenAIImagesResponse ReadImageResult(JsonElement body, string? responseFormat, string? outputFormat)
    {
        var data = new List<OpenAIImageData>();
        var choices = Property(body, "choices");
        if (choices.ValueKind != JsonValueKind.Array) throw new JsonException("Mammouth image response must contain chat choices.");
        var raw = ToObject(body);
        var index = 0;
        foreach (var choice in choices.EnumerateArray())
        {
            var rawChoice = raw["choices"]![index++];
            var images = Property(Property(choice, "message"), "images");
            if (images.ValueKind == JsonValueKind.Undefined) continue;
            if (images.ValueKind != JsonValueKind.Array) throw new JsonException("Mammouth message images must be an array.");
            var imageIndex = 0;
            foreach (var image in images.EnumerateArray())
            {
                var url = String(Property(image, "image_url"), "url");
                var comma = url?.IndexOf(',') ?? -1;
                if (url is null || !url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) || comma <= 18
                    || !url[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                    throw new JsonException("Mammouth must return inline base64 image data.");
                var base64 = url[(comma + 1)..];
                try { if (Convert.FromBase64String(base64).Length == 0) throw new JsonException("Mammouth returned empty image data."); }
                catch (FormatException error) { throw new JsonException("Mammouth returned invalid base64 image data.", error); }
                if (data.Count == 0) outputFormat = url[11..(comma - 7)].ToLowerInvariant();
#pragma warning disable CS0618 // The existing compatibility response supports explicit URL output.
                data.Add(responseFormat == "url" ? new() { Url = url } : new() { B64Json = base64 });
#pragma warning restore CS0618
                // Keep native metadata, without duplicating the inline binary data.
                rawChoice!["message"]!["images"]![imageIndex++]!["image_url"]!.AsObject().Remove("url");
            }
        }
        if (data.Count == 0) throw new JsonException("Mammouth returned no images in chat choices.");
        var usage = Property(body, "usage");
        return new()
        {
            Created = ProviderModelJson.ReadCreated(body) ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Data = data, OutputFormat = outputFormat,
            Usage = usage.ValueKind == JsonValueKind.Object ? new()
            {
                InputTokens = TokenCount("prompt_tokens"), OutputTokens = TokenCount("completion_tokens"), TotalTokens = TokenCount("total_tokens")
            } : null,
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(NativeMediaOptions.Metadata(Id, raw), Json) }
        };

        int? TokenCount(string name) => Property(usage, name) is { ValueKind: JsonValueKind.Number } count && count.TryGetInt32(out var n) ? n : null;
    }
}
