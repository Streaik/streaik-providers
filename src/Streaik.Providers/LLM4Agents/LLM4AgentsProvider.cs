using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class LLM4AgentsRegistration
{
    public static IServiceCollection AddLLM4Agents(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, LLM4AgentsProvider.Id, "https://api.llm4agents.com/");
        PublicMediaDelivery.AddClient(services, LLM4AgentsProvider.Assets);
        return services.AddProvider<LLM4AgentsProvider>(LLM4AgentsProvider.Id);
    }
}

internal sealed class LLM4AgentsProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, "v1/"), IImageModelRoutingProvider,
      IStreamingSpeechProvider, IChatAudioRoutingProvider, ITranscriptionProvider, INativeAudioTranscriptionProvider
{
    internal const string Id = "llm4agents";
    internal const string Assets = Id + "-assets";
    private const string SpeechModel = "x-ai/grok-voice-tts-1.0";
    private const string ChargedCents = "X-Charged-Usd-Cents";
    private static readonly string[] ImageModels = ["x-ai/grok-imagine-image-quality", "google/gemini-3.1-flash-image",
        "openai/gpt-image-1-mini", "openai/gpt-image-1", "openai/gpt-image-2"];
    private readonly CompatibleTranscriptionEndpoints transcription = new(clients, credentials, Id,
        includeResponseMetadata: true, batchResponseFormat: null, sanitizeResponseMetadata: true, acceptPlainText: true);
    private Task<JsonElement>? catalog; // The provider is request-scoped; never share a BYOK catalog across requests.

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        var index = await (catalog ??= FetchCatalogAsync(key, ct));
        if (Property(index, "models") is not { ValueKind: JsonValueKind.Array } models)
            throw new JsonException("Missing LLM4Agents model catalog.");
        var seen = new HashSet<(string, string)>();
        foreach (var item in models.EnumerateArray())
        {
            if (String(item, "slug") is not { Length: > 0 } slug || Property(item, "active").ValueKind == JsonValueKind.False) continue;
            var price = ProviderPrices.ReadPair(item, "inputPricePer1M", "outputPricePer1M");
            if (price is not null) { price.Input /= 1_000_000m; price.Output /= 1_000_000m; }
            var types = Array(Property(item, "types")).Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()).ToArray();
            if (types.Length == 0) types = [String(item, "type")];
            foreach (var type in types.Select(type => ModelType(type, slug)).Where(type => type is not null).Distinct())
            {
                if (!seen.Add((slug, type!))) continue;
                yield return new() { Id = slug, Type = type!, Name = String(item, "displayName") ?? slug,
                    OwnedBy = String(item, "provider") ?? Id, Description = String(item, "description"),
                    ContextWindow = Integer(item, "contextWindow"), MaxTokens = Integer(item, "maxOutputTokens"), Pricing = price };
            }
        }
        if (seen.Add((SpeechModel, "speech"))) yield return new() { Id = SpeechModel, Name = "Grok Voice TTS 1.0", OwnedBy = "x-ai", Type = "speech" };
        foreach (var image in ImageModels)
            if (seen.Add((image, "image"))) yield return new() { Id = image, Name = image[(image.IndexOf('/') + 1)..], OwnedBy = Id, Type = "image" };
    }

    private static int? Integer(JsonElement source, string name) => Property(source, name) is { ValueKind: JsonValueKind.Number } number
        && number.TryGetInt32(out var count) && count > 0 ? count : null;

    private static string? ModelType(string? type, string slug) => type?.ToLowerInvariant() switch
    {
        "chat" or "text" or "language" or "chat_completion" => "language",
        "embedding" or "embeddings" => "embedding",
        "speech" or "tts" or "text-to-speech" => "speech",
        "transcription" or "stt" or "speech-to-text" => "transcription",
        "image" or "image_generation" => "image",
        null or "model" => ImageModels.Contains(slug, StringComparer.Ordinal) ? "image"
            : slug.Contains("embed", StringComparison.OrdinalIgnoreCase) ? "embedding"
            : IsTranscription(slug) ? "transcription" : IsSpeech(slug) ? "speech"
            : slug.Contains("video", StringComparison.OrdinalIgnoreCase) ? null : "language",
        _ => null
    };

    private static bool IsSpeech(string model) => model == SpeechModel || model.Contains("-tts", StringComparison.OrdinalIgnoreCase);
    private static bool IsTranscription(string model) => model.Contains("whisper", StringComparison.OrdinalIgnoreCase)
        || model.Contains("transcrib", StringComparison.OrdinalIgnoreCase) || model.Contains("-stt", StringComparison.OrdinalIgnoreCase);
    public bool IsSpeechModel(string model) => IsSpeech(model);
    public bool IsTranscriptionModel(string model) => IsTranscription(model);
    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct) => await ResolveTypeAsync(model, ct) == "image";

    internal async Task<string?> ResolveTypeAsync(string model, CancellationToken ct)
    {
        if (ImageModels.Contains(model, StringComparer.Ordinal)) return "image";
        if (IsSpeech(model)) return "speech";
        if (IsTranscription(model)) return "transcription";
        using var lookup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lookup.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            await foreach (var entry in ListModelsAsync(lookup.Token)) if (entry.Id == model) return entry.Type;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or IOException or OperationCanceledException) { }
        return null;
    }

    private async Task<JsonElement> FetchCatalogAsync(string key, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, "api/v1/models", Bearer(key), ct);
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        payload.Remove("stream_format");
        payload.Remove("stream");
        using var client = CreateClient();
        using var message = NativeHttp.Post("v1/audio/speech", payload, ChatAuth(), headers, Json, "audio/*");
        using var upstream = await NativeHttp.SendAsync(client, message, ct);
        var responseHeaders = NativeHttp.SafeResponseMetadataHeaders(upstream);
        var cost = Charge(Header(upstream, ChargedCents));
        var metadata = ReportedProviderCost.Attach(NativeMediaOptions.Metadata(Id,
            new { model = Header(upstream, "X-Model-Used"), requestId = Header(upstream, "X-Request-Id") }), cost);
        var content = upstream.Content;
        upstream.Content = null; // Transfer ownership of the unbuffered audio to the gateway.
        return new SpeechProviderResponse(content, metadata) { ResponseHeaders = responseHeaders };
    }

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcription.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcription.NativeAsync(model, request, headers, ct);

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Stream == true || request.PartialImages is > 0)
            throw new ProviderRequestException("LLM4Agents image generation is synchronous.", 422);
        var payload = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        payload.Remove("partial_images");
        using var client = CreateClient();
        using var message = NativeHttp.Post("v1/images/generations", payload, ChatAuth(), headers, Json, "application/json");
        using var upstream = await NativeHttp.SendAsync(client, message, ct);
        var body = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct), ApiKey());
        var format = String(Array(Property(body, "data")).FirstOrDefault(), "media_type") switch
        {
            "image/png" => "png", "image/jpeg" => "jpeg", "image/webp" => "webp", "image/svg+xml" => "svg", _ => request.OutputFormat ?? "png"
        };
        var result = CompatibleImageGeneration.ReadResult(body, Id, format, wrapProviderMetadata: true);
        var metadata = result.AdditionalProperties!["providerMetadata"].Deserialize<Dictionary<string, JsonElement>>()!;
        var cost = Charge(Header(upstream, ChargedCents)) ?? ReportedProviderCost.Amount(Property(Property(body, "usage"), "cost"));
        result.AdditionalProperties["providerMetadata"] = JsonSerializer.SerializeToElement(ReportedProviderCost.Attach(metadata, cost), Json);
        if (request.ResponseFormat != "url")
        {
            using var delivery = CreateClient(Assets);
            await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
        }
        return ImageProviderUsage.Capture(result, metadata[Id], NativeHttp.SafeResponseMetadataHeaders(upstream), JsonSerializer.SerializeToElement(new { cost }));
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("LLM4Agents has no compatible image edit endpoint.", 422);

    private static string? Header(HttpResponseMessage response, string name)
        => response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    private static decimal? Charge(string? cents) => cents is null ? null : ReportedProviderCost.Amount(JsonSerializer.SerializeToElement(cents)) / 100m;
}
