using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class ExperientialLabsRegistration
{
    public static IServiceCollection AddExperientialLabs(this IServiceCollection services)
    {
        services.AddMemoryCache();
        ProviderServiceCollectionExtensions.AddClient(services, ExperientialLabsProvider.Id, static (_, client) =>
        {
            client.BaseAddress = new Uri("https://api.experientiallabs.ai/v1/");
            client.Timeout = TimeSpan.FromMinutes(10);
        });
        PublicMediaDelivery.AddClient(services, ExperientialLabsProvider.Assets);
        return services.AddProvider<ExperientialLabsProvider>(ExperientialLabsProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class ExperientialLabsProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleNativeGatewayText(clients, credentials, Id, preserveBatchTranscriptDetails: true, messagesApiKeyOnly: true,
        transcriptUsageCost: ResponseCost), IImageModelRoutingProvider, IStreamingImagesProvider, IStreamingSpeechProvider
{
    internal const string Id = "experientiallabs", Assets = "experientiallabs-assets";
    private Task<Model[]>? callableModels;

    protected override void PrepareCompatibleRequest(ChatCompletionOptions request) { }

    internal static decimal? UsageCost(JsonElement usage) => ReportedProviderCost.Amount(Property(usage, "cost"));
    internal static decimal? ResponseCost(JsonElement body) => UsageCost(Property(body, "usage"));

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        foreach (var model in await (callableModels ??= LoadCallableModelsAsync(ct))) yield return model;
    }

    internal async Task<string?> ResolveMediaTypeAsync(string model, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var matches = new HashSet<string>(StringComparer.Ordinal);
            await foreach (var row in ListModelsAsync(limit.Token))
                if (row.Id == model && row.Type is { } type) matches.Add(type);
            if (matches.Contains("language")) return null;
            return matches.Count == 1 ? matches.Single() : null;
        }
        catch (Exception error) when (!ct.IsCancellationRequested && error is HttpRequestException or JsonException or OperationCanceledException)
        {
            // Catalog access should not block an otherwise valid native inference call.
            return null;
        }
    }

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct) => await ResolveMediaTypeAsync(model, ct) == "image";

    private async Task<Model[]> LoadCallableModelsAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var wire = await base.FetchModelsAsync(ApiKey(), timeout.Token);
        var list = wire.ValueKind == JsonValueKind.Array ? wire : Property(wire, "data");
        if (list.ValueKind != JsonValueKind.Array) throw new JsonException("Missing Experiential Labs callable models.");

        var rows = Array(list).Where(row => String(row, "id") is { Length: > 0 } && Property(row, "active").ValueKind != JsonValueKind.False).ToArray();
        IReadOnlyDictionary<string, JsonElement>? publicRows = null;
        if (rows.Any(row => !Types(row).Any() || ReadContextWindow(row) is null && String(row, "name") is null && String(row, "display_name") is null))
        {
            try { publicRows = await PublicCatalogAsync(timeout.Token); }
            catch (Exception error) when (!ct.IsCancellationRequested && error is HttpRequestException or JsonException or OperationCanceledException) { }
        }
        var seen = new HashSet<(string, string)>();
        var models = new List<Model>();
        foreach (var row in rows)
        {
            var id = String(row, "id")!;
            var published = publicRows?.GetValueOrDefault(String(row, "slug") ?? id) ?? default;
            var pricing = Pricing(row); // Public deployments are not the effective rate card for this credential.
            var types = Types(row).Distinct(StringComparer.Ordinal).ToArray();
            if (types.Length == 0) types = Types(published).Distinct(StringComparer.Ordinal).DefaultIfEmpty("language").ToArray();
            foreach (var type in types)
                if (seen.Add((id, type))) models.Add(new Model
                {
                    Id = id, Type = type, Name = String(row, "display_name") ?? String(row, "name") ?? String(published, "display_name") ?? id,
                    OwnedBy = String(row, "owned_by") ?? Id, Description = String(row, "description") ?? String(published, "description"),
                    Created = ProviderModelJson.ReadCreated(row), ContextWindow = ReadContextWindow(row) ?? ReadContextWindow(published),
                    MaxTokens = Int(row, "max_output_tokens") ?? ReadMaxTokens(row) ?? Int(published, "max_output_tokens"),
                    Pricing = type is "language" or "decision" or "embedding" ? pricing : null
                });
        }
        return models.ToArray();
    }

    private async Task<Dictionary<string, JsonElement>> PublicCatalogAsync(CancellationToken ct)
    {
        const string key = "experientiallabs-public-catalog";
        if (cache.TryGetValue<Dictionary<string, JsonElement>>(key, out var cached) && cached is not null) return cached;
        const int pageSize = 100;
        var catalog = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        using var client = CreateClient();
        for (var offset = 0; offset < 10_000;)
        {
            var page = await NativeHttp.GetAsync<JsonElement>(client, $"/api/models?limit={pageSize}&offset={offset}", static _ => { }, ct);
            if (Property(page, "models") is not { ValueKind: JsonValueKind.Array } models) throw new JsonException("Missing Experiential Labs public models.");
            foreach (var item in Array(models))
                if (Property(item, "model") is { ValueKind: JsonValueKind.Object } model && String(model, "slug") is { Length: > 0 } slug)
                    catalog.TryAdd(slug, model);
            if (models.GetArrayLength() == 0) break;
            offset += models.GetArrayLength();
            if (offset >= (Int(page, "total") ?? offset)) break;
        }
        cache.Set(key, catalog, TimeSpan.FromMinutes(5));
        return catalog;
    }

    private static IEnumerable<string> Types(JsonElement model)
    {
        var architecture = Property(model, "architecture");
        var input = Array(Property(model, "input_modalities")).Concat(Array(Property(architecture, "input_modalities"))).ToArray();
        var outputs = Array(Property(model, "output_modalities")).Concat(Array(Property(architecture, "output_modalities"))).ToArray();
        var explicitType = Type(String(model, "type") ?? String(model, "category") ?? String(model, "model_type"));
        if (explicitType is not null) yield return explicitType;
        var audioIn = input.Any(value => value.ValueKind == JsonValueKind.String && value.GetString() == "audio");
        foreach (var value in outputs)
        {
            if (value.ValueKind != JsonValueKind.String) continue;
            var modality = value.GetString();
            if (modality == "text" && explicitType is not (null or "language")) continue;
            if (modality == "audio" && explicitType == "language") continue; // Chat audio is not a TTS endpoint.
            if (modality == "text" && audioIn && explicitType is null && !input.Any(x => x.ValueKind == JsonValueKind.String && x.GetString() == "text"))
                yield return "transcription";
            else if (Type(modality) is { } inferred) yield return inferred;
        }

        static string? Type(string? type) => type?.ToLowerInvariant().Replace('-', '_') switch
        {
            "language" or "text" or "chat" or "chat_completions" => "language",
            "embedding" or "embeddings" => "embedding",
            "image" or "image_generation" or "text_to_image" or "image_edit" => "image",
            "speech" or "audio" or "tts" or "text_to_speech" => "speech",
            "transcription" or "stt" or "asr" or "speech_to_text" => "transcription",
            "video" or "video_generation" or "text_to_video" => "video",
            "decision" or "decisions" or "systemone" or "system_one" => "decision",
            _ => null
        };
    }

    protected override ModelPricing? Pricing(JsonElement row)
    {
        var pricing = Property(row, "pricing");
        decimal? Rate(string name, string wireName) => ReportedProviderCost.Amount(Property(row, name)) / 1_000_000_000_000_000m
            ?? ReportedProviderCost.Amount(Property(pricing, name)) / 1_000_000_000_000_000m
            ?? ReportedProviderCost.Amount(Property(pricing, wireName));
        var input = Rate("input_nano_usd_per_million", "prompt");
        var output = Rate("output_nano_usd_per_million", "completion");
        return input is { } i && output is { } o ? new ModelPricing
        {
            Input = i, Output = o, InputCacheRead = Rate("cached_input_nano_usd_per_million", "input_cache_read"),
            InputCacheWrite = Rate("cache_write_input_nano_usd_per_million", "input_cache_write")
        } : null;
    }

    private static int? Int(JsonElement value, string name)
        => Property(value, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var result) ? result : null;
}
