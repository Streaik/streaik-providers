using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class TrueOpenProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "trueopen";
    protected override bool AcceptChatOptionEnvelopes => true;

    // The provider is request-scoped. Dispatch and pricing share the same caller's snapshot.
    private JsonElement catalog;

    private async Task<JsonElement> CatalogAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (catalog.ValueKind == JsonValueKind.Array) return catalog;
        using var client = CreateClient();
        var response = await NativeHttp.GetAsync<JsonElement>(client, "models?modality=all", ChatAuth(), ct);
        var data = Property(response, "data");
        if (data.ValueKind != JsonValueKind.Array) throw new JsonException("Missing TrueOpen model list.");
        return catalog = data;
    }

    private static JsonElement Text(JsonElement entry, string field)
        => Array(Property(entry, field)).FirstOrDefault(row => String(row, "type") == "text");

    private static string? Kind(JsonElement entry) => String(entry, "modality") switch
    {
        "audio_tts" => "speech",
        "image" => "image",
        "video" => "video",
        _ when Text(entry, "output_modalities").ValueKind == JsonValueKind.Object => "language",
        _ => null
    };

    private async Task<JsonElement> FindAsync(string model, string? type, CancellationToken ct)
        => Array(await CatalogAsync(ct)).FirstOrDefault(row => String(row, "id") == model && (type is null || Kind(row) == type));

    internal async Task<string?> ResolveTypeAsync(string model, CancellationToken ct)
        => Kind(await FindAsync(model, null, ct));

    internal ModelPricing? Rates(string model)
        => TokenRates(Array(catalog).FirstOrDefault(row => String(row, "id") == model && Kind(row) == "language"));

    private static int? TokenLimit(JsonElement limit)
        => String(limit, "unit") == "token" && Property(limit, "value") is { ValueKind: JsonValueKind.Number } number
            && number.TryGetInt32(out var value) && value > 0 ? value : null;

    private static ModelPricing? TokenRates(JsonElement entry)
    {
        static decimal? Price(JsonElement text, string type) => ReportedProviderCost.Amount(Property(
            Array(Property(text, "pricing")).FirstOrDefault(p => String(p, "type") == type && String(p, "unit") == "token"), "cost_usd"));
        var input = Text(entry, "input_modalities");
        if (Price(input, "prompt") is not { } prompt || Price(Text(entry, "output_modalities"), "completion") is not { } output) return null;
        return new() { Input = prompt, Output = output, InputCacheRead = Price(input, "cached_prompt") };
    }

    private static decimal? Cost(JsonElement entry, string unit, int count)
        => count > 0 && String(entry, "billing_unit") == unit
            && ReportedProviderCost.Amount(Property(entry, "unit_price_usd")) is { } price
            && ProviderPrices.TokenPrice(Property(entry, "unit_price_scale")) is > 0 and var scale
            ? count * price / scale : null;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var seen = new HashSet<(string, string)>();
        foreach (var row in Array(await CatalogAsync(ct)))
        {
            ct.ThrowIfCancellationRequested();
            if (String(row, "id") is not { Length: > 0 } id || Kind(row) is not { } type || !seen.Add((id, type))) continue;
            yield return new Model
            {
                Id = id, Type = type, Name = String(row, "name") ?? id, OwnedBy = Id,
                Description = String(row, "description"), Created = ProviderModelJson.ReadCreated(row),
                Tags = type == "video" ? ["video"] : null,
                ContextWindow = TokenLimit(Property(Property(Text(row, "input_modalities"), "supported_inputs"), "max_context_length")),
                MaxTokens = TokenLimit(Property(Text(row, "output_modalities"), "max_length")),
                Pricing = type == "language" ? TokenRates(row) : null
            };
        }
    }
}
