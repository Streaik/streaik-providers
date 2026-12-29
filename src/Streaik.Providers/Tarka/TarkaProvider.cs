using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class TarkaRegistration
{
    public static IServiceCollection AddTarka(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, TarkaProvider.Id, (_, client) =>
        {
            client.BaseAddress = new Uri("https://tarka.rest/v1/");
            client.Timeout = TimeSpan.FromMinutes(121);
        });
        return services.AddProvider<TarkaProvider>(TarkaProvider.Id);
    }
}

internal sealed partial class TarkaProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IResponsesProvider, IDecisionsProvider, IRerankingProvider,
      IChatAudioRoutingProvider, IStreamingSpeechProvider, ITranscriptionProvider, IRawAudioTranscriptionProvider
{
    internal const string Id = "tarka";
    private const string Layout = "pp-doclayout-v3", Whisper = "whisper-large-v3", Translation = Whisper + "/translate";
    private static readonly HashSet<string> ChatOverrides = new(StringComparer.Ordinal)
    {
        "reasoning_effort", "response_format", "max_tokens", "max_completion_tokens", "temperature", "top_p", "seed",
        "logprobs", "top_logprobs", "stream_options", "parallel_tool_calls", "tool_choice", "frequency_penalty", "presence_penalty", "stop", "n", "user"
    };
    private static readonly HashSet<string> ResponseOverrides = new(StringComparer.Ordinal)
        { "reasoning", "text", "max_output_tokens", "temperature", "top_p", "top_logprobs", "stream_options", "parallel_tool_calls", "tool_choice", "user" };
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, providerOptionsEnvelope: true, scopedResponseOverrides: ResponseOverrides);

    internal static bool IsDocument(string model) => model is Layout or "glm-ocr" or "glm-ocr-nepali" or "paddleocr-vl-1.6"
        or "himalaya-ocr-0.96b" or "limbu-ocr" or "glyph-ocr";

    private static string Kind(string model) => model switch
    {
        "nemotron-3.5-embed-8b" => "embedding",
        "nemotron-3.5-rerank-8b" => "reranking",
        "pplx-decider-v1.3" or "mira-v1" or "perplexity/pplx-decider-v1.3" or "perplexity/pplx-decider-v1.3:free" => "decision",
        Whisper or "qwen3-asr" or "ampixa-newari-speech-recognition" or "rani-asr" or "rani-indicconformer"
            or "rani-nepali-asr" or "ratna-asr" or "naamche-kriti-telephony" or "shrota-swara" or "shrota-tiny-v9" => "transcription",
        "nepali-parler-tts" or "himalaya-tts-115m" or "qwen3-tts" or "kokoro" or "piper" or "ampixa-newa-tts"
            or "ampixa-tiny-swar" or "ampixa-voxcpm2-nepali" or "bantawa-tts" or "dhimal-tts" or "dua" or "eka-tts"
            or "eka-tts-v9" or "eka-tts-wave3" or "gurung-tts" or "kala-tts" or "kala-tts-v04" or "limbu-tts"
            or "news-tts" or "sano-tts" or "naamche-swar" or "vora-v1" or "sakhiya-2" or "sakhiya-laya"
            or "sakhiya-laya-en" or "sakhiya-studio-mini" or "sakhiya-2-lite" or "sakhiya-2-nano" or "sakhiya-2-femto"
            or "sakhiya-laya-bi" or "sakhiya-2-lite-bi" => "speech",
        _ => "language"
    };

    private static string[] Voices(string model) => model switch
    {
        "kokoro" => ["af_heart"],
        "sakhiya-laya-bi" or "sakhiya-2-lite-bi" => ["default", "sakhiya"],
        "piper" => ["default"],
        _ when model.StartsWith("sakhiya-", StringComparison.Ordinal) && Kind(model) == "speech" => ["default"],
        _ => []
    };

    protected override string ReadModelType(JsonElement row) => Kind(String(row, "id")!);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (!seen.Add(model.Id)) continue;
            yield return model;
            if (model.Id == Whisper)
                yield return new() { Id = Translation, Name = "Whisper Large v3 (to English)", Type = "transcription", OwnedBy = model.OwnedBy, Tags = ["translate"] };
            foreach (var voice in Voices(model.Id))
                yield return new() { Id = $"{model.Id}/{voice}", Name = $"{model.Name} · {voice}", Type = "speech", OwnedBy = model.OwnedBy, Tags = ["voice"] };
        }
    }

    // Utility access is per key. A published alias alone is never authorization to invoke it.
    private async Task RequireAliasAsync(string model, string kind, CancellationToken ct)
    {
        if (Kind(model) != kind) throw new ProviderRequestException($"Invalid Tarka {kind} model.", 422);
        var catalog = await FetchModelsAsync(ApiKey(), ct);
        if (Property(catalog, "data") is not { ValueKind: JsonValueKind.Array } entries) throw new JsonException("Missing Tarka models.");
        if (!Array(entries).Any(row => IsModelAvailable(row) && String(row, "id") == model))
            throw new ProviderRequestException("The selected Tarka model is not available for this key.", 404);
    }

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true, scopedOverrides: ChatOverrides);

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true);

    protected override async Task<string> RouteChatAsync(ChatCompletionOptions request, Dictionary<string, JsonElement> payload, CancellationToken ct)
    {
        await RequireAliasAsync(request.Model, "language", ct);
        return "chat/completions";
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await RequireAliasAsync(request.Model!, "language", ct);
        return await text.CreateResponseAsync(request, headers, ct);
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await RequireAliasAsync(request.Model!, "language", ct);
        await foreach (var part in text.StreamResponseAsync(request, headers, ct)) yield return part;
    }

    protected override async Task<(JsonElement Body, Dictionary<string, string?> Headers)> SendEmbeddingAsync(HttpClient client,
        Dictionary<string, JsonElement> body, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await RequireAliasAsync(body["model"].GetString()!, "embedding", ct);
        return await base.SendEmbeddingAsync(client, body, headers, ct);
    }

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await RequireAliasAsync(request.Model, "reranking", ct);
        using var client = CreateClient();
        return await CompatibleInferenceProvider.RerankAsync(client, Id, ApiKey(), request, headers, ct, allowDocumentObjects: true);
    }

    public async Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await RequireAliasAsync(request.Model, "decision", ct);
        using var client = CreateClient();
        return await KeyedDecisions.SendAsync(client, Id, ApiKey(), request, headers, ct);
    }

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await RequireAliasAsync(request.Model, "decision", ct);
        using var client = CreateClient();
        return await KeyedDecisions.SendSystemOneAsync(client, Id, ApiKey(), request, headers, ct);
    }
}
