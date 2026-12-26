using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class InferenceAPIsProvider
{
    private const string CatalogCacheKey = Id + ":public-models";
    private const string TokenUnit = "USD per 1M tokens";

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var catalog = await CatalogAsync(ct);
        foreach (var (id, row) in catalog.Models)
        {
            if (ModelType(row) is not { } type) continue;
            yield return new() { Id = id, Name = String(row, "name") ?? id, Type = type, OwnedBy = Id,
                ContextWindow = ReadContextWindow(row), Created = ProviderModelJson.ReadCreated(row), Pricing = TokenRates(row) };
        }

        if (ConfiguredApiKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = CreateClient();
        foreach (var (id, row) in catalog.Models)
        {
            if (ModelType(row) != "speech") continue;
            JsonElement voiceCatalog;
            try { voiceCatalog = await NativeHttp.GetAsync<JsonElement>(client, "voices?model=" + Uri.EscapeDataString(id), Bearer(key), ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or IOException) { continue; }
            var voices = voiceCatalog.ValueKind == JsonValueKind.Array ? voiceCatalog : Property(voiceCatalog, "voices");
            if (voices.ValueKind != JsonValueKind.Array) voices = Property(voiceCatalog, "data");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in Array(voices))
            {
                var voice = entry.ValueKind == JsonValueKind.String ? entry.GetString() : String(entry, "id");
                if (voice is null || !LyravoxProvider.VoiceId(voice) || !seen.Add(voice) || voice.Contains(key, StringComparison.Ordinal)) continue;
                var safe = NativeMediaOptions.SafeResult(entry, key);
                var name = String(safe, "name") ?? voice;
                yield return new() { Id = $"{id}/{voice}", Name = $"{id} · {name}", Type = "speech", OwnedBy = Id,
                    Description = String(safe, "description"), Created = ProviderModelJson.ReadCreated(row), Tags = ["voice"] };
            }
        }
    }

    internal async Task<string?> ResolveMediaTypeAsync(string model, CancellationToken ct)
    {
        // The public catalog maps aliases (including non-native model names) to the actual billed model.
        var catalog = await TryCatalogAsync(ct);
        var type = ModelType(catalog?.Resolve(model) ?? default);
        if (type is not null) return type;
        if (SpeechVoice(model) is { } selected && ModelType(catalog?.Resolve(selected.Model) ?? default) == "speech") return "speech";
        return null;
    }

    internal async ValueTask<ModelPricing?> RatesAsync(string model, CancellationToken ct)
        => TokenRates((await TryCatalogAsync(ct))?.Resolve(model) ?? default);

    internal async ValueTask<decimal?> EstimateAsync(string model, string expectedUnit, decimal? usage, decimal divisor, CancellationToken ct)
    {
        if (usage is null or < 0) return null;
        var catalog = await TryCatalogAsync(ct);
        var row = catalog?.Resolve(model) ?? default;
        if (row.ValueKind == JsonValueKind.Undefined && SpeechVoice(model) is { } voice) row = catalog?.Resolve(voice.Model) ?? default;
        var pricing = Property(row, "pricing");
        return String(pricing, "unit") == expectedUnit && ReportedProviderCost.Amount(Property(pricing, "price")) is { } price
            ? usage / divisor * price : null;
    }

    private async Task<Catalog?> TryCatalogAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try { return await CatalogAsync(timeout.Token); }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or IOException or OperationCanceledException)
        { return null; }
    }

    private async Task<Catalog> CatalogAsync(CancellationToken ct)
    {
        if (modelCache.TryGetValue(CatalogCacheKey, out Catalog? cached) && cached is not null) return cached;
        using var client = CreateClient();
        var root = await NativeHttp.GetAsync<JsonElement>(client, "models", _ => { }, ct);
        if (Property(root, "data") is not { ValueKind: JsonValueKind.Array } data) throw new JsonException("Missing Inference APIs model list.");
        var models = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in Array(data))
        {
            if (String(row, "id") is not { Length: > 0 } id || ModelType(row) is null) continue;
            var canonical = String(row, "canonical") ?? id;
            if (canonical.Length == 0) continue;
            if (canonical != id)
            {
                models.TryAdd(canonical, row);
                aliases.TryAdd(id, canonical);
                continue;
            }
            models[canonical] = row;
            foreach (var alias in Array(Property(row, "aliases")))
                if (alias.ValueKind == JsonValueKind.String && alias.GetString() is { Length: > 0 } name) aliases.TryAdd(name, canonical);
        }
        var result = new Catalog(models, aliases);
        if (models.Count > 0) modelCache.Set(CatalogCacheKey, result, TimeSpan.FromMinutes(5));
        return result;
    }

    private static string? ModelType(JsonElement row) => String(row, "type") switch
    {
        "chat" or "vision" => "language",
        "embedding" => "embedding",
        "rerank" => "reranking",
        "tts" => "speech",
        "stt" => "transcription",
        _ => null
    };

    private static ModelPricing? TokenRates(JsonElement row)
    {
        var rate = Property(row, "pricing");
        if (String(rate, "unit") != TokenUnit) return null;
        if (ModelType(row) == "language" && ReportedProviderCost.Amount(Property(rate, "input")) is { } input
            && ReportedProviderCost.Amount(Property(rate, "output")) is { } output)
            return new() { Input = input / 1_000_000m, Output = output / 1_000_000m,
                InputCacheRead = ReportedProviderCost.Amount(Property(rate, "cached_input")) / 1_000_000m };
        if (ModelType(row) is "embedding" or "reranking" && ReportedProviderCost.Amount(Property(rate, "price")) is { } price)
            return new() { Input = price / 1_000_000m, Output = 0 };
        return null;
    }

    private static (string Model, string Voice)? SpeechVoice(string model)
    {
        var slash = model.LastIndexOf('/');
        return slash > model.IndexOf('/') && LyravoxProvider.VoiceId(model[(slash + 1)..]) ? (model[..slash], model[(slash + 1)..]) : null;
    }

    private sealed record Catalog(Dictionary<string, JsonElement> Models, Dictionary<string, string> Aliases)
    {
        internal JsonElement Resolve(string id) => Models.TryGetValue(id, out var model) ? model : Models.GetValueOrDefault(Aliases.GetValueOrDefault(id) ?? "");
    }
}
