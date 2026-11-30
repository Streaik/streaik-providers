using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class RegoloAIProviderRegistration
{
    public static IServiceCollection AddRegoloAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, RegoloAIProvider.Id, "https://api.regolo.ai/");
        return services.AddProvider<RegoloAIProvider>(RegoloAIProvider.Id);
    }
}

internal sealed class RegoloAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, "regoloai", "v1/"), IRerankingProvider,
      IImageProvider, IStreamingImagesProvider, ITranscriptionProvider, INativeAudioTranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "regoloai";
    private const string TranscriptionModel = "faster-whisper-large-v3";
    private static readonly (string Id, string Type)[] MediaModels =
        [("Qwen-Image", "image"), ("Qwen3-Reranker-4B", "reranking"), (TranscriptionModel, "transcription")];

    private static readonly HashSet<string> ImageFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "n", "size", "stream", "partial_images", "image", "mask", "files", "seed" };
    private static readonly HashSet<string> RerankFields = new(StringComparer.OrdinalIgnoreCase) { "model", "query", "documents", "top_n" };
    private static readonly HashSet<string> TranscriptionFields = new(StringComparer.OrdinalIgnoreCase) { "model", "file", "stream", "response_format" };

    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        using var client = CreateClient();
        // Regolo's discovery endpoint is public and outside /v1.
        return await NativeHttp.GetAsync<JsonElement>(client, "models", static _ => { }, ct);
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        foreach (var (id, type) in MediaModels)
            yield return new Model { Id = id, Name = id, Type = type, OwnedBy = "Regolo AI" };
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (MediaModels.Any(known => known.Id == model.Id)) continue;
            if (model.Type == "model") model.Type = "language";
            yield return model;
        }
    }

    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => model == TranscriptionModel;

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, ImageFields);
        var payload = ToObject(options);
        payload["model"] = request.Model;
        payload["prompt"] = request.Prompt;
        if (request.N is { } n) payload["n"] = n;
        if (request.Size is { } size) payload["size"] = size;
        if (request.AdditionalProperties?.GetValueOrDefault("aspect_ratio") is { ValueKind: JsonValueKind.String } aspect)
            payload["aspect_ratio"] = Copy(aspect);
        using var client = CreateClient();
        var (body, _) = await NativeHttp.PostJsonAsync(client, CompatiblePath("images/generations"), payload, Bearer(ApiKey()), headers, Json, ct);
        return CompatibleImageGeneration.ReadResult(body, Id, "png");
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Regolo AI does not support image editing.", 422);

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (request.N is not (null or 1)) throw new ProviderRequestException("Regolo AI image streaming requires one image.");
        yield return NativeMediaOptions.CompletedImage(await GenerateImageAsync(request, headers, ct), edit: false);
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Regolo AI does not support image editing.", 422);

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var docs = request.Documents?.Values ?? default;
        if (docs.ValueKind != JsonValueKind.Array || docs.GetArrayLength() == 0 || Array(docs).Any(doc => doc.ValueKind != JsonValueKind.String))
            throw new ProviderRequestException("Regolo AI reranking requires a nonempty array of strings.");
        if (request.TopN is <= 0) throw new ProviderRequestException("topN must be positive.");
        var body = ToObject(NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, RerankFields));
        body["model"] = request.Model;
        body["query"] = TagQuery(request.Query);
        body["documents"] = JsonSerializer.SerializeToNode(Array(docs).Select(doc =>
        {
            var text = doc.GetString()!.Trim();
            return text.Contains("<Document>:", StringComparison.OrdinalIgnoreCase) ? text : $"<Document>: {text}";
        }));
        if (request.TopN is { } n) body["top_n"] = n;
        using var client = CreateClient();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "rerank", body, Bearer(ApiKey()), headers, Json, ct);
        var results = Property(raw, "results");
        if (results.ValueKind != JsonValueKind.Array) throw new JsonException("Regolo AI reranking response has no results array.");
        var ranking = Array(results).Select(item => new RerankingRanking
        {
            Index = item.GetProperty("index").GetInt32(), RelevanceScore = item.GetProperty("relevance_score").GetDouble()
        }).OrderByDescending(item => item.RelevanceScore).Take(request.TopN ?? int.MaxValue).ToArray();
        return new() { Ranking = ranking, ProviderMetadata = NativeMediaOptions.Metadata(Id, raw), Response = new()
        {
            ModelId = request.Model, Id = String(raw, "id"), Body = raw, Timestamp = DateTime.UtcNow,
            Headers = NativeHttp.SafeResponseMetadataHeaders(upstream).Where(x => x.Value is not null).ToDictionary(x => x.Key, x => x.Value!)
        } };
    }

    private static string TagQuery(string query)
    {
        const string tag = "<Query>:";
        var text = query.Trim();
        if (text.Contains("<Instruct>:", StringComparison.OrdinalIgnoreCase) && text.Contains(tag, StringComparison.OrdinalIgnoreCase)) return text;
        if (text.StartsWith(tag, StringComparison.OrdinalIgnoreCase)) text = text[tag.Length..].Trim();
        return $"<Instruct>: Given a query, retrieve relevant passages that answer the query\n{tag} {text}";
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var raw = await TranscribeCoreAsync(model, audio, mediaType, fileName, language, options, headers, ct);
        return new() { Text = Transcript(raw), Language = String(raw, "language") ?? language, Segments = [],
            ProviderMetadata = NativeMediaOptions.Metadata(Id, raw), Response = new() { ModelId = model, Body = raw } };
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Files.Count != 1 || request.Files.GetFile("file") is not { Length: > 0 } file)
            throw new ProviderRequestException("Regolo AI transcription requires one audio file.");
        var stream = string.Equals(request["stream"], "true", StringComparison.OrdinalIgnoreCase);
        var format = request["response_format"].ToString();
        if (format is not ("" or "json" or "verbose_json" or "text") || stream && format is not ("" or "json"))
            throw new ProviderRequestException("Unsupported Regolo AI transcription response format.");
        var options = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (key, value) in request)
        {
            if (TranscriptionFields.Contains(key)) continue;
            try { options[key] = key is Id or "providerOptions" ? JsonSerializer.Deserialize<JsonElement>(value.ToString()) : JsonSerializer.SerializeToElement(value.ToString()); }
            catch (JsonException) { throw new ProviderRequestException($"'{key}' must be valid JSON."); }
        }
        await using var audio = file.OpenReadStream();
        var raw = await TranscribeCoreAsync(model, audio, file.ContentType, file.FileName, request["language"], options, headers, ct);
        var text = Transcript(raw);
        if (format == "text") return new(HttpStatusCode.OK) { Content = new StringContent(text) };
        if (!stream) return new(HttpStatusCode.OK) { Content = System.Net.Http.Json.JsonContent.Create(raw) };
        var delta = text.Length == 0 ? "" : Frame(new { type = "transcript.text.delta", delta = text });
        return new(HttpStatusCode.OK) { Content = new StringContent(delta + Frame(new { type = "transcript.text.done", text }), System.Text.Encoding.UTF8, "text/event-stream") };

        static string Frame(object value) => $"data: {JsonSerializer.Serialize(value, Json)}\n\n";
    }

    private async Task<JsonElement> TranscribeCoreAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent();
        var fields = ToObject(NativeMediaOptions.Read(Id, options, TranscriptionFields));
        if (!string.IsNullOrWhiteSpace(language)) fields["language"] = language;
        fields["model"] = model;
        AddFields(form, fields);
        AddFile(form, "file", audio, mediaType, fileName);
        using var client = CreateClient();
        using var upstream = await SendAsync(client, HttpMethod.Post, CompatiblePath("audio/transcriptions"), form, "Bearer", ApiKey(), headers, ct);
        return await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
    }

    private static string Transcript(JsonElement raw) => String(raw, "text") ?? throw new JsonException("Regolo AI transcription response has no text.");
}
