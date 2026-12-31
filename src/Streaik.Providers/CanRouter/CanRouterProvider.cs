using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.CanRouter;

public static class CanRouterRegistration
{
    public static IServiceCollection AddCanRouter(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, CanRouterProvider.Id, "https://api.canrouter.ai/v1/");
        PublicMediaDelivery.AddClient(services, CanRouterProvider.Assets);
        return services.AddProvider<CanRouterProvider>(CanRouterProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class CanRouterProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleNativeGatewayText(clients, credentials, Id, preserveBatchTranscriptDetails: true,
        translationPath: "audio/translations", observe: ReportedProviderCost.RemoveEcho), IRerankingProvider
{
    internal const string Id = "canrouter";
    internal const string Assets = "canrouter-media";
    private static readonly HashSet<string> RerankControls = new(StringComparer.OrdinalIgnoreCase) { "model", "query", "documents", "top_n", "topN" };
    protected override Action<object, HttpResponseMessage> ObserveTextResponse => ReportedProviderCost.RemoveEcho;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        var body = await FetchModelsAsync(key, ct);
        var seen = new HashSet<(string, string)>();
        foreach (var item in Array(Property(body, "data")))
        {
            if (String(item, "id") is not { Length: > 0 } model || Property(item, "active").ValueKind == JsonValueKind.False) continue;
            var price = Property(item, "pricing");
            var input = ProviderPrices.TokenPrice(Property(price, "input")) ?? ProviderPrices.TokenPrice(Property(price, "prompt"));
            var output = ProviderPrices.TokenPrice(Property(price, "output")) ?? ProviderPrices.TokenPrice(Property(price, "completion"));
            var type = String(item, "type")?.ToLowerInvariant() switch
            {
                null or "" or "model" or "llm" => GuessType(model),
                "transcriptions" or "speech-to-text" or "stt" or "asr" => "transcription",
                "tts" or "text-to-speech" => "speech",
                var native => native
            };
            var translated = model.EndsWith("/translate", StringComparison.OrdinalIgnoreCase);
            if (translated) type = "transcription";
            var entry = new Model { Id = model, Name = String(item, "name") ?? String(item, "display_name") ?? model,
                OwnedBy = String(item, "owned_by") ?? Id, Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item),
                Type = type, Tags = translated ? ["translate"] : null, ContextWindow = Integer(item, "context_window") ?? Integer(item, "context_length"),
                MaxTokens = Integer(item, "max_output_tokens") ?? Integer(item, "max_tokens"),
                Pricing = input is not null || output is not null ? new() { Input = input ?? 0, Output = output ?? 0 } : null };
            if (seen.Add((model, type))) yield return entry;
            if (type == "transcription" && !translated && seen.Add((model + "/translate", type)))
                yield return new() { Id = model + "/translate", Name = entry.Name + " (Translate)", OwnedBy = entry.OwnedBy,
                    Type = type, Tags = ["translate"], Created = entry.Created, Description = entry.Description };
        }
    }

    internal static string GuessType(string model)
    {
        if (model.EndsWith("/translate", StringComparison.OrdinalIgnoreCase)) return "transcription";
        var id = model[(model.LastIndexOf('/') + 1)..].ToLowerInvariant();
        if (id.Contains("embed")) return "embedding";
        if (id.Contains("rerank")) return "reranking";
        if (id.Contains("whisper") || id.Contains("transcribe")) return "transcription";
        if (id.StartsWith("tts") || id.Contains("-tts")) return "speech";
        if (id.StartsWith("dall-e") || id.StartsWith("gpt-image") || id.StartsWith("flux") || id.StartsWith("imagen")) return "image";
        if (id.StartsWith("sora") || id.StartsWith("veo") || id.StartsWith("wan-")) return "video";
        return "language";
    }

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Documents?.Values is not { ValueKind: JsonValueKind.Array } documents || documents.GetArrayLength() == 0)
            throw new ProviderRequestException("At least one document is required.");
        var payload = ToObject(NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, RerankControls));
        payload["model"] = request.Model;
        payload["query"] = request.Query;
        payload["documents"] = Copy(documents);
        if (request.TopN is { } top) payload["top_n"] = top;
        using var client = CreateClient();
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, "rerank", payload, Bearer(ApiKey()), headers, Json, ct);
        var results = Property(body, "results");
        if (results.ValueKind != JsonValueKind.Array) throw new JsonException("Missing CanRouter ranking results.");
        return new() { Ranking = Array(results).Select(item => new RerankingRanking
            {
                Index = Integer(item, "index") is >= 0 and var index && index < documents.GetArrayLength() ? index
                    : throw new JsonException("Invalid CanRouter ranking index."),
                RelevanceScore = Property(item, "relevance_score") is { ValueKind: JsonValueKind.Number } score && score.TryGetDouble(out var number) && double.IsFinite(number)
                    ? number : throw new JsonException("Invalid CanRouter ranking score.")
            }).ToArray(), ProviderMetadata = NativeMediaOptions.Metadata(Id, body),
            Response = new() { Id = String(body, "id"), ModelId = request.Model, Timestamp = DateTime.UtcNow, Body = body,
                Headers = NativeHttp.SafeResponseMetadataHeaders(upstream).ToDictionary(pair => pair.Key, pair => pair.Value!, StringComparer.OrdinalIgnoreCase) } };
    }

    private static int? Integer(JsonElement item, string key)
        => Property(item, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : null;
}
