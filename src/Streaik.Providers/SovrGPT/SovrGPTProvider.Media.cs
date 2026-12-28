using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class SovrGPTProvider
{
    private readonly CompatibleTranscriptionEndpoints transcriptions = new(clients, credentials, Id, path: "audio/transcriptions",
        batchResponseFormat: null, includeResponseMetadata: true, acceptPlainText: true, acceptSubtitles: true,
        sanitizeResponseMetadata: true, legacyMetadata: true, preserveJsonMultipart: true);
    private static readonly HashSet<string> RerankControls = new(StringComparer.OrdinalIgnoreCase) { "model", "query", "documents", "top_n" };
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase) { "model", "input", "stream", "stream_format", "streaming" };

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Speech requires text input.");
        var body = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechControls, legacyMetadata: true);
        var model = request.Model;
        const string separator = "/voice/";
        var index = model.LastIndexOf(separator, StringComparison.OrdinalIgnoreCase);
        var voice = index > 0 ? model[(index + separator.Length)..] : request.Voice;
        if (index > 0)
        {
            if (string.IsNullOrWhiteSpace(voice)) throw new ProviderRequestException("Speech voice IDs must use [model]/voice/[voice].");
            model = model[..index];
        }
        NativeMediaOptions.Set(body, "model", model);
        NativeMediaOptions.Set(body, "input", request.Input);
        if (!string.IsNullOrWhiteSpace(voice)) NativeMediaOptions.Set(body, "voice", voice);
        var format = SpeechWire.Format(request.ResponseFormat ?? NativeMediaOptions.StringOption(body, "response_format"));
        if (request.ResponseFormat is not null) NativeMediaOptions.Set(body, "response_format", format);
        if (request.Speed is { } speed) NativeMediaOptions.Set(body, "speed", speed);
        if (request.Instructions is { Length: > 0 } instructions) NativeMediaOptions.Set(body, "instruction", instructions);
        var key = ApiKey();
        return SpeechWire.SendAsync(CreateClient(), Id, body, Bearer(key), headers, format, false, ct,
            responseHeaders: response => NativeHttp.SafeResponseMetadataHeaders(response).Where(h => !h.Value.Contains(key, StringComparison.Ordinal)).ToDictionary());
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeechWire.CompletedAsync(token => SpeakAsync(request, headers, token), ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("SovrGPT supports completed speech and OpenAI speech SSE only.", 422);

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcriptions.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Files.Count != 1 || request.Files.GetFile("file") is not { Length: > 0 })
            throw new ProviderRequestException("Transcription requires one nonempty audio file.");
        return transcriptions.NativeAsync(model, request, headers, ct, emulateStreaming: true, bracketArrays: true);
    }

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var documents = request.Documents?.Values ?? default;
        if (documents.ValueKind != JsonValueKind.Array || string.IsNullOrWhiteSpace(request.Query) || request.TopN is <= 0)
            throw new ProviderRequestException("Reranking requires a query, an array of documents, and a positive topN if provided.");
        var body = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, RerankControls);
        NativeMediaOptions.Set(body, "model", request.Model);
        NativeMediaOptions.Set(body, "query", request.Query);
        body["documents"] = documents;
        if (request.TopN is { } top) NativeMediaOptions.Set(body, "top_n", top);
        var key = ApiKey();
        using var client = CreateClient();
        var (raw, response) = await NativeHttp.PostJsonAsync(client, "rerank", body, Bearer(key), headers, Json, ct);
        if (Property(raw, "results") is not { ValueKind: JsonValueKind.Array } results)
            throw new JsonException("Missing SovrGPT reranking results.");
        var safe = NativeMediaOptions.SafeResult(raw, key);
        return new()
        {
            Ranking = Array(results).Select(row => new RerankingRanking { Index = Property(row, "index").GetInt32(),
                RelevanceScore = Property(row, "relevance_score").GetDouble() }).ToArray(),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, safe),
            Response = new() { ModelId = request.Model, Id = String(safe, "id"), Body = safe, Timestamp = DateTime.UtcNow,
                Headers = NativeHttp.SafeResponseMetadataHeaders(response).Where(h => h.Value is not null && !h.Value.Contains(key, StringComparison.Ordinal))
                    .ToDictionary(h => h.Key, h => h.Value!) }
        };
    }
}
