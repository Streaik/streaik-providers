using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class LuxiaProviderRegistration
{
    public static IServiceCollection AddLuxia(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, LuxiaProvider.Id, "https://bridge.luxiacloud.com/luxia/v1/");
        return services.AddProvider<LuxiaProvider>(LuxiaProvider.Id);
    }
}

internal sealed class LuxiaProvider(IHttpClientFactory clients, IProviderCredentials credentials) : IModelListingProvider,
    IChatCompletionsProvider, INativeChatOptionsProvider, IEmbeddingMetadataProvider, IRerankingProvider, ISpeechProvider, IChatAudioRoutingProvider
{
    internal const string Id = "luxia", Parse = "document-parse";
    private const string Speech = "text-to-speech";
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase) { "model", "input", "stream_format" };
    internal Action<object>? NativeUsageObserver { get; set; }
    public bool UsesScopedChatOptions => true;
    public bool IsSpeechModel(string model) => model == Speech;
    public bool IsTranscriptionModel(string model) => false;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        await Task.CompletedTask;
        foreach (var model in StaticModelListing.Read(Id, ct)) yield return model;
        yield return new() { Id = Parse, Name = "LUXIA Document Parse", Type = "language", OwnedBy = "LUXIA" };
        yield return new() { Id = Speech, Name = "LUXIA Text to Speech", Type = "speech", OwnedBy = "LUXIA" };
    }

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        NativeTextTask.Validate(request);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        if (request.Model == Parse)
        {
            var files = NativeDocumentChat.Read(request, allowUrl: false);
            var options = NativeDocumentChat.Options(request, Id, ["file"]);
            var fields = new JsonObject { ["output_mode"] = StringOption(options, "output_mode") ?? "md", ["ocr"] = StringOption(options, "ocr") };
            var parsed = await NativeDocumentChat.PostFilesAsync(client, Id, Parse, Parse, "apikey", key, headers, files, "file", fields, "content", ct);
            NativeUsageObserver?.Invoke(new { input_documents = files.Length });
            return parsed;
        }
        if (!StaticModelListing.Read(Id, ct).Any(model => model.Type == "language" && model.Id == request.Model))
            throw new ProviderRequestException("Unknown Luxia chat model.", 422);
        var payload = new
        {
            model = request.Model, messages = request.Messages.Select(message => new { role = message.Role, content = NativeTextTask.Text(message.Content) }).ToArray(),
            temperature = request.Temperature, top_p = request.TopP, frequency_penalty = request.FrequencyPenalty,
            max_completion_tokens = request.MaxCompletionTokens ?? request.MaxTokens, stream = false
        };
        var raw = SafeResult(await NativeHttp.PostAsync<object, JsonElement>(client, "chat", payload, h => h.Add("apikey", key), headers, Json, ct), key);
        var choice = MediaHttp.Array(Property(raw, "choices")).FirstOrDefault();
        var text = String(Property(choice, "message"), "content") ?? throw new JsonException("Missing Luxia assistant message.");
        var result = NativeTextTask.Result(request.Model, Id, text, raw);
        result.Id = String(raw, "id") ?? result.Id;
        if (NativeUsage(raw) is { ValueKind: JsonValueKind.Object } usage
            && Property(usage, "prompt_tokens").ValueKind == JsonValueKind.Number && Property(usage, "completion_tokens").ValueKind == JsonValueKind.Number
            && usage.Deserialize<ChatCompletionUsage>(Json) is { PromptTokens: >= 0, CompletionTokens: >= 0 } tokens
            && tokens.TotalTokens == (long)tokens.PromptTokens + tokens.CompletionTokens)
            result.Usage = tokens;
        return result;
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        yield return NativeTextTask.Completed(await CompleteChatAsync(request, headers, ct));
    }

    public async Task<OpenAIEmbeddingResponse> EmbedAsync(OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => (await EmbedWithMetadataAsync(request, headers, ct)).Result;

    public async Task<(OpenAIEmbeddingResponse Result, JsonElement Body, Dictionary<string, string?> Headers)> EmbedWithMetadataAsync(
        OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Model != "luxia-embedding" || request.Dimensions is not null || request.EncodingFormat is not (null or "float"))
            throw new ProviderRequestException("Luxia embeddings use luxia-embedding with fixed dimensions and float output.", 422);
        JsonElement[] inputs = request.Input.ValueKind == JsonValueKind.String ? [request.Input] : MediaHttp.Array(request.Input).ToArray();
        if (inputs.Length == 0 || inputs.Any(i => i.ValueKind != JsonValueKind.String))
            throw new ProviderRequestException("Luxia requires text inputs.", 422);
        using var client = clients.CreateClient(Id);
        var key = RequiredKey(credentials, Id);
        var (body, responseHeaders) = await NativeHttp.PostJsonAsync(client, "embedding", new { inputs }, h => h.Add("apikey", key), headers, Json, ct);
        var result = body.Deserialize<OpenAIEmbeddingResponse>(Json) ?? throw new JsonException("Missing Luxia embeddings.");
        if (result.Data?.Count() != inputs.Length || result.Data.Any(d => d.Embedding.ValueKind != JsonValueKind.Array || d.Embedding.GetArrayLength() == 0))
            throw new JsonException("Incomplete Luxia embeddings.");
        result.Model = request.Model;
        return (result, SafeResult(body, key), NativeHttp.SafeResponseMetadataHeaders(responseHeaders));
    }

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Model != "luxia-rerank-2501" || request.Documents?.Values is not { ValueKind: JsonValueKind.Array } documents
            || documents.GetArrayLength() == 0 || documents.EnumerateArray().Any(d => d.ValueKind != JsonValueKind.String))
            throw new ProviderRequestException("Use luxia-rerank-2501 with text documents.", 422);
        var options = request.ProviderOptions?.GetValueOrDefault(Id) ?? default;
        var payload = new JsonObject { ["model"] = request.Model, ["query"] = request.Query, ["documents"] = Copy(documents) };
        if (request.TopN is { } top) payload["top_k"] = top;
        else if (Property(options, "top_k") is { ValueKind: JsonValueKind.Number } k) payload["top_k"] = Copy(k);
        if (String(options, "lang") is { } lang) payload["lang"] = lang;
        using var client = clients.CreateClient(Id);
        var key = RequiredKey(credentials, Id);
        var (body, responseHeaders) = await NativeHttp.PostJsonAsync(client, "rerank", payload, h => h.Add("apikey", key), headers, Json, ct);
        var safe = SafeResult(body, key);
        if (Property(safe, "results") is not { ValueKind: JsonValueKind.Array } results) throw new JsonException("Missing Luxia rankings.");
        var ranking = results.EnumerateArray().Select(item => new RerankingRanking
        {
            Index = Property(item, "index") is { ValueKind: JsonValueKind.Number } i && i.TryGetInt32(out var index) && index >= 0 && index < documents.GetArrayLength()
                ? index : throw new JsonException("Invalid Luxia ranking index."),
            RelevanceScore = Property(item, "score") is { ValueKind: JsonValueKind.Number } score ? score.GetDouble() : throw new JsonException("Missing Luxia score.")
        }).ToArray();
        NativeUsageObserver?.Invoke(new { input_documents = documents.GetArrayLength() });
        return new() { Ranking = ranking, ProviderMetadata = Metadata(Id, safe), Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow,
            Body = safe, Headers = NativeHttp.SafeResponseMetadataHeaderValues(responseHeaders) } };
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var options = Read(Id, request.AdditionalProperties, SpeechControls, legacyMetadata: true);
        var voice = request.Voice ?? options.GetValueOrDefault("voice").ToString();
        var language = StringOption(options, "lang") ?? StringOption(options, "language");
        if (!IsSpeechModel(request.Model) || !int.TryParse(voice, out var speaker) || speaker < 0 || string.IsNullOrWhiteSpace(language))
            throw new ProviderRequestException("Luxia text-to-speech requires a numeric voice and lang.", 422);
        var format = request.ResponseFormat ?? StringOption(options, "response_format") ?? "wav";
        if (format is not ("wav" or "mp3" or "pcm" or "flac") || StringOption(options, "return_type") is not (null or "wav"))
            throw new ProviderRequestException("Luxia requires a binary speech format.", 422);
        var payload = new JsonObject { ["input"] = request.Input, ["voice"] = speaker, ["lang"] = language, ["response_format"] = format };
        foreach (var field in new[] { "stream", "tempo", "pad_silence", "gain_db", "sample_rate", "return_type" })
            if (options.TryGetValue(field, out var value)) payload[field] = Copy(value);
        if (request.Speed is { } speed) payload["tempo"] = speed;
        using var client = clients.CreateClient(Id);
        using var message = NativeHttp.Post(Speech, payload, h => h.Add("apikey", RequiredKey(credentials, Id)), headers, Json, "audio/*");
        using var response = await NativeHttp.SendAsync(client, message, ct);
        if (response.Content.Headers.ContentType?.MediaType is null or "application/octet-stream")
            response.Content.Headers.ContentType = new(format == "mp3" ? "audio/mpeg" : $"audio/{format}");
        NativeUsageObserver?.Invoke(new { input_characters = request.Input.Length });
        return SpeechProviderResponse.TakeAudio(response, payload);
    }
}
