using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class FlexAIRegistration
{
    public static IServiceCollection AddFlexAI(this IServiceCollection services)
    {
        services.AddMemoryCache();
        ProviderServiceCollectionExtensions.AddClient(services, FlexAIProvider.Id, (sp, client) =>
        {
            var region = (sp.RequestSetting(FlexAIProvider.Id, "Region") ?? sp.GetService<IConfiguration>()?["Providers:flexai:Region"])
                ?.Trim().ToUpperInvariant();
            client.BaseAddress = new Uri(region switch
            {
                null or "" or "US" => "https://api.flex.ai/v1/",
                "EU" => "https://eu.api.flex.ai/v1/",
                _ => throw new ProviderRequestException("FlexAI Region must be US or EU.")
            });
        });
        return services.AddProvider<FlexAIProvider>(FlexAIProvider.Id);
    }
}

internal sealed class FlexAIProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleInferenceProvider(clients, credentials, Id), IResponsesProvider, IImageProvider, IVideoProvider
{
    internal const string Id = "flexai";
    internal const int VideoPollSeconds = 10;
    private readonly BearerTextEndpoints _responses = new(clients, credentials, Id, providerOptionsEnvelope: true);

    public override bool IsSpeechModel(string model) => model == "Kokoro-82M";
    public override bool IsTranscriptionModel(string model) => model == "whisper-large-v3-turbo";

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _responses.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _responses.StreamResponseAsync(request, headers, ct);

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        foreach (var item in await CatalogAsync(key, ct))
        {
            ct.ThrowIfCancellationRequested();
            if (String(item, "id") is not { Length: > 0 } id) continue;
            foreach (var type in ModelTypes(item)) yield return DescribeModel(item, id, type, Pricing(item));
        }
    }

    internal async Task<string?> ResolveModelTypeAsync(string model, CancellationToken ct)
    {
        if (IsSpeechModel(model)) return "speech";
        if (IsTranscriptionModel(model)) return "transcription";
        if (model == "MiniMax-H3") return "video";
        if (ConfiguredApiKey() is not { } key || string.IsNullOrWhiteSpace(key)) return null;
        try
        {
            var models = await CatalogAsync(key, ct);
            var item = models.FirstOrDefault(x => String(x, "id") == model);
            if (item.ValueKind == JsonValueKind.Undefined)
                item = models.FirstOrDefault(x => Array(Property(x, "aliases")).Any(alias => alias.ValueKind == JsonValueKind.String && alias.GetString() == model));
            return ModelTypes(item).FirstOrDefault();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            // Catalog failures must not block a conversational request; the inference route can still validate its model.
            return null;
        }
    }

    private async Task<JsonElement[]> CatalogAsync(string key, CancellationToken ct)
    {
        using var client = CreateClient();
        var cacheKey = (Id, client.BaseAddress, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))));
        if (cache.TryGetValue<JsonElement[]>(cacheKey, out var cached) && cached is not null) return cached;
        var raw = await NativeHttp.GetAsync<JsonElement>(client, "models", Bearer(key), ct);
        var data = Property(raw, "data");
        if (data.ValueKind != JsonValueKind.Array) throw new JsonException("Missing FlexAI model list.");
        var models = Array(data).ToArray();
        cache.Set(cacheKey, models, TimeSpan.FromMinutes(1));
        return models;
    }

    private static IEnumerable<string> ModelTypes(JsonElement item)
    {
        switch (String(item, "category"))
        {
            case "text": case "code": case "reasoning": case "vision": case "multimodal": yield return "language"; break;
            case "embedding": yield return "embedding"; break;
            case "rerank": yield return "reranking"; break;
            case "image": yield return "image"; break;
            case "video": yield return "video"; break;
            case "audio":
                var input = Array(Property(item, "input_modalities")).Any(x => x.ValueKind == JsonValueKind.String && x.GetString() == "audio");
                var output = Array(Property(item, "output_modalities")).Any(x => x.ValueKind == JsonValueKind.String && x.GetString() == "audio");
                if (input) yield return "transcription";
                if (output || !input) yield return "speech";
                break;
        }
    }

    protected override ModelPricing? Pricing(JsonElement model)
    {
        var info = Property(model, "pricing");
        if (String(info, "currency") is not (null or "USD")) return null;
        var pricing = ProviderPrices.ReadPair(info, "prompt", "completion");
        if (pricing is not null) pricing.InputCacheRead = ProviderPrices.TokenPrice(Property(info, "input_cache_read"));
        return pricing;
    }

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        CheckImageStreaming(request.Stream, request.PartialImages);
        if (request.ResponseFormat is not (null or "b64_json")) throw new ProviderRequestException("FlexAI only returns base64 images.", 422);
        var body = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        body.Remove("stream");
        body.Remove("partial_images");
        using var client = CreateClient();
        var result = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, OpenAIImagesResponse>(client, "images/generations", body,
            Bearer(ApiKey()), headers, Json, ct);
        result.OutputFormat ??= "png";
        return result;
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("FlexAI does not provide an image edits endpoint.", 422);

    private static readonly IReadOnlySet<string> VideoFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt" };

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Image is not null || request.InputReferences?.Any() == true || request.FrameImages?.Any() == true)
            throw new ProviderRequestException("FlexAI video generation accepts a text prompt, not media references.", 422);
        if (request.N is not (null or 1) || request.Seed is not null || request.Duration is not (null or 5)
            || request.Fps is not (null or 24) || request.GenerateAudio == false || request.AspectRatio is not null)
            throw new ProviderRequestException("FlexAI generates one five-second, 24 fps video with audio; only canvas dimensions can be adjusted.", 422);

        var body = NativeMediaOptions.Read(Id, request.ProviderOptions, VideoFields, legacyMetadata: true);
        NativeMediaOptions.Set(body, "model", request.Model);
        NativeMediaOptions.Set(body, "prompt", request.Prompt);
        if (request.Resolution is { } resolution)
        {
            var dimensions = resolution.Split('x', 'X');
            if (dimensions.Length != 2 || !int.TryParse(dimensions[0], out var width) || !int.TryParse(dimensions[1], out var height))
                throw new ProviderRequestException("FlexAI video resolution must be WIDTHxHEIGHT.");
            NativeMediaOptions.Set(body, "width", width);
            NativeMediaOptions.Set(body, "height", height);
        }
        using var client = CreateClient();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "videos/generations", body, Bearer(ApiKey()), headers, Json, ct);
        return new()
        {
            Operation = String(raw, "id") ?? throw new JsonException("Missing FlexAI video job ID."),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, raw), Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow,
                Headers = NativeHttp.SafeResponseMetadataHeaders(upstream).Where(x => x.Value is not null).ToDictionary(x => x.Key, x => x.Value!) }
        };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(operation) || !operation.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
            throw new ProviderRequestException("Invalid FlexAI video job ID.");
        using var client = CreateClient();
        using var upstream = await SendAsync(client, HttpMethod.Get, "videos/generations/" + operation, null, "Bearer", ApiKey(), headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        VideoOperationStatusResult status = String(raw, "status") switch
        {
            "queued" or "processing" => new VideoOperationPendingResult(),
            "failed" => new VideoOperationErrorResult { Error = String(Property(raw, "error"), "message") ?? "FlexAI video job failed." },
            "completed" => new VideoOperationCompletedResult { Videos = ReadVideos(raw) },
            _ => throw new JsonException("Unknown FlexAI video job status.")
        };
        var metadata = Copy(raw)!.AsObject();
        if (metadata["data"] is JsonArray assets)
            foreach (var asset in assets.OfType<JsonObject>()) asset.Remove("b64_json");
        status.ProviderMetadata = NativeMediaOptions.Metadata(Id, metadata);
        status.Response = new() { ModelId = String(raw, "model") ?? "", Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(upstream) };
        return status;
    }

    private static VideoOperationVideoData[] ReadVideos(JsonElement raw)
    {
        var clips = Array(Property(raw, "data")).Select(item => new VideoOperationVideoData
        {
            Type = "base64", MediaType = "video/mp4",
            Data = String(item, "b64_json") ?? throw new JsonException("Missing FlexAI video data.")
        }).ToArray();
        return clips.Length > 0 ? clips : throw new JsonException("The completed FlexAI job returned no video.");
    }
}
