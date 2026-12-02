using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class AKIProviderRegistration
{
    public static IServiceCollection AddAKI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, "aki", "https://aki.io/");
        return services.AddProvider<AKIProvider>("aki", "anthropic-version", "anthropic-beta");
    }
}

internal sealed class AKIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id, "openai/v1/"), IMessagesProvider, INativeChatOptionsProvider,
      IImageModelRoutingProvider, IStreamingImagesProvider
{
    private const string Id = "aki";
    private static readonly HashSet<string> ImageModels = new(StringComparer.OrdinalIgnoreCase)
        { "flux2_klein", "qwen_image", "qwen_image_edit", "z_image_turbo" };
    private static readonly HashSet<string> ImageFields = new(StringComparer.OrdinalIgnoreCase)
        { "key", "model", "endpoint", "prompt", "stream", "partial_images", "n", "size", "response_format", "mask" };

    private readonly BearerTextEndpoints _messages = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        messagesPath: "anthropic/v1/messages");

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _messages.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _messages.StreamMessageAsync(request, headers, ct);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (!listed.Add(model.Id)) continue;
            if (ImageModels.Contains(model.Id)) model.Type = "image";
            else if (model.Type == "model") model.Type = "language";
            yield return model;
        }
        foreach (var name in ImageModels)
            if (listed.Add(name)) yield return new() { Id = name, Name = name, Type = "image", OwnedBy = "AKI" };
    }

    public Task<bool> IsImageModelAsync(string model, CancellationToken ct) => Task.FromResult(ImageModels.Contains(model));

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageAsync(request.Model, request.Prompt, request.Size, request.N, request.AdditionalProperties, null, headers, ct);

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageAsync(request.Model, request.Prompt, request.Size, request.N, request.AdditionalProperties, request, headers, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(EditImageAsync(request, headers, ct), true, ct);

    private async Task<OpenAIImagesResponse> ImageAsync(string model, string prompt, string? size, int? n,
        IReadOnlyDictionary<string, JsonElement>? options, OpenAIImageEditRequest? edit, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (model is "." or ".." || string.IsNullOrWhiteSpace(model) || string.IsNullOrWhiteSpace(prompt))
            throw new ProviderRequestException("AKI requires an image endpoint and prompt.");
        var key = ApiKey();
        var body = NativeMediaOptions.Read(Id, options, ImageFields);
        var warnings = new List<string>();
        if (n is > 1) warnings.Add("AKI accepts a single image generation request; n was ignored.");
        NativeMediaOptions.Set(body, "key", key);
        NativeMediaOptions.Set(body, "prompt", prompt);
        var (width, height) = ImageSize(size, String(JsonSerializer.SerializeToElement(body, Json), "aspect_ratio"));
        if (size is not null || !body.ContainsKey("width")) NativeMediaOptions.Set(body, "width", width);
        if (size is not null || !body.ContainsKey("height")) NativeMediaOptions.Set(body, "height", height);
        body.TryAdd("seed", JsonSerializer.SerializeToElement(-1));
        if (edit is not null)
        {
            if (edit.Mask is not null || edit.MaskFile is not null) warnings.Add("AKI does not map masks.");
            if ((edit.ImageFiles?.Count() ?? 0) + (edit.Images?.Count() ?? 0) > 1) warnings.Add("AKI uses only the first input image.");
            var image = edit.ImageFiles?.FirstOrDefault() is { } file
                ? (await CompatibleImageGeneration.DataImageAsync(file, ct))[5..]
                : edit.Images?.FirstOrDefault()?.ImageUrl;
            if (string.IsNullOrWhiteSpace(image)) throw new ProviderRequestException("AKI requires an image upload or image URL.");
            NativeMediaOptions.Set(body, "image", image);
        }

        using var client = CreateClient();
        var (raw, _) = await NativeHttp.PostJsonAsync(client, $"api/call/{Uri.EscapeDataString(model)}", body, Bearer(key), headers, Json, ct);
        if (Property(raw, "success").ValueKind == JsonValueKind.False) throw new IOException("AKI image request failed.");
        var data = new List<OpenAIImageData>();
        var format = "png";
        foreach (var item in Array(Property(raw, "images")))
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 } value) continue;
            var separator = value.IndexOf(',');
            if (separator > 0)
            {
                format = value[..separator].Split(';')[0].Replace("data:", "", StringComparison.OrdinalIgnoreCase).Split('/')[^1].ToLowerInvariant();
                if (format is "jpg") format = "jpeg";
                value = value[(separator + 1)..];
            }
            try { value = Convert.ToBase64String(Convert.FromBase64String(value)); }
            catch (FormatException) { throw new JsonException("AKI returned invalid image data."); }
            if (value.Length != 0) data.Add(new() { B64Json = value });
        }
        if (data.Count == 0) throw new JsonException("AKI returned no images.");
        var metadata = ToObject(NativeMediaOptions.SafeResult(raw, key));
        metadata.Remove("images");
        metadata.Remove("key");
        var additional = new Dictionary<string, JsonElement>
        {
            ["providerMetadata"] = JsonSerializer.SerializeToElement(NativeMediaOptions.Metadata(Id, metadata), Json)
        };
        if (warnings.Count > 0) additional["warnings"] = JsonSerializer.SerializeToElement(warnings);
        return new() { Data = data, OutputFormat = format, Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), AdditionalProperties = additional };
    }

    private static (int Width, int Height) ImageSize(string? size, string? ratio)
    {
        if (size?.Split(['x', 'X', ':', '*']) is [var w, var h] && int.TryParse(w, out var width) && int.TryParse(h, out var height)
            && width > 0 && height > 0) return (width, height);
        if (ratio?.Split(':') is [var rw, var rh] && int.TryParse(rw, out width) && int.TryParse(rh, out height) && width > 0 && height > 0)
            return (Math.Clamp((int)Math.Round(1024d * width / Math.Max(width, height)), 128, 2048),
                Math.Clamp((int)Math.Round(1024d * height / Math.Max(width, height)), 128, 2048));
        return (1024, 1024);
    }
}
