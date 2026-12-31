using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

// Shared OpenAI-shaped audio and Cohere-shaped reranking transports.
internal abstract class CompatibleInferenceProvider(IHttpClientFactory clients, IProviderCredentials credentials, string id)
    : CompatibleChatEmbeddingProvider(clients, credentials, id, ""), ISpeechProvider, ITranscriptionProvider,
      INativeAudioTranscriptionProvider, IChatAudioRoutingProvider, IRerankingProvider
{
    private static readonly IReadOnlySet<string> RerankFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "model", "query", "documents", "texts", "top_n" };
    private static readonly IReadOnlySet<string> AudioFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "model", "file", "audio", "language", "stream" };
    private static readonly IReadOnlySet<string> SpeechControls = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "input", "model", "stream", "stream_format" };
    private static readonly IReadOnlySet<string> NoQueryFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public abstract bool IsSpeechModel(string model);
    public abstract bool IsTranscriptionModel(string model);

    public virtual async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = NativeOptionsPayload.Build(request, ProviderId, Json, mediaOptions: true, legacyMetadata: true);
        var options = NativeMediaOptions.Read(ProviderId, request.AdditionalProperties, SpeechControls, legacyMetadata: true);
        foreach (var name in new[] { "voice", "speed", "response_format" })
            if (options.TryGetValue(name, out var value)) body.TryAdd(name, value);
        if (body.GetValueOrDefault("stream_format") is { ValueKind: JsonValueKind.String } format && format.GetString() != "audio")
            throw new ProviderRequestException("This speech endpoint returns audio bytes, not events.", 422);
        body.Remove("stream_format");
        using var client = CreateClient();
        using var content = JsonContent.Create(body, options: Json);
        return await SendAsync(client, HttpMethod.Post, "audio/speech", content, "Bearer", ApiKey(), headers, ct);
    }

    protected virtual bool FixedTranscriptionLanguage => false;
    protected virtual string TranscriptionPath(IReadOnlyDictionary<string, JsonElement> fields) => "audio/transcriptions";
    protected virtual IReadOnlySet<string> TranscriptionQueryFields => NoQueryFields;

    public virtual async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = NativeMediaOptions.Read(ProviderId, options, AudioFields, legacyMetadata: true);
        using var form = new MultipartFormDataContent();
        var multipart = new JsonObject();
        foreach (var (name, value) in fields)
            if (!TranscriptionQueryFields.Contains(name) && value.ValueKind != JsonValueKind.Undefined) multipart[name] = Copy(value);
        multipart["model"] = model;
        if (!FixedTranscriptionLanguage && language is not null) multipart["language"] = language;
        AddFields(form, multipart);
        AddFile(form, "file", audio, mediaType, fileName);
        using var client = CreateClient();
        using var upstream = await SendAsync(client, HttpMethod.Post, TranscriptionPath(fields), form, "Bearer", ApiKey(), headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        return new()
        {
            Text = TranscriptText(raw), Language = String(raw, "language") ?? (FixedTranscriptionLanguage ? null : language),
            DurationInSeconds = Number(raw, "duration"),
            Segments = Array(Property(raw, "segments")).Where(item => Number(item, "start") is not null && Number(item, "end") is not null)
                .Select(item => new TranscriptionSegment { Text = String(item, "text") ?? "", StartSecond = Number(item, "start")!.Value, EndSecond = Number(item, "end")!.Value }).ToArray(),
            ProviderMetadata = NativeMediaOptions.Metadata(ProviderId, raw), Response = new() { ModelId = model, Body = raw }
        };
    }

    protected virtual string TranscriptText(JsonElement raw)
        => String(raw, "text") ?? throw new JsonException($"Missing {ProviderId} transcript text.");

    public virtual Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ForwardTranscriptionAsync(model, request, headers, ct);

    protected async Task<HttpResponseMessage> ForwardTranscriptionAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct,
        IReadOnlyDictionary<string, JsonElement>? query = null, bool adaptResponseFormat = false)
    {
        if (request.Files.Count != 1 || request.Files.GetFile("file") is not { Length: > 0 } file)
            throw new ProviderRequestException("Transcription requires one audio file.");
        if (string.Equals(request["stream"], "true", StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("This provider does not support streaming file transcription.", 422);
        using var form = new MultipartFormDataContent();
        foreach (var (name, values) in request)
        {
            if (AudioFields.Contains(name) && (FixedTranscriptionLanguage || !name.Equals("language", StringComparison.OrdinalIgnoreCase))) continue;
            if (adaptResponseFormat && name.Equals("response_format", StringComparison.OrdinalIgnoreCase)) continue;
            if (TranscriptionQueryFields.Contains(name)) continue;
            foreach (var value in values) form.Add(new StringContent(value ?? ""), name);
        }
        form.Add(new StringContent(model), "model");
        AddFile(form, "file", file);
        using var client = CreateClient();
        return await SendAsync(client, HttpMethod.Post, TranscriptionPath(query ?? new Dictionary<string, JsonElement>()), form,
            "Bearer", ApiKey(), headers, ct);
    }

    protected virtual bool ModelLessReranker => false;
    protected virtual bool LocalTopN => false;

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        return await RerankAsync(client, ProviderId, ApiKey(), request, headers, ct, ModelLessReranker, localTopN: LocalTopN);
    }

    internal static async Task<RerankingResponse> RerankAsync(HttpClient client, string provider, string key,
        RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct, bool modelLess = false,
        Func<JsonElement, string?>? errorCode = null, bool allowDocumentObjects = false, bool localTopN = false)
    {
        var documents = request.Documents?.Values ?? default;
        if (documents.ValueKind != JsonValueKind.Array || documents.GetArrayLength() == 0 || Array(documents).Any(x =>
            x.ValueKind != JsonValueKind.String && !(allowDocumentObjects && x.ValueKind == JsonValueKind.Object)))
            throw new ProviderRequestException(allowDocumentObjects ? "Expected strings or document objects." : "Reranking requires a nonempty array of strings.");
        if (request.TopN is <= 0) throw new ProviderRequestException("topN must be positive.");

        var body = NativeMediaOptions.ReadScoped(provider, request.ProviderOptions, RerankFields);
        NativeMediaOptions.Set(body, "query", request.Query);
        body[modelLess ? "texts" : "documents"] = documents;
        if (!modelLess)
        {
            NativeMediaOptions.Set(body, "model", request.Model);
            if (!localTopN && request.TopN is { } n) NativeMediaOptions.Set(body, "top_n", n);
        }
        var (raw, responseHeaders) = await NativeHttp.PostJsonAsync(client, "rerank", body, Bearer(key), headers, Json, ct, errorCode: errorCode);
        var results = modelLess ? raw : Property(raw, "results");
        if (results.ValueKind != JsonValueKind.Array) throw new JsonException($"Missing {provider} reranking results.");
        var ordered = localTopN ? Array(results).OrderByDescending(item => item.GetProperty("relevance_score").GetDouble()) : Array(results);
        var ranking = ordered.Take(request.TopN ?? int.MaxValue).Select(item => new RerankingRanking
        {
            Index = item.GetProperty("index").GetInt32(), RelevanceScore = item.GetProperty(modelLess ? "score" : "relevance_score").GetDouble()
        }).ToArray();
        return new()
        {
            Ranking = ranking, ProviderMetadata = NativeMediaOptions.Metadata(provider, raw),
            Response = new() { Body = raw, ModelId = String(raw, "model") ?? request.Model, Id = String(raw, "id"),
                Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(responseHeaders).Where(x => x.Value is not null)
                    .ToDictionary(x => x.Key, x => x.Value!) }
        };
    }

    protected static double? Number(JsonElement item, string name)
        => Property(item, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var number) ? number : null;

    protected Model DescribeModel(JsonElement item, string id, string type, ModelPricing? pricing = null)
    {
        var context = Property(item, "context_length");
        if (context.ValueKind != JsonValueKind.Number) context = Property(item, "context_window");
        var output = Property(item, "max_output_length");
        return new Model
        {
            Id = id, Type = type, Name = String(item, "display_name") ?? String(item, "name") ?? id,
            Description = String(item, "description"), OwnedBy = String(item, "owned_by") ?? ProviderId,
            Created = ProviderModelJson.ReadCreated(item), Pricing = pricing,
            ContextWindow = context.ValueKind == JsonValueKind.Number && context.TryGetInt32(out var size) ? size : null,
            MaxTokens = output.ValueKind == JsonValueKind.Number && output.TryGetInt32(out var limit) ? limit : ReadMaxTokens(item)
        };
    }

    protected static void CheckImageStreaming(bool? stream, int? partialImages)
    {
        if (stream == true || partialImages is > 0)
            throw new ProviderRequestException("This provider does not stream image generation.", 422);
    }
}
