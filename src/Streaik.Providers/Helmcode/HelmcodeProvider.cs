using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class HelmcodeRegistration
{
    public static IServiceCollection AddHelmcode(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, HelmcodeProvider.Id, "https://api.helmcode.com/v1/");
        return services.AddProvider<HelmcodeProvider>(HelmcodeProvider.Id);
    }
}

internal sealed class HelmcodeProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleInferenceProvider(clients, credentials, Id), IImageModelRoutingProvider
{
    internal const string Id = "helmcode";
    private const string EditModel = "flux-2-klein";

    public override bool IsSpeechModel(string model) => model == "kokoro";
    public override bool IsTranscriptionModel(string model) => model == "whisper";
    public Task<bool> IsImageModelAsync(string model, CancellationToken ct) => Task.FromResult(IsImage(model));
    private static bool IsImage(string model) => model is EditModel or "qwen-image-2.1";

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in StaticModelListing.ListAsync(Id, ConfiguredApiKey(), ct)) yield return model;
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (IsImage(model.Id) || model.Type == "image") continue;
            model.Type = model.Id switch
            {
                "kokoro" => "speech", "whisper" => "transcription", "rerank" => "reranking", "qwen3-embedding" => "embedding",
                _ => model.Type switch
                {
                    "embedding" or "embeddings" => "embedding", "rerank" or "reranking" => "reranking",
                    "tts" or "speech" => "speech", "stt" or "transcription" => "transcription", _ => "language"
                }
            };
            yield return model;
        }
    }

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        CheckImageStreaming(request.Stream, request.PartialImages);
        var body = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        body.Remove("stream");
        body.Remove("partial_images");
        body["response_format"] = JsonSerializer.SerializeToElement(request.ResponseFormat ?? "b64_json");
        using var content = JsonContent.Create(body, options: Json);
        return await ImagesAsync("images/generations", content, headers, ct);
    }

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Model != EditModel) throw new ProviderRequestException("Only flux-2-klein supports Helmcode image edits.", 422);
        if (request.Mask is not null || request.MaskFile is not null) throw new ProviderRequestException("Helmcode does not support image masks.", 422);
        CheckImageStreaming(request.Stream, request.PartialImages);
        var count = (request.ImageFiles?.Length ?? 0) + (request.Images?.Length ?? 0);
        if (count is < 1 or > 4) throw new ProviderRequestException("Helmcode image edits require one to four reference images.");

        var body = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        using var form = new MultipartFormDataContent();
        var fields = new JsonObject();
        foreach (var (name, value) in body)
            if (!EditFileFields.Contains(name)) fields[name] = Copy(value);
        fields.TryAdd("response_format", "b64_json");
        AddFields(form, fields);
        foreach (var file in request.ImageFiles ?? []) AddFile(form, "image", file);
        foreach (var image in request.Images ?? []) AddDataImage(form, "image", image.ImageUrl);
        return await ImagesAsync("images/edits", form, headers, ct);
    }

    private static readonly HashSet<string> EditFileFields = new(StringComparer.OrdinalIgnoreCase)
        { "stream", "partial_images", "image", "images", "image[]", "mask" };

    private async Task<OpenAIImagesResponse> ImagesAsync(string path, HttpContent content, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        var result = await JsonAsync<OpenAIImagesResponse>(client, HttpMethod.Post, path, content, "Bearer", ApiKey(), headers, ct);
        result.OutputFormat ??= "jpeg";
        return result;
    }
}
