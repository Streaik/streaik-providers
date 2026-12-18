using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class ParasailRegistration
{
    public static IServiceCollection AddParasail(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ParasailProvider.Id, "https://api.parasail.io/v1/");
        return services.AddProvider<ParasailProvider>(ParasailProvider.Id);
    }
}

internal sealed class ParasailProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IResponsesProvider, INativeChatOptionsProvider, IImageModelRoutingProvider
{
    internal const string Id = "parasail";
    private static readonly string[] ImageModels = ["Shitao/OmniGen-v1", "Qwen/Qwen-Image-Edit"];
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "n", "size", "image", "image[]", "images", "mask", "stream", "partial_images", "response_format" };
    private readonly BearerTextEndpoints _responses = new(clients, credentials, Id, providerOptionsEnvelope: true, legacyMetadata: true);
    protected override bool AcceptChatOptionEnvelopes => true;

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _responses.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _responses.StreamResponseAsync(request, headers, ct);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (!seen.Add(model.Id)) continue;
            if (ImageModels.Contains(model.Id, StringComparer.Ordinal)) model.Type = "image";
            yield return model;
        }
        foreach (var id in ImageModels)
            if (seen.Add(id)) yield return new() { Id = id, Name = id, Object = "model", Type = "image", OwnedBy = Id };
    }

    public Task<bool> IsImageModelAsync(string model, CancellationToken ct)
        => Task.FromResult(ImageModels.Contains(model, StringComparer.Ordinal));

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageAsync(request.Model, request.Prompt, request.N, request.Size, request.AdditionalProperties, [], false, headers, ct);

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var images = new List<string>();
        foreach (var file in request.ImageFiles ?? []) images.Add(InlineImage(await CompatibleImageGeneration.DataImageAsync(file, ct)));
        foreach (var image in request.Images ?? []) images.Add(InlineImage(image.ImageUrl));
        return await ImageAsync(request.Model, request.Prompt, request.N, request.Size, request.AdditionalProperties, images,
            request.Mask is not null || request.MaskFile is not null, headers, ct);
    }

    private async Task<OpenAIImagesResponse> ImageAsync(string model, string? prompt, int? count, string? size,
        Dictionary<string, JsonElement>? options, List<string> images, bool hasMask, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = Read(Id, options, ImageControls, legacyMetadata: true);
        Set(fields, "model", model);
        Set(fields, "prompt", prompt);
        if (count.HasValue) Set(fields, "n", count.Value);
        if (!string.IsNullOrWhiteSpace(size)) Set(fields, "size", size);
        if (images.Count > 0) Set(fields, "image", images);
        Set(fields, "response_format", "b64_json");

        using var client = CreateClient();
        var key = ApiKey();
        var body = await JsonAsync<JsonElement>(client, HttpMethod.Post, "images/generations", JsonContent.Create(fields, options: Json), "Bearer", key, headers, ct);
        var result = CompatibleImageGeneration.ReadInlineResult(SafeResult(body, key), Id, "png");
        if (hasMask) result.AdditionalProperties!["warnings"] = JsonSerializer.SerializeToElement(new[] { new { type = "unsupported", feature = "mask" } }, Json);
        return result;
    }

    private static string InlineImage(string? value)
    {
        var comma = value?.IndexOf(',') ?? -1;
        if (value is not { Length: > 0 } || !value.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)
            || comma is <= 12 or >= 65
            || !value[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase) || value.Length <= comma + 1)
            throw new ProviderRequestException("Parasail requires an uploaded file or inline base64 image.");
        return value[(comma + 1)..];
    }
}
