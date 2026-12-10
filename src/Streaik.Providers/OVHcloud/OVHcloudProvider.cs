using System.Globalization;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.OVHcloud;

public static class OVHcloudRegistration
{
    public static IServiceCollection AddOVHcloud(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, OVHcloudProvider.Id, "https://oai.endpoints.kepler.ai.cloud.ovh.net/v1/");
        return services.AddProvider<OVHcloudProvider>(OVHcloudProvider.Id);
    }
}

internal sealed class OVHcloudProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IResponsesProvider, IImageModelRoutingProvider,
        IStreamingImagesProvider, IStreamingSpeechProvider, IChatAudioRoutingProvider, ITranscriptionProvider, INativeAudioTranscriptionProvider,
        IEmbeddingMetadataProvider
{
    internal const string Id = "ovhcloud";
    private static readonly string[] SpeechModels = ["nvr-tts-en-us", "nvr-tts-es-es", "nvr-tts-de-de", "nvr-tts-it-it"];
    private static readonly string[] EmbeddingModels = ["bge-m3", "Qwen3-Embedding-8B"];
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "size", "response_format", "stream", "partial_images", "n", "seed", "images", "mask" };
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "text", "encoding", "voice", "instructions", "speed", "response_format", "stream", "stream_format" };
    private readonly BearerTextEndpoints text = new(clients, credentials, Id);
    private readonly CompatibleTranscriptionEndpoints transcription = new(clients, credentials, Id, path: "audio/transcriptions",
        includeResponseMetadata: true, batchResponseFormat: null, sanitizeResponseMetadata: true);

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (!seen.Add(model.Id)) continue;
            if (IsImageModel(model.Id)) model.Type = "image";
            else if (IsSpeechModel(model.Id)) model.Type = "speech";
            else if (IsTranscriptionModel(model.Id)) model.Type = "transcription";
            else if (IsEmbeddingModel(model.Id)) model.Type = "embedding";
            yield return model;
        }
        foreach (var model in SpeechModels)
            if (seen.Add(model)) yield return new() { Id = model, Name = model, Type = "speech", OwnedBy = "OVHcloud" };
        foreach (var model in EmbeddingModels)
            if (seen.Add(model)) yield return new() { Id = model, Name = model, Type = "embedding", OwnedBy = "OVHcloud" };
    }

    protected override ModelPricing? Pricing(JsonElement model)
        => ProviderPrices.ReadPair(Property(model, "pricing"), "input", "output");

    private static bool IsImageModel(string model) => model.Contains("stable-diffusion", StringComparison.OrdinalIgnoreCase);
    public Task<bool> IsImageModelAsync(string model, CancellationToken ct) => Task.FromResult(IsImageModel(model));
    public bool IsSpeechModel(string model) => SpeechModels.Contains(model, StringComparer.OrdinalIgnoreCase);
    public bool IsTranscriptionModel(string model) => model.Contains("whisper", StringComparison.OrdinalIgnoreCase);
    private static bool IsEmbeddingModel(string model) => model.Contains("embedding", StringComparison.OrdinalIgnoreCase)
        || model[(model.LastIndexOf('/') + 1)..].Equals("bge-m3", StringComparison.OrdinalIgnoreCase);

    public async Task<OpenAIEmbeddingResponse> EmbedAsync(OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => (await EmbedWithMetadataAsync(request, headers, ct)).Result;

    public async Task<(OpenAIEmbeddingResponse Result, JsonElement Body, Dictionary<string, string?> Headers)> EmbedWithMetadataAsync(
        OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, "embeddings",
            NativeOptionsPayload.Build(request, Id, Json), Bearer(ApiKey()), headers, Json, ct);
        if (Property(body, "data").ValueKind != JsonValueKind.Array) throw new JsonException("Missing OVHcloud embeddings.");
        var result = body.Deserialize<OpenAIEmbeddingResponse>(Json) ?? throw new JsonException("Missing OVHcloud embedding response.");
        result.Model = String(body, "model") ?? request.Model;
        return (result, body, NativeHttp.SafeResponseMetadataHeaders(upstream));
    }

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("OVHcloud image generation requires a prompt.");
        if (request.PartialImages is > 0) throw new ProviderRequestException("OVHcloud only returns completed images.", 422);
        var fields = NativeMediaOptions.Read(Id, request.AdditionalProperties, ImageControls);
        fields.Remove("aspect_ratio", out var aspect);
        var size = string.IsNullOrWhiteSpace(request.Size) ? ImageSize(aspect) : request.Size.Replace(':', 'x');
        NativeMediaOptions.Set(fields, "model", request.Model);
        NativeMediaOptions.Set(fields, "prompt", request.Prompt);
        NativeMediaOptions.Set(fields, "size", size);
        NativeMediaOptions.Set(fields, "response_format", "b64_json");
        using var client = CreateClient();
        var key = ApiKey();
        var (raw, upstreamHeaders) = await NativeHttp.PostJsonAsync(client, "images/generations", fields, Bearer(key), headers, Json, ct);
        var images = Array(Property(raw, "data")).Where(item => String(item, "b64_json") is { Length: > 0 })
            .Select(item => new OpenAIImageData { B64Json = String(item, "b64_json"), RevisedPrompt = String(item, "revised_prompt") }).ToList();
        if (images.Count == 0) throw new JsonException("OVHcloud did not return any images.");
        var info = Copy(NativeMediaOptions.SafeResult(raw, key))!.AsObject();
        if (info["data"] is JsonArray data)
            foreach (var item in data.OfType<JsonObject>()) { item.Remove("b64_json"); item.Remove("url"); }
        var metadata = new { body = info, headers = NativeHttp.SafeResponseMetadataHeaders(upstreamHeaders) };
        var extras = NativeMediaOptions.Metadata("providerMetadata", NativeMediaOptions.Metadata(Id, metadata));
        if (request.N is not null and not 1)
            extras["warnings"] = JsonSerializer.SerializeToElement(new[] { new { type = "unsupported", feature = "n", details = "OVHcloud returns one image per request." } }, Json);
        return new() { Created = ProviderModelJson.ReadCreated(raw) ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Size = size,
            OutputFormat = "png", Data = images, AdditionalProperties = extras,
            Usage = Property(raw, "usage") is { ValueKind: JsonValueKind.Object } usage ? usage.Deserialize<OpenAIImageUsage>(Json) : null };
    }

    private static string ImageSize(JsonElement aspect)
    {
        // Retain the legacy bounded size inference and square fallback.
        if (aspect.ValueKind == JsonValueKind.String && aspect.GetString()?.Split(':') is [var x, var y]
            && double.TryParse(x, NumberStyles.Float, CultureInfo.InvariantCulture, out var width) && double.IsFinite(width) && width > 0
            && double.TryParse(y, NumberStyles.Float, CultureInfo.InvariantCulture, out var height) && double.IsFinite(height) && height > 0)
        {
            var wide = Math.Round(1920 / width * height);
            if (wide is >= 1024 and <= 1080) return $"1920x{(int)wide}";
            var tall = Math.Round(1080 / height * width);
            if (tall is >= 1024 and <= 1920) return $"{(int)tall}x1080";
        }
        return "1024x1024";
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await GenerateImageAsync(request, headers, ct);
        foreach (var image in result.Data!.ToArray())
        {
            ct.ThrowIfCancellationRequested();
            result.Data = [image];
            yield return NativeMediaOptions.CompletedImage(result, edit: false);
        }
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("OVHcloud does not support image edits.", 422);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("OVHcloud does not support image edits.", 422);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var model = SpeechModels.FirstOrDefault(id => id.Equals(request.Model, StringComparison.OrdinalIgnoreCase));
        if (model is null || string.IsNullOrWhiteSpace(request.Input))
            throw new ProviderRequestException("OVHcloud speech requires a supported speech model and nonempty text.");
        var fields = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechControls);
        var language = fields.TryGetValue("language", out var rawLanguage) && rawLanguage.ValueKind == JsonValueKind.String ? rawLanguage.GetString() : null;
        fields.Remove("language");
        NativeMediaOptions.Set(fields, "text", request.Input);
        NativeMediaOptions.Set(fields, "encoding", 1);
        if (!fields.ContainsKey("sample_rate_hz")) NativeMediaOptions.Set(fields, "sample_rate_hz", 16000);
        if (request.Voice is not null || !fields.ContainsKey("voice_name")) NativeMediaOptions.Set(fields, "voice_name", request.Voice ?? "English-US.Female-1");
        if (!string.IsNullOrWhiteSpace(language)) NativeMediaOptions.Set(fields, "language_code", language.Trim());
        using var client = CreateClient();
        using var outbound = new HttpRequestMessage(HttpMethod.Post, $"https://{model}.endpoints.kepler.ai.cloud.ovh.net/api/v1/tts/text_to_audio")
        { Content = JsonContent.Create(fields, options: Json) };
        var key = ApiKey();
        outbound.Headers.Authorization = new("Bearer", key);
        outbound.Headers.Accept.ParseAdd("application/octet-stream");
        NativeHttp.ApplyHeaders(outbound, headers);
        using var response = await NativeHttp.SendAsync(client, outbound, ct);
        if (response.Content.Headers.ContentType?.MediaType is not (null or "application/octet-stream" or "audio/wav" or "audio/x-wav" or "audio/wave"))
            throw new JsonException("OVHcloud did not return WAV audio.");
        await response.Content.LoadIntoBufferAsync(25 * 1024 * 1024, ct);
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        if (bytes.Length == 0) throw new JsonException("OVHcloud returned empty speech audio.");
        var audio = new ByteArrayContent(bytes) { Headers = { ContentType = new("audio/wav") } };
        var metadata = NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(new { headers = NativeHttp.SafeResponseMetadataHeaders(response) }, Json), key);
        return new SpeechProviderResponse(audio, new() { [Id] = metadata });
    }

    // OVH returns a completed WAV. The existing gateway adapter frames its bytes for OpenAI SSE.
    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = NativeMediaOptions.Read(Id, options, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "model", "file", "stream" });
        if (fields.ContainsKey("timestamp_granularities") || fields.ContainsKey("timestamp_granularities[]") || fields.ContainsKey("timestampGranularities"))
            NativeMediaOptions.Set(fields, "response_format", "verbose_json");
        return transcription.TranscribeAsync(model, audio, mediaType, fileName, language, fields, headers, ct);
    }

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcription.NativeAsync(model, request, headers, ct, emulateStreaming: true, bracketArrays: true);
}
