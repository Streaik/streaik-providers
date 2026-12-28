using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.TrueFoundry;

public static class TrueFoundryRegistration
{
    public static IServiceCollection AddTrueFoundry(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, TrueFoundryProvider.Id, "https://gateway.truefoundry.ai/");
        PublicMediaDelivery.AddClient(services, TrueFoundryProvider.Assets);
        return services.AddProvider<TrueFoundryProvider>(TrueFoundryProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class TrueFoundryProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleNativeGatewayText(clients, credentials, Id), IStreamingTranscriptionProvider, IStreamingSpeechEventsProvider,
      IRerankingProvider, IImageProvider, IStreamingImagesProvider
{
    internal const string Id = "truefoundry";
    internal const string Assets = "truefoundry-assets";
    private static readonly HashSet<string> RerankControls = new(StringComparer.OrdinalIgnoreCase) { "model", "query", "documents", "top_n" };
    private static readonly HashSet<string> SpeechOptions = new(StringComparer.Ordinal) { "voice", "speed", "response_format", "instructions" };

    protected override string ReadModelType(JsonElement row)
    {
        var type = String(row, "type") ?? String(row, "model_type");
        return type?.ToLowerInvariant() switch
        {
            "embeddings" => "embedding", "rerank" or "reranker" => "reranking", "tts" or "text-to-speech" => "speech",
            "stt" or "asr" or "speech-to-text" => "transcription", "image_generation" or "text-to-image" => "image",
            null or "model" or "chat" or "text" => "language", _ => type
        };
    }

    protected override ModelPricing? Pricing(JsonElement row)
        => ProviderPrices.ReadPair(Property(row, "pricing"), "input", "output");
    protected override bool NativeTranscriptStreaming => true;

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => Transcriptions.StreamAsync(request, headers, ct);

    public async IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Speech requires text input.");
        var key = ApiKey();
        var payload = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true, scopedOverrides: SpeechOptions);
        // Typed OpenAI fields win when both forms of the same option are supplied.
        if (request.Voice is { } voice) NativeMediaOptions.Set(payload, "voice", voice);
        if (request.Speed is { } speed) NativeMediaOptions.Set(payload, "speed", speed);
        if (request.ResponseFormat is { } format) NativeMediaOptions.Set(payload, "response_format", format);
        if (request.Instructions is { } instructions) NativeMediaOptions.Set(payload, "instructions", instructions);
        NativeMediaOptions.Set(payload, "stream_format", "sse");
        using var client = CreateClient();
        using var message = NativeHttp.Post("audio/speech", payload, Bearer(key), headers, Json, "text/event-stream");
        using var upstream = await NativeHttp.SendAsync(client, message, ct);
        if (upstream.Content.Headers.ContentType?.MediaType != "text/event-stream") throw new IOException("TrueFoundry did not return speech events.");
        yield return new SpeechStreamStartPart();
        await foreach (var frame in NativeHttp.ReadSseAsync<JsonElement>(upstream, Json, part => String(part, "type") is "speech.audio.done" or "error", ct))
        {
            var safe = NativeMediaOptions.SafeResult(frame, key);
            switch (String(frame, "type"))
            {
                case "speech.audio.delta" when String(safe, "audio") is { Length: > 0 } audio:
                    var fields = ToObject(safe);
                    fields.Remove("audio");
                    yield return new SpeechAudioPart { Audio = audio, ProviderMetadata = NativeMediaOptions.Metadata(Id, fields) };
                    break;
                case "speech.audio.done":
                    yield return new SpeechFinishPart { ProviderMetadata = NativeMediaOptions.Metadata(Id, safe) };
                    yield break;
                case "error": throw new IOException("TrueFoundry speech stream failed.");
            }
        }
        throw new IOException("TrueFoundry speech stream ended without completion.");
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("This provider supports OpenAI speech streaming only.", 422);

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var docs = request.Documents?.Values ?? default;
        if (docs.ValueKind != JsonValueKind.Array || docs.GetArrayLength() == 0 || docs.EnumerateArray().Any(doc => doc.ValueKind != JsonValueKind.String))
            throw new ProviderRequestException("TrueFoundry reranking requires a nonempty array of strings.");
        if (request.TopN is <= 0) throw new ProviderRequestException("topN must be positive.");
        var payload = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, RerankControls);
        NativeMediaOptions.Set(payload, "model", request.Model);
        NativeMediaOptions.Set(payload, "query", request.Query);
        NativeMediaOptions.Set(payload, "documents", docs);
        if (request.TopN is { } count) NativeMediaOptions.Set(payload, "top_n", count);
        var key = ApiKey();
        using var client = CreateClient();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "v2/rerank", payload, Bearer(key), headers, Json, ct);
        var safe = NativeMediaOptions.SafeResult(raw, key);
        var results = Property(safe, "results");
        if (results.ValueKind != JsonValueKind.Array) throw new JsonException("TrueFoundry did not return reranking results.");
        return new()
        {
            Ranking = results.EnumerateArray().Select(row => new RerankingRanking
            {
                Index = ProviderModelJson.ReadInt32(row, "index") is >= 0 and var index && index < docs.GetArrayLength()
                    ? index : throw new JsonException("Invalid TrueFoundry result index."),
                RelevanceScore = Score(row, "relevance_score") ?? Score(row, "relevanceScore") ?? Score(row, "score")
                    ?? throw new JsonException("Missing TrueFoundry relevance score.")
            }).ToArray(),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, safe),
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow, Id = String(safe, "id"), Body = safe,
                Headers = NativeHttp.SafeResponseMetadataHeaders(upstream).Where(field => field.Value is not null
                    && !field.Value.Contains(key, StringComparison.Ordinal)).ToDictionary(field => field.Key, field => field.Value!) }
        };
    }

    private static double? Score(JsonElement row, string name)
        => ProviderPrices.TokenPrice(Property(row, name)) is { } score ? (double)score : null;
}
