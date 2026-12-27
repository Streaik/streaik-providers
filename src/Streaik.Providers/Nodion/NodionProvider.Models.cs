using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Nodion;

internal sealed partial class NodionProvider
{
    private const string PublicModels = "https://api.nodion.com/v2/public/ai/models";
    private static readonly object CatalogKey = new();

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var row in (await CatalogAsync(ct)).Values)
        {
            var kind = Kind(row);
            var type = kind switch
            {
                "chat" or "ocr" => "language", "decision" => "decision", "embeddings" => "embedding",
                "rerank" => "reranking", "stt" => "transcription", "tts" => "speech",
                "image" => "image", _ => null
            };
            if (type is null || IsRealtime(row) || Property(row, "active").ValueKind == JsonValueKind.False) continue;
            yield return Describe(row, kind, type);
            if (kind == "chat" && Property(row, "supports_decisions").ValueKind == JsonValueKind.True)
                yield return Describe(row, kind, "decision");
        }
    }

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct) => await ResolveKindAsync(model, ct) == "image";

    internal async Task<string?> ResolveKindAsync(string model, CancellationToken ct)
    {
        try { return (await CatalogAsync(ct)).TryGetValue(model, out var row) && !IsRealtime(row) ? Kind(row) : null; }
        catch (Exception ex) when (CatalogUnavailable(ex, ct)) { return null; }
    }

    private async Task<Dictionary<string, JsonElement>> CatalogAsync(CancellationToken ct)
    {
        if (modelCache.TryGetValue(CatalogKey, out Dictionary<string, JsonElement>? saved) && saved is not null) return saved;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        using var client = CreateClient();
        var token = ReadTokenModelsAsync(client, timeout.Token);
        var catalog = ReadPublicModelsAsync(client, timeout.Token);
        var tokenRows = await token;
        var publicRows = await catalog;
        ct.ThrowIfCancellationRequested();
        if (tokenRows is null && publicRows is null) throw new IOException("Nodion model catalogs are unavailable.");

        var rows = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var row in publicRows ?? [])
            if (String(row, "id") is { Length: > 0 } id) rows.TryAdd(id, row);
        foreach (var row in tokenRows ?? [])
        {
            if (String(row, "id") is not { Length: > 0 } id) continue;
            rows[id] = rows.TryGetValue(id, out var other) ? Merge(other, row) : row;
        }

        modelCache.Set(CatalogKey, rows, tokenRows is null || publicRows is null ? TimeSpan.FromSeconds(15) : TimeSpan.FromMinutes(5));
        return rows;
    }

    private static async Task<JsonElement[]?> ReadTokenModelsAsync(HttpClient client, CancellationToken ct)
    {
        try { return Rows(await NativeHttp.GetAsync<JsonElement>(client, "models", _ => { }, ct)); }
        catch (Exception ex) when (CatalogUnavailable(ex)) { return null; }
    }

    private static async Task<JsonElement[]?> ReadPublicModelsAsync(HttpClient client, CancellationToken ct)
    {
        try
        {
            var rows = new List<JsonElement>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string? cursor = null;
            do
            {
                var endpoint = cursor is null ? PublicModels : $"{PublicModels}?cursor={Uri.EscapeDataString(cursor)}";
                var root = await NativeHttp.GetAsync<JsonElement>(client, endpoint, _ => { }, ct);
                rows.AddRange(Rows(root));
                cursor = String(root, "next_cursor");
            } while (!string.IsNullOrEmpty(cursor) && seen.Add(cursor));
            return rows.ToArray();
        }
        catch (Exception ex) when (CatalogUnavailable(ex)) { return null; }
    }

    private static bool CatalogUnavailable(Exception ex, CancellationToken ct = default)
        => !ct.IsCancellationRequested && ex is HttpRequestException or UpstreamHttpException or IOException or JsonException or OperationCanceledException;

    private static JsonElement[] Rows(JsonElement root)
        => Property(root, "data") is { ValueKind: JsonValueKind.Array } data ? data.EnumerateArray().ToArray()
            : throw new JsonException("Missing Nodion model catalog.");

    private static JsonElement Merge(JsonElement older, JsonElement newer)
    {
        var fields = older.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
        foreach (var field in newer.EnumerateObject())
        {
            if (field.Value.ValueKind == JsonValueKind.Null) continue;
            fields[field.Name] = field.Name == "pricing" && field.Value.ValueKind == JsonValueKind.Object
                && fields.GetValueOrDefault(field.Name) is { ValueKind: JsonValueKind.Object } oldPricing
                ? Merge(oldPricing, field.Value) : field.Value;
        }
        return JsonSerializer.SerializeToElement(fields, Json);
    }

    private static string Kind(JsonElement row) => String(row, "kind") ?? "chat";

    private static bool IsRealtime(JsonElement row) => Kind(row) is "realtime" or "stt_realtime"
        || Array(Property(row, "supported_features")).Any(f => f.ValueKind == JsonValueKind.String && f.GetString() == "realtime");

    private static Model Describe(JsonElement row, string kind, string type)
    {
        var id = String(row, "id")!;
        var description = String(row, "description");
        var rates = Property(row, "pricing");
        ModelPricing? pricing = null;
        if (kind is "chat" or "embeddings" or "rerank" or "decision")
        {
            var input = Rate(rates, "prompt");
            var output = type == "language" ? Rate(rates, "completion") : 0m;
            if (input is { } i && output is { } o)
                pricing = new() { Input = i, Output = o,
                    InputCacheRead = type == "language" ? Rate(rates, "input_cache_read") : null,
                    InputCacheWrite = type == "language" ? Rate(rates, "input_cache_write") : null };
        }
        else
        {
            var (group, field, unit) = kind switch
            {
                "ocr" => ("pricing_page", "page", "page"), "stt" => ("pricing_audio", "audio_second", "audio second"),
                "tts" => ("pricing_character", "character", "character"), _ => ("pricing_image", "image", "image")
            };
            // The common pricing contract is token-based. Keep separately billed units in model details.
            var rate = Rate(Property(row, group), field);
            if (kind == "image") rate ??= Rate(Property(row, "pricing_unit"), "unit") ?? Rate(rates, "image");
            if (rate is { } amount) description = $"{description} ${amount.ToString("0.############################", CultureInfo.InvariantCulture)} per {unit}.".Trim();
        }

        return new() { Id = id, Type = type, Name = String(row, "name") ?? id, OwnedBy = String(row, "owned_by") ?? Id,
            Description = description, Created = ProviderModelJson.ReadCreated(row), Pricing = pricing,
            ContextWindow = Integer(row, "context_length"), MaxTokens = type == "language" ? Integer(row, "max_output_length") : null };
    }

    private static decimal? Rate(JsonElement source, string name) => ProviderPrices.TokenPrice(Property(source, name)) is >= 0 and var value ? value : null;
    private static int? Integer(JsonElement source, string name)
        => Property(source, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var count) ? count : null;
}
