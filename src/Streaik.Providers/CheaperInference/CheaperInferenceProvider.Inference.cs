using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class CheaperInferenceProvider : IDecisionsProvider, IRerankingProvider, INativeAudioSpeechProvider,
    ITranscriptionProvider, IRawAudioTranscriptionProvider
{
    private readonly CompatibleTranscriptionEndpoints _transcription = new(clients, credentials, Id, "audio/transcriptions",
        includeResponseMetadata: true, batchResponseFormat: null, translationPath: "audio/translations",
        sanitizeResponseMetadata: true, acceptPlainText: true, acceptSubtitles: true, allowFileUrl: true, billedCost: AudioBilledCost);

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        return await OpenAICompatibleDecisions.DecideAsync(client, "decisions", ApiKey(), request, headers, ct);
    }

    public async Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        var result = await OpenAICompatibleDecisions.DecideAsync(client, "decisions", ApiKey(), Id, request, headers, ct, sanitizeMetadata: true);
        result.ProviderMetadata = ReportedProviderCost.Attach(result.ProviderMetadata, BilledCost(result.ProviderMetadata?.GetValueOrDefault(Id) ?? default));
        return result;
    }

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "model", "query", "documents", "top_n" });
        NativeMediaOptions.Set(payload, "model", request.Model);
        NativeMediaOptions.Set(payload, "query", request.Query);
        payload["documents"] = request.Documents.Values;
        if (request.TopN is { } top) NativeMediaOptions.Set(payload, "top_n", top);
        using var client = CreateClient();
        var key = ApiKey();
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, "rerank", payload, Bearer(key), headers, Json, ct);
        if (Property(body, "results") is not { ValueKind: JsonValueKind.Array } results) throw new JsonException("Missing reranking results.");
        var raw = NativeMediaOptions.SafeResult(body, key);
        return new()
        {
            Ranking = results.EnumerateArray().Select(item => new RerankingRanking
                { Index = item.GetProperty("index").GetInt32(), RelevanceScore = item.GetProperty("relevance_score").GetDouble() }).ToArray(),
            ProviderMetadata = ReportedProviderCost.Attach(NativeMediaOptions.Metadata(Id, raw), BilledCost(body)),
            Response = new() { ModelId = request.Model, Id = String(body, "id"), Body = raw, Timestamp = DateTime.UtcNow,
                Headers = NativeHttp.SafeResponseMetadataHeaders(upstream).ToDictionary(header => header.Key, header => header.Value!) }
        };
    }

    public Task<HttpResponseMessage> SpeakNativeAsync(string model, JsonElement request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = request.Deserialize<AudioSpeechRequest>(Json) ?? throw new JsonException("Missing speech request.");
        body.Model = model;
        return SpeakAsync(body, headers, ct);
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true);
        if (payload.GetValueOrDefault("stream_format") is { ValueKind: JsonValueKind.String } format && format.GetString() != "audio"
            || payload.GetValueOrDefault("stream").ValueKind == JsonValueKind.True)
            throw new ProviderRequestException("Cheaper Inference speech returns a complete audio file.", 422);
        payload.Remove("stream_format");
        payload.Remove("stream");
        using var client = CreateClient();
        using var content = JsonContent.Create(payload, options: Json);
        using var response = await SendAsync(client, HttpMethod.Post, "audio/speech", content, "Bearer", ApiKey(), headers, ct);
        var result = new SpeechProviderResponse(response.Content,
            ReportedProviderCost.Attach(NativeMediaOptions.Metadata(Id, new { request_id = RequestId(response) }), AudioBilledCost(response)))
        { StatusCode = response.StatusCode, ResponseHeaders = AudioHeaders(response) };
        response.Content = null; // The returned response owns the audio body.
        return result;
    }

    private static string? RequestId(HttpResponseMessage response)
    {
        foreach (var name in new[] { "x-ci-request-id", "X-Cheaper-Inference-Request-Id", "x-request-id" })
            if (response.Headers.TryGetValues(name, out var values)) return values.FirstOrDefault();
        return null;
    }

    internal static Dictionary<string, string> AudioHeaders(HttpResponseMessage response)
    {
        var headers = NativeHttp.SafeResponseMetadataHeaders(response);
        foreach (var name in new[] { "x-ci-request-id", "X-Cheaper-Inference-Request-Id", "x-ci-billed-cost-usd" })
            if (response.Headers.TryGetValues(name, out var values)) headers[name] = string.Join(", ", values);
        return headers;
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await CheckTranslationAsync(model, ct);
        return await _transcription.TranscribeAsync(model, audio, mediaType, fileName,
            model.EndsWith("/translate", StringComparison.Ordinal) ? null : language, options, headers, ct);
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.Equals(request["stream"], "true", StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("Cheaper Inference does not stream transcription.", 422);
        await CheckTranslationAsync(model, ct);
        return await _transcription.NativeAsync(model, request, headers, ct, bracketArrays: true);
    }

    private async Task CheckTranslationAsync(string model, CancellationToken ct)
    {
        if (!model.EndsWith("/translate", StringComparison.Ordinal)) return;
        var entry = await FindModelAsync(model[..^"/translate".Length], ct);
        if (entry.ValueKind == JsonValueKind.Object && !Endpoints(entry).Contains(TranslationPath))
            throw new ProviderRequestException("This model does not advertise audio translation.", 422);
    }
}
