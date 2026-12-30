using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class STTAIRegistration
{
    public static IServiceCollection AddSTTAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, STTAIProvider.Id, "https://api.stt.ai/v1/");
        return services.AddProvider<STTAIProvider>(STTAIProvider.Id);
    }
}

internal sealed class STTAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ITranscriptionProvider, IStreamingTranscriptionProvider, IChatAudioRoutingProvider,
      IChatCompletionsProvider, INativeChatOptionsProvider, IEmbeddingMetadataProvider
{
    internal const string Id = "sttai";
    // Neither text endpoint accepts a model. These names are local routing selectors only.
    private const string Translation = "MadLAD-400", Embedding = "all-MiniLM-L6-v2";
    private static readonly HashSet<string> Reserved = ["model", "file", "input", "messages", "stream"];

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        yield return new() { Id = Translation, Name = Translation, OwnedBy = Id, Type = "language", Tags = ["translate"] };
        yield return new() { Id = Embedding, Name = Embedding, OwnedBy = Id, Type = "embedding" };
        using var client = clients.CreateClient(Id);
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "models", static _ => { }, ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Array(Property(catalog, "models")))
        {
            var id = String(item, "id");
            if (string.IsNullOrWhiteSpace(id) || !seen.Add(id)) continue;
            yield return new() { Id = id, Name = String(item, "name") ?? id, Type = "transcription", OwnedBy = Id };
        }
    }

    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => model is not (Translation or Embedding);

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Select an STT.ai transcription model.", 422);
        var fields = NativeMediaOptions.Read(Id, options, Reserved, legacyMetadata: true);
        var format = fields.GetValueOrDefault("response_format").ToString() switch
        {
            "" or "json" or "verbose_json" => "json", "text" or "txt" => "txt", "srt" => "srt", "vtt" => "vtt",
            _ => throw new ProviderRequestException("STT.ai accepts json, txt, srt or vtt.", 422)
        };
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var form = new MultipartFormDataContent();
        AddFile(form, "file", audio, mediaType, fileName);
        form.Add(new StringContent(model), "model");
        form.Add(new StringContent(format), "response_format");
        if (!string.IsNullOrWhiteSpace(language)) fields["language"] = JsonSerializer.SerializeToElement(language);
        foreach (var name in new[] { "language", "diarize", "speakers" })
            if (fields.TryGetValue(name, out var value) && value.ValueKind != JsonValueKind.Null)
                form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
        using var response = await SendAsync(client, HttpMethod.Post, "transcribe", form, "Bearer", key, headers, ct);
        if (format != "json")
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            return new() { Text = text, Response = new() { ModelId = model, Timestamp = DateTime.UtcNow, Body = text,
                Headers = NativeHttp.SafeResponseMetadataHeaders(response) } };
        }
        var result = await HttpFileTranscription.ReadTextAsync(response, Id, model, key, "duration", ct);
        if (result.Response.Body is JsonElement raw)
        {
            result.Usage = NativeUsage(raw) ?? result.Usage;
            result.Segments = HttpFileTranscription.Timings(raw, "segments", "text").ToArray();
            result.Words = Array(Property(raw, "segments")).SelectMany(segment => HttpFileTranscription.Timings(segment, "words", "word")).ToArray();
        }
        return result;
    }

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => HttpFileTranscription.StreamAsync(this, request, headers, ct);

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Model != Translation) throw new ProviderRequestException("Select MadLAD-400 for translation.", 422);
        NativeTextTask.Validate(request);
        if (request.Messages.Any(m => m.ToolCalls?.Any() == true || m.ToolCallId is not null) || request.Functions?.Any() == true)
            throw new ProviderRequestException("Translation does not support tool calls.", 422);
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, Reserved, legacyMetadata: true);
        if (options.GetValueOrDefault("target") is not { ValueKind: JsonValueKind.String } target || string.IsNullOrWhiteSpace(target.GetString()))
            throw new ProviderRequestException("STT.ai translation requires target.", 422);
        // A batch can span consecutive user messages or separate text parts, not prior completed turns.
        var texts = new List<string>();
        foreach (var message in request.Messages)
        {
            if (message.Role == "assistant") texts.Clear();
            if (message.Role != "user") continue;
            if (message.Content.Text is { } text) texts.Add(text);
            else foreach (var part in message.Content.Parts ?? [])
                texts.Add(part is ChatMessageTextPart item ? item.Text : throw new ProviderRequestException("Translation accepts only text.", 422));
        }
        if (texts.Count == 0 || texts.Any(string.IsNullOrWhiteSpace)) throw new ProviderRequestException("Provide text to translate.", 422);
        var payload = new Dictionary<string, JsonElement> { ["target"] = target };
        if (options.TryGetValue("source", out var source)) payload["source"] = source;
        if (texts.Count == 1) payload["text"] = JsonSerializer.SerializeToElement(texts[0]);
        else payload["texts"] = JsonSerializer.SerializeToElement(texts);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var body = NativeMediaOptions.SafeResult(await NativeHttp.PostAsync<object, JsonElement>(client, "translate", payload,
            NativeHttp.Bearer(key), headers, Json, ct), key);
        var translated = texts.Count == 1 ? new[] { String(body, "translated_text") }
            : Array(Property(body, "translations")).Select(item => String(item, "translated_text")).ToArray();
        if (translated.Length != texts.Count || translated.Any(t => t is null)) throw new JsonException("Incomplete STT.ai translation.");
        return NativeTextTask.Result(request.Model, Id, string.Join('\n', translated), body);
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        yield return NativeTextTask.Completed(await CompleteChatAsync(request, headers, ct));
    }

    public async Task<OpenAIEmbeddingResponse> EmbedAsync(OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => (await EmbedWithMetadataAsync(request, headers, ct)).Result;

    public async Task<(OpenAIEmbeddingResponse Result, JsonElement Body, Dictionary<string, string?> Headers)> EmbedWithMetadataAsync(
        OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Model != Embedding || request.Dimensions is not (null or 384) || request.EncodingFormat is not (null or "float"))
            throw new ProviderRequestException("STT.ai embeddings require all-MiniLM-L6-v2 and 384-dimensional float output.", 422);
        var texts = request.Input.ValueKind == JsonValueKind.String ? new[] { request.Input } : Array(request.Input).ToArray();
        if (texts.Length == 0 || texts.Any(item => item.ValueKind != JsonValueKind.String))
            throw new ProviderRequestException("STT.ai embeddings require text or an array of texts.", 422);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var response = await SendAsync(client, HttpMethod.Post, "embed", JsonContent.Create(new { texts }), "Bearer", key, headers, ct);
        var body = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
        var vectors = Array(Property(body, "embeddings")).ToArray();
        if (ProviderModelJson.ReadInt32(body, "dimensions") != 384 || vectors.Length != texts.Length
            || vectors.Any(v => v.ValueKind != JsonValueKind.Array || v.GetArrayLength() != 384 || Array(v).Any(n => n.ValueKind != JsonValueKind.Number)))
            throw new JsonException("Invalid STT.ai embedding dimensions or batch size.");
        var result = new OpenAIEmbeddingResponse { Model = request.Model, Usage = null!,
            Data = vectors.Select((vector, index) => new OpenAIEmbeddingData { Index = index, Embedding = vector }).ToArray() };
        return (result, body, NativeHttp.SafeResponseMetadataHeaders(response).ToDictionary(h => h.Key, h => (string?)h.Value));
    }
}
