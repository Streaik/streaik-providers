using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.NetMind;

public static class NetMindRegistration
{
    public static IServiceCollection AddNetMind(this IServiceCollection services)
    {
        AddClient(NetMindProvider.Id, "https://api.netmind.ai/inference-api/openai/");
        AddClient(NetMindProvider.Catalog, "https://platform-api.netmind.ai/inference/");
        PublicMediaDelivery.AddClient(services, NetMindProvider.Assets);
        services.AddMemoryCache();
        return services.AddProvider<NetMindProvider>(NetMindProvider.Id);

        void AddClient(string name, string address) => ProviderServiceCollectionExtensions.AddClient(services, name, (_, client) =>
        {
            client.BaseAddress = new Uri(address);
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Streaik", "1.0"));
        });
    }
}

internal sealed partial class NetMindProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, "")
{
    internal const string Id = "netmind", Catalog = Id + "-catalog", Assets = Id + "-assets";
    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        foreach (var item in await CatalogRowsAsync(ct))
        {
            if (String(item, "model_name") is not { Length: > 0 } id || Property(item, "active").ValueKind == JsonValueKind.False) continue;
            var display = Property(item, "model_exhibition_config");
            var billing = Property(item, "billing_metadata");
            var rate = ProviderPrices.ReadPair(billing, "usd_input_token_price_unit", "usd_output_token_price_unit");
            yield return new Model
            {
                Id = id, Name = String(display, "title") ?? id, OwnedBy = String(display, "model_owner") ?? Id,
                Description = String(item, "inference_model_description") ?? String(Property(display, "description_i18n"), "en"),
                Type = ModelType(item), ContextWindow = Context(String(display, "context")),
                Pricing = rate is null ? null : new() { Input = rate.Input / 1_000_000m, Output = rate.Output / 1_000_000m,
                    InputCacheRead = ProviderPrices.TokenPrice(Property(billing, "usd_cache_read_token_price_unit")) is >= 0 and var cached ? cached / 1_000_000m : null }
            };
        }
    }

    internal async Task<string?> ResolveModelTypeAsync(string model, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) return null;
        try
        {
            return (await CatalogRowsAsync(ct)).Where(row => String(row, "model_name") == model)
                .Select(ModelType).FirstOrDefault();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            // Catalog downtime does not block explicitly selected text models.
            return null;
        }
    }

    private async Task<JsonElement[]> CatalogRowsAsync(CancellationToken ct)
    {
        if (cache.TryGetValue(Catalog, out JsonElement[]? cached) && cached is not null) return cached;
        using var client = CreateClient(Catalog);
        using var request = new HttpRequestMessage(HttpMethod.Post, "queryModelList");
        // Public catalog: never send inference credentials to this origin.
        using var response = await NativeHttp.SendAsync(client, request, ct);
        var root = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        if (Property(Property(root, "data"), "models") is not { ValueKind: JsonValueKind.Array } data)
            throw new JsonException("NetMind returned no model catalog.");
        var rows = data.EnumerateArray().ToArray();
        cache.Set(Catalog, rows, TimeSpan.FromMinutes(15));
        return rows;
    }

    private static string ModelType(JsonElement row) => String(row, "model_type")?.ToLowerInvariant() switch
    {
        "image" => "image", "video" => "video", "audio" or "speech" or "tts" => "speech",
        "embedding" or "embeddings" => "embedding", _ => "language"
    };

    private static int? Context(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var text = raw.Trim().ToUpperInvariant();
        var factor = text[^1] switch { 'K' => 1000, 'M' => 1_000_000, _ => 1 };
        return decimal.TryParse(factor == 1 ? text : text[..^1], NumberStyles.Number, CultureInfo.InvariantCulture, out var size)
            && size > 0 && size <= (decimal)int.MaxValue / factor ? (int)(size * factor) : null;
    }
}
