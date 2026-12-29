using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class AxForgeRegistration
{
    public static IServiceCollection AddAxForge(this IServiceCollection services)
    {
        services.AddMemoryCache();
        ProviderServiceCollectionExtensions.AddClient(services, AxForgeProvider.Id, static (_, client) =>
        {
            client.BaseAddress = new Uri("https://api.axforge.ai/v1/");
            client.Timeout = TimeSpan.FromMinutes(10);
        });
        PublicMediaDelivery.AddClient(services, AxForgeProvider.Assets);
        return services.AddProvider<AxForgeProvider>(AxForgeProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class AxForgeProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleInferenceProvider(clients, credentials, Id), IResponsesProvider, IMessagesProvider,
        IDecisionsProvider, IImageModelRoutingProvider, IStreamingImagesProvider, IStreamingSpeechProvider
{
    internal const string Id = "axforge", Assets = "axforge-assets", Ocr = "ocr-eu", VisionOcr = "ovisocr3";
    private const string Music = "ace-step-1.5-xl";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id,
        defaultAnthropicVersion: "2023-06-01", providerOptionsEnvelope: true, legacyMetadata: true);
    private readonly XevDecisions decisions = new(clients, credentials);

    protected override bool HasPublicCatalog => true;
    protected override bool AcceptChatOptionEnvelopes => true;
    protected override void PrepareCompatibleRequest(ChatCompletionOptions request) { }

    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(key)) return await PublicCatalogAsync(ct);
        var scoped = await base.FetchModelsAsync(key, ct);
        var entries = Array(scoped.ValueKind == JsonValueKind.Array ? scoped : Property(scoped, "data")).ToArray();
        if (entries.Length == 0 || entries.All(row => String(row, "type") is not null && String(row, "display_name") is not null)) return scoped;
        try
        {
            var metadata = Array(Property(await PublicCatalogAsync(ct), "data"))
                .Where(row => String(row, "id") is not null).ToLookup(row => String(row, "id"), StringComparer.Ordinal);
            return JsonSerializer.SerializeToElement(entries.Select(entry =>
            {
                var published = metadata[String(entry, "id")].FirstOrDefault();
                if (published.ValueKind != JsonValueKind.Object || entry.ValueKind != JsonValueKind.Object) return entry;
                var merged = published.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
                foreach (var field in entry.EnumerateObject()) if (field.Value.ValueKind != JsonValueKind.Null) merged[field.Name] = field.Value;
                return JsonSerializer.SerializeToElement(merged, Json);
            }), Json);
        }
        catch (Exception error) when (!ct.IsCancellationRequested && error is HttpRequestException or JsonException or OperationCanceledException)
        {
            return scoped;
        }
    }

    private async Task<JsonElement> PublicCatalogAsync(CancellationToken ct)
    {
        const string key = "axforge-public-models";
        if (cache.TryGetValue<JsonElement>(key, out var cached)) return cached;
        using var client = CreateClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var result = await NativeHttp.GetAsync<JsonElement>(client, "public/models", static _ => { }, timeout.Token);
        if (Property(result, "data").ValueKind != JsonValueKind.Array) throw new JsonException("Missing AxForge public models.");
        cache.Set(key, result, TimeSpan.FromMinutes(5));
        return result;
    }

    protected override string ReadModelType(JsonElement row) => String(row, "type") switch
    {
        "chat" or "ocr" => "language",
        "embeddings" => "embedding",
        "rerank" => "reranking",
        "music" => "speech", // Streaik's audio-result route, selected only by the explicit ACE-Step model ID.
        "decision" or "image" or "speech" or "transcription" or "video" => String(row, "type")!,
        _ => String(row, "id") switch
        {
            "xev" or "xev-latest" => "decision",
            "qwen3-embedding-0.6b" => "embedding",
            "bge-reranker-v2-m3" => "reranking",
            "ernie-image-turbo" or "flux2-klein-4b" => "image",
            "whisper-base" => "transcription",
            { } id when IsSpeechModel(id) => "speech",
            _ => "language"
        }
    };

    protected override int? ReadMaxTokens(JsonElement row)
        => Property(row, "max_output_tokens") is { ValueKind: JsonValueKind.Number } max && max.TryGetInt32(out var count)
            ? count : base.ReadMaxTokens(row);

    public override bool IsSpeechModel(string model) => model is Music or "piper" or "piper-ljspeech" or "phonon-31m-en" or "kokoro-82m-v1.0" or "ming-3.0-tts-0.5b";
    public override bool IsTranscriptionModel(string model) => model == "whisper-base";
    public Task<bool> IsImageModelAsync(string model, CancellationToken ct) => Task.FromResult(model is "ernie-image-turbo" or "flux2-klein-4b");

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Model != Ocr) return await base.CompleteChatAsync(request, headers, ct);
        NativeTextTask.Validate(request);
        var fields = NativeDocumentChat.Options(request, Id, ["base64", "filename", "file", "model"]);
        var key = ApiKey();
        var results = new List<JsonElement>();
        var output = new List<string>();
        using var client = CreateClient();
        foreach (var file in NativeDocumentChat.Read(request, allowUrl: false))
        {
            var data = file.Base64!;
            if (data.Length / 4L * 3 - (data.EndsWith("==", StringComparison.Ordinal) ? 2 : data.EndsWith('=') ? 1 : 0) > 20_000_000)
                throw new ProviderRequestException("AxForge OCR accepts files up to 20 MB.", 413);
            NativeMediaOptions.Set(fields, "base64", data);
            NativeMediaOptions.Set(fields, "filename", file.Filename);
            var raw = await NativeHttp.PostAsync<object, JsonElement>(client, "ocr", fields, Bearer(key), headers, Json, ct);
            output.Add(String(raw, "text") ?? throw new JsonException("Missing AxForge OCR text."));
            results.Add(NativeMediaOptions.SafeResult(raw, key));
        }
        return NativeTextTask.Result(request.Model, Id, string.Join("\n\n", output), results.Count == 1 ? results[0] : results);
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (request.Model == Ocr) { yield return NativeTextTask.Completed(await CompleteChatAsync(request, headers, ct)); yield break; }
        await foreach (var part in base.StreamChatAsync(request, headers, ct)) yield return part;
    }

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);
    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);
    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);
    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);
    public Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => decisions.DecideAsync(request, headers, ct);
    public Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => decisions.DecideAsync(request, headers, ct);

    private sealed class XevDecisions(IHttpClientFactory clients, IProviderCredentials credentials) : SystemOneDecisionProvider(clients, credentials, Id)
    {
        protected override bool DirectResult => true;
        protected override string DecisionPath => "systemone";
        protected override Task ValidateModelAsync(string model, CancellationToken ct) => Task.CompletedTask;
        protected override JsonElement BuildPayload(DecisionRequest request, JsonElement state, JsonElement images, JsonElement textState,
            Dictionary<string, object> questions)
        {
            var fields = DecisionRequests.Options(request, Id).ToDictionary(field => field.Name, field => field.Value, StringComparer.Ordinal);
            NativeMediaOptions.Set(fields, "model", request.Model);
            fields["state"] = state;
            NativeMediaOptions.Set(fields, "questions", questions);
            return JsonSerializer.SerializeToElement(fields, Json);
        }

        protected override (JsonElement State, JsonElement Images, JsonElement TextState) MapState(DecisionRequest request)
        {
            var state = DecisionRequests.State(request, allowImages: false);
            return (state, default, state);
        }
    }
}
