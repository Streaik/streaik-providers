using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class ClauddyRegistration
{
    public static IServiceCollection AddClauddy(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ClauddyProvider.Id, "https://clauddy.com/v1/");
        ProviderServiceCollectionExtensions.AddClient(services, ClauddyProvider.ImagesClient, "https://api.clauddy.com/v1/");
        return services.AddProvider<ClauddyProvider>(ClauddyProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class ClauddyProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleTextProvider(clients, credentials, Id, "messages"), IImageModelRoutingProvider, IStreamingImagesProvider
{
    internal const string Id = "clauddy";
    internal const string ImagesClient = "clauddy-images";
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "messages", "stream", "partial_images", "image", "image[]", "images", "mask", "mask[]", "files", "providerMetadata" };

    [GeneratedRegex(@"data:(?<format>image/[A-Za-z0-9.+-]+);base64,(?<data>[A-Za-z0-9+/=\r\n]+)", RegexOptions.CultureInvariant)]
    private static partial Regex InlineImages();

    private static bool IsGeminiImage(string model) => model.Split('/')[^1].Equals("gemini-3-pro-image-preview", StringComparison.OrdinalIgnoreCase);

    public Task<bool> IsImageModelAsync(string model, CancellationToken ct)
        => Task.FromResult(IsGeminiImage(model) || model.Split('/')[^1].StartsWith("gpt-image-", StringComparison.OrdinalIgnoreCase));

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => IsGeminiImage(request.Model)
            ? GeminiAsync(request.Model, request.Prompt, [], false, request.AdditionalProperties, headers, ct)
            : SendImagesAsync("images/generations", JsonContent.Create(Fields(request, request.Model, request.Prompt), options: Json),
                request.OutputFormat, request.Background, request.Quality, request.Size, headers, ct);

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (IsGeminiImage(request.Model))
        {
            var images = new List<string>();
            foreach (var file in request.ImageFiles ?? []) images.Add(await CompatibleImageGeneration.DataImageAsync(file, ct));
            foreach (var image in request.Images ?? []) images.Add(image.ImageUrl ?? throw new ProviderRequestException("Clauddy requires an image URL or uploaded image, not a file ID."));
            if (images.Count == 0) throw new ProviderRequestException("Clauddy image editing requires at least one image.");
            return await GeminiAsync(request.Model, request.Prompt, images, request.Mask is not null || request.MaskFile is not null,
                request.AdditionalProperties, headers, ct);
        }

        if ((request.Images?.Length ?? 0) + (request.ImageFiles?.Length ?? 0) == 0)
            throw new ProviderRequestException("Clauddy image editing requires at least one image.");
        using var form = new MultipartFormDataContent();
        AddFields(form, JsonSerializer.SerializeToNode(Fields(request, request.Model, request.Prompt), Json)!.AsObject());
        foreach (var file in request.ImageFiles ?? []) AddFile(form, "image[]", file);
        foreach (var image in request.Images ?? []) AddDataImage(form, "image[]", image.ImageUrl);
        if (request.MaskFile is { } mask) AddFile(form, "mask", mask);
        else if (request.Mask is { } inlineMask) AddDataImage(form, "mask", inlineMask.ImageUrl);
        return await SendImagesAsync("images/edits", form, request.OutputFormat, request.Background, request.Quality, request.Size, headers, ct);
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(EditImageAsync(request, headers, ct), true, ct);

    private static Dictionary<string, JsonElement> Fields<T>(T request, string model, string prompt)
    {
        var body = NativeMediaOptions.Read(Id, JsonSerializer.SerializeToElement(request, Json).Deserialize<Dictionary<string, JsonElement>>(), ImageControls);
        NativeMediaOptions.Set(body, "model", model);
        NativeMediaOptions.Set(body, "prompt", prompt);
        return body;
    }

    private async Task<OpenAIImagesResponse> SendImagesAsync(string path, HttpContent content, string? format, string? background,
        string? quality, string? size, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using (content)
        using (var client = CreateClient(ImagesClient))
        {
            var body = await JsonAsync<JsonElement>(client, HttpMethod.Post, path, content, "Bearer", ApiKey(), headers, ct);
            var result = CompatibleImageGeneration.ReadInlineResult(body, Id, format ?? "png");
            result.Background ??= background;
            result.Quality ??= quality;
            result.Size ??= size;
            return result;
        }
    }

    private async Task<OpenAIImagesResponse> GeminiAsync(string model, string prompt, IEnumerable<string> images, bool hasMask,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = NativeMediaOptions.Read(Id, options, ImageControls);
        var parts = new List<object> { new { type = "text", text = prompt } };
        parts.AddRange(images.Select(url => (object)new { type = "image_url", image_url = new { url } }));
        NativeMediaOptions.Set(payload, "model", model);
        NativeMediaOptions.Set(payload, "messages", new[] { new { role = "user", content = parts } });
        using var client = CreateClient(ImagesClient);
        var (body, _) = await NativeHttp.PostJsonAsync(client, "chat/completions", payload, ChatAuth(), headers, Json, ct);
        var message = Property(Array(Property(body, "choices")).FirstOrDefault(), "message");
        var matches = InlineImages().Matches(String(message, "content") ?? "");
        if (matches.Count == 0) throw new JsonException("Clauddy returned no inline Gemini images.");
        var raw = ToObject(body);
        // Preserve native diagnostics without repeating the encoded images in provider metadata.
        foreach (var choice in raw["choices"]!.AsArray().OfType<JsonObject>())
            if (choice["message"] is JsonObject turn && turn["content"] is JsonValue text && text.TryGetValue<string>(out var value))
                turn["content"] = InlineImages().Replace(value, "[image]");
        var output = JsonSerializer.SerializeToElement(new
        {
            created = Property(body, "created") is { ValueKind: JsonValueKind.Number } created && created.TryGetInt64(out var seconds)
                ? seconds : DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            data = matches.Select(m => new { b64_json = m.Groups["data"].Value.Replace("\r", "").Replace("\n", "") }),
            output_format = matches[0].Groups["format"].Value[6..],
            usage = Property(body, "usage") is { ValueKind: JsonValueKind.Object } usage ? (JsonElement?)usage : null
        }, Json);
        var result = CompatibleImageGeneration.ReadInlineResult(output, Id, "png", raw);
        if (hasMask) (result.AdditionalProperties ??= [])["warnings"] = JsonSerializer.SerializeToElement(new[] { new { type = "unsupported", feature = "mask" } }, Json);
        return result;
    }
}
