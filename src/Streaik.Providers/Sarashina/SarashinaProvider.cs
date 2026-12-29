using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class SarashinaRegistration
{
    public static IServiceCollection AddSarashina(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SarashinaProvider.Id, "https://api.sarashina.ai/v1/");
        return services.AddProvider<SarashinaProvider>(SarashinaProvider.Id);
    }
}

internal sealed partial class SarashinaProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IRerankingProvider, IChatAudioRoutingProvider
{
    internal const string Id = "sarashina";
    private const string TranslationModel = "sarashina3.2-translate";
    private const string TextEmbeddingModel = "sarashina3-embedding";
    internal const string VisionEmbeddingModel = "sarashina3.2v-embedding";
    private const string SpeechModel = "sarashina3.2-tts";
    private const string TranscriptionModel = "sarashina3.2-asr";
    private static readonly HashSet<string> TranslationControls = new(StringComparer.OrdinalIgnoreCase) { "model", "text", "stream" };
    private static readonly HashSet<string> RerankControls = new(StringComparer.OrdinalIgnoreCase) { "model", "query", "documents", "top_n" };

    public bool IsSpeechModel(string model) => model == SpeechModel;
    public bool IsTranscriptionModel(string model) => model == TranscriptionModel;
    internal static bool IsTranslationModel(string model) => model == TranslationModel;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (model.Id != TranslationModel) yield return model;
        }
        // The native catalog explicitly excludes this model.
        yield return new() { Id = TranslationModel, Name = TranslationModel, Type = "language", OwnedBy = "sbintuitions", Tags = ["translate"] };
    }

    protected override string? ReadModelType(JsonElement model) => String(model, "id") switch
    {
        TextEmbeddingModel or VisionEmbeddingModel => "embedding",
        "sarashina3-rerank" => "reranking",
        SpeechModel => "speech",
        TranscriptionModel => "transcription",
        _ => base.ReadModelType(model) ?? "language"
    };

    public override Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => request.Model == TranslationModel ? TranslateAsync(request, headers, ct) : base.CompleteChatAsync(request, headers, ct);

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (request.Model == TranslationModel)
        {
            // Translation is batch-only upstream; the chat bridge can emit the completed result as one update.
            yield return NativeTextTask.Completed(await TranslateAsync(request, headers, ct));
            yield break;
        }
        await foreach (var part in base.StreamChatAsync(request, headers, ct)) yield return part;
    }

    private async Task<ChatCompletion> TranslateAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        NativeTextTask.Validate(request);
        if (request.NumberOfChoices is > 1 || request.ToolChoiceOption is ChatCompletionNamedToolChoice || request.ToolChoice is not (null or "none")
            || request.Messages.Any(message => message.ToolCalls?.Any() == true || message.ToolCallId is not null))
            throw new ProviderRequestException("Sarashina Translate accepts one text and does not support tools.", 422);
        var user = request.Messages.LastOrDefault(message => message.Role == "user");
        var text = user is null ? "" : NativeTextTask.Text(user.Content);
        if (string.IsNullOrWhiteSpace(text)) throw new ProviderRequestException("Sarashina Translate requires user text.");

        var body = NativeMediaOptions.Read(Id, request.AdditionalProperties, TranslationControls);
        NativeMediaOptions.Set(body, "text", text);
        using var client = CreateClient();
        var raw = await NativeHttp.PostAsync<object, JsonElement>(client, "translate", body, ChatAuth(), headers, Json, ct);
        return NativeTextTask.Result(request.Model, Id, String(raw, "translated_text") ?? throw new JsonException("Missing Sarashina translation."), raw);
    }

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
    {
        var body = base.EmbeddingPayload(request);
        // The SDK route supplies a values array, but the original text embedding model accepts one string.
        if (request.Model == TextEmbeddingModel && request.Input.ValueKind == JsonValueKind.Array && request.Input.GetArrayLength() == 1
            && request.Input[0].ValueKind == JsonValueKind.String)
            NativeMediaOptions.Set(body, "input", request.Input[0]);
        return body;
    }

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var documents = request.Documents.Values;
        if (documents.ValueKind != JsonValueKind.Array || documents.GetArrayLength() is < 1 or > 20
            || documents.EnumerateArray().Any(document => document.ValueKind != JsonValueKind.String))
            throw new ProviderRequestException("Sarashina reranking requires 1–20 text documents.");
        var body = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, RerankControls);
        NativeMediaOptions.Set(body, "model", request.Model);
        NativeMediaOptions.Set(body, "query", request.Query);
        NativeMediaOptions.Set(body, "documents", documents);
        using var client = CreateClient();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "rerank", body, ChatAuth(), headers, Json, ct);
        var scores = Property(Array(Property(raw, "data")).FirstOrDefault(), "result");
        if (scores.ValueKind != JsonValueKind.Array) throw new JsonException("Missing Sarashina reranking results.");
        return new()
        {
            Ranking = Array(scores).Take(request.TopN ?? int.MaxValue).Select(item => new RerankingRanking
            {
                Index = item.GetProperty("document_id").GetInt32(), RelevanceScore = item.GetProperty("score").GetDouble()
            }).ToArray(),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, raw),
            Response = new() { ModelId = String(raw, "model") ?? request.Model, Timestamp = DateTime.UtcNow, Body = raw,
                Headers = NativeHttp.SafeResponseMetadataHeaderValues(upstream) }
        };
    }
}
