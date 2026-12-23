using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class CheaperInferenceProvider
{
    private const string ChatPath = "/v1/chat/completions";
    private const string ResponsesPath = "/v1/responses";
    private const string MessagesPath = "/v1/messages";
    private const string TranslationPath = "/v1/audio/translations";
    private Task<JsonElement>? _catalog;

    private static HashSet<string> Endpoints(JsonElement item) => Array(Property(item, "supported_endpoints"))
        .Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()!).ToHashSet(StringComparer.Ordinal);

    private static string? ModelType(string endpoint) => endpoint switch
    {
        ChatPath or ResponsesPath or MessagesPath => "language",
        "/v1/images/generations" or "/v1/images/edits" => "image",
        "/v1/videos/generations" => "video",
        "/v1/audio/speech" => "speech",
        "/v1/audio/transcriptions" or TranslationPath => "transcription",
        "/v1/embeddings" => "embedding",
        "/v1/rerank" or "/v2/rerank" => "reranking",
        "/v1/decisions" => "decision",
        _ => null
    };

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var catalog = await CatalogAsync(ct);
        var seen = new HashSet<(string, string)>();
        foreach (var item in Array(Property(catalog, "data")))
        {
            if (String(item, "id") is not { Length: > 0 } id || Property(item, "active").ValueKind == JsonValueKind.False) continue;
            var endpoints = Endpoints(item);
            foreach (var type in endpoints.Select(ModelType).OfType<string>())
            {
                if (!seen.Add((id, type))) continue;
                yield return new() { Id = id, Type = type, Name = String(item, "display_name") ?? String(item, "name") ?? id,
                    OwnedBy = String(item, "owned_by") ?? Id, ContextWindow = Int(item, "context_length"), MaxTokens = Int(item, "max_output_tokens"),
                    Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item),
                    Pricing = type is "language" or "embedding" or "decision" ? Pricing(item) : null,
                    Tags = type == "transcription" && endpoints.Contains(TranslationPath) ? ["translate"] : null };
            }
        }
    }

    protected override ModelPricing? Pricing(JsonElement item)
    {
        var native = Property(item, "pricing");
        if (String(native, "currency") != "USD" || ProviderPrices.ReadPair(native, "input_per_million", "output_per_million") is not { } rates)
            return null;
        rates.Input /= 1_000_000m;
        rates.Output /= 1_000_000m;
        rates.InputCacheRead = ReportedProviderCost.Amount(Property(native, "cache_read_input_per_million")) / 1_000_000m;
        rates.InputCacheWrite = ReportedProviderCost.Amount(Property(native, "cache_write_input_per_million")) / 1_000_000m;
        return rates;
    }

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct)
        => await ResolveModelTypeAsync(model, ct) == "image";

    internal async Task<string?> ResolveModelTypeAsync(string model, CancellationToken ct)
    {
        var item = await FindModelAsync(model, ct);
        if (item.ValueKind == JsonValueKind.Undefined && model.EndsWith("/translate", StringComparison.Ordinal))
            return Endpoints(await FindModelAsync(model[..^"/translate".Length], ct)).Contains(TranslationPath) ? "transcription" : null;
        var endpoints = Endpoints(item);
        return endpoints.Contains(String(item, "endpoint") ?? "") && ModelType(String(item, "endpoint")!) is { } primary
            ? primary : endpoints.Select(ModelType).FirstOrDefault(type => type is not null);
    }

    internal async Task<string?> ResolveChatEndpointAsync(string model, CancellationToken ct)
    {
        var item = await FindModelAsync(model, ct);
        var endpoints = Endpoints(item);
        var preferred = String(item, "endpoint");
        return preferred is ChatPath or ResponsesPath or MessagesPath && endpoints.Contains(preferred) ? preferred
            : new[] { ChatPath, ResponsesPath, MessagesPath }.FirstOrDefault(endpoints.Contains);
    }

    private async Task<JsonElement> FindModelAsync(string model, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) return default;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            return Array(Property(await CatalogAsync(timeout.Token), "data"))
                .FirstOrDefault(item => String(item, "id") == model && Property(item, "active").ValueKind != JsonValueKind.False);
        }
        catch (Exception error) when (!ct.IsCancellationRequested && error is HttpRequestException or JsonException or IOException or OperationCanceledException)
        {
            // Catalog access should not block an otherwise valid inference request.
            return default;
        }
    }

    private Task<JsonElement> CatalogAsync(CancellationToken ct) => _catalog ??= FetchModelsAsync(ApiKey(), ct);
}
