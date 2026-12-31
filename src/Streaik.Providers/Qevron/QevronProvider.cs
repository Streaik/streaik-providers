using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class QevronRegistration
{
    public static IServiceCollection AddQevron(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, QevronProvider.Id, "https://app.qevron.ai/v1/");
        return services.AddProvider<QevronProvider>(QevronProvider.Id);
    }
}

internal sealed partial class QevronProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleNativeGatewayText(clients, credentials, Id, translationPath: "audio/translations", observe: ReportedProviderCost.RemoveEcho), IRerankingProvider, IImageProvider, IVideoProvider
{
    internal const string Id = "qevron";
    protected override Action<object, HttpResponseMessage> ObserveTextResponse => ReportedProviderCost.RemoveEcho;
    // Provider instances are request-scoped. Never share tenant catalogs or voice IDs across requests.
    private Task<JsonElement>? catalog;
    private async Task<IEnumerable<JsonElement>> Rows(CancellationToken ct)
        => Array(Property(await (catalog ??= FetchModelsAsync(ApiKey(), ct)), "data"));

    private static int? Mode(JsonElement row) => ProviderModelJson.ReadInt32(row, "type") ?? String(row, "modality") switch
    {
        "llm" => 1, "embedding" => 3, "image" => 5, "image_edit" => 6, "tts" => 7, "stt" => 8, "rerank" => 10, _ => null
    };

    internal async Task<int?> ResolveModeAsync(string model, CancellationToken ct)
    {
        var rows = await Rows(ct);
        var exact = rows.Where(r => String(r, "id") == model).Select(Mode).ToArray();
        if (exact.Contains(1)) return 1;
        if (exact.FirstOrDefault(m => Kind(m) != null) is { } mode) return mode;
        foreach (var row in rows)
            if (String(row, "id") is { Length: > 0 } id && (Mode(row) == 7 && model.StartsWith(id + "/", StringComparison.Ordinal)
                || Mode(row) == 9 && model == id + "/translate")) return Mode(row);
        return null;
    }

    internal static string? Kind(int? mode) => mode switch
    {
        1 or 11 or 12 or 16 => "language", 3 => "embedding", 5 or 6 => "image", 7 => "speech",
        8 or 9 or 23 => "transcription", 10 => "reranking", 13 => "video", _ => null
    };

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var seen = new HashSet<(string, string)>();
        var speech = new List<string>();
        foreach (var row in await Rows(ct))
        {
            var mode = Mode(row);
            if (Kind(mode) is not { } kind || String(row, "id") is not { Length: > 0 } id ||
                id is "verinova" or "blab-expressive" or "blab-tts" or "blab-fast-tr-naz" or "blab-fast-en-emma") continue;
            var native = mode == 9 ? id + "/translate" : id;
            if (!seen.Add((native, kind))) continue;
            yield return new() { Id = native, Name = String(row, "name") ?? native, OwnedBy = String(row, "owned_by") ?? Id,
                Created = ProviderModelJson.ReadCreated(row), Type = kind, Tags = mode == 9 ? ["translate"] : null };
            if (mode == 7) speech.Add(id);
        }
        using var client = CreateClient();
        foreach (var id in speech)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "audio/voices?model=" + Uri.EscapeDataString(id));
            Bearer(ApiKey())(req.Headers);
            using var response = await client.SendAsync(req, ct);
            if (!response.IsSuccessStatusCode) continue; // Only local speech engines offer voice catalogs.
            var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
            foreach (var voice in Array(Property(body, "voices")))
                if (String(voice, "id") is { Length: > 0 } value && seen.Add(($"{id}/{value}", "speech")))
                    yield return new() { Id = $"{id}/{value}", Name = $"{id} {String(voice, "label") ?? value}", OwnedBy = Id,
                        Type = "speech", Tags = ["voice"], Description = String(voice, "lang") };
        }
    }

    public override async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Model.Contains('/'))
        {
            var ids = (await Rows(ct)).Where(r => Mode(r) == 7).Select(r => String(r, "id")).OfType<string>().OrderByDescending(id => id.Length).ToArray();
            if (!ids.Contains(request.Model) && ids.FirstOrDefault(id => request.Model.StartsWith(id + "/", StringComparison.Ordinal)) is { } engine)
            {
                request.Voice = request.Model[(engine.Length + 1)..];
                request.Model = engine;
            }
        }
        return await base.SpeakAsync(request, headers, ct);
    }

    protected override void PrepareSpeech(AudioSpeechRequest request, Dictionary<string, JsonElement> body)
    {
        if (body.Remove("instructions", out var instructions)) body.TryAdd("instruction", instructions);
    }

    private readonly CompatibleTranscriptionEndpoints diarization = new(clients, credentials, Id, path: "audio/diarization",
        batchResponseFormat: null, includeResponseMetadata: true, sanitizeResponseMetadata: true);

    public override async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => await ResolveModeAsync(model, ct) == 23
            ? await diarization.TranscribeAsync(model, audio, mediaType, fileName, null, options, headers, ct)
            : await base.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public override async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => await ResolveModeAsync(model, ct) == 23
            ? request["stream"] == "true" ? throw new ProviderRequestException("Diarization does not stream.", 422)
                : await diarization.NativeAsync(model, request, headers, ct)
            : await base.TranscribeNativeAsync(model, request, headers, ct);

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var documents = request.Documents?.Values ?? default;
        if (documents.ValueKind != JsonValueKind.Array || documents.EnumerateArray().Any(v => v.ValueKind != JsonValueKind.String))
            throw new ProviderRequestException("Qevron requires string documents.", 422);
        var body = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, new HashSet<string> { "model", "query", "documents", "top_n" });
        NativeMediaOptions.Set(body, "model", request.Model);
        NativeMediaOptions.Set(body, "query", request.Query);
        body["documents"] = documents;
        if (request.TopN is { } n) NativeMediaOptions.Set(body, "top_n", n);
        using var client = CreateClient();
        var raw = await NativeHttp.PostAsync<object, JsonElement>(client, "rerank", body, Bearer(ApiKey()), headers, Json, ct);
        var ranking = new List<RerankingRanking>();
        if (Property(raw, "results") is not { ValueKind: JsonValueKind.Array } results) throw new JsonException("Missing reranking results.");
        foreach (var row in results.EnumerateArray())
        {
            var index = row.GetProperty("index").GetInt32();
            var score = row.GetProperty("relevance_score").GetDouble();
            if (index < 0 || index >= documents.GetArrayLength() || !double.IsFinite(score)) throw new JsonException("Invalid ranking.");
            ranking.Add(new() { Index = index, RelevanceScore = score });
        }
        return new() { Ranking = ranking, ProviderMetadata = new() { [Id] = NativeMediaOptions.SafeResult(raw, ApiKey()) },
            Response = new() { Id = String(raw, "id"), ModelId = $"{Id}/{request.Model}", Timestamp = DateTime.UtcNow } };
    }
}
