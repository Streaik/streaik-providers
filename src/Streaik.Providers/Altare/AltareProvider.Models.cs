using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class AltareProvider
{
    private const string CatalogKey = "altare:public-models";

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var (id, row) in await CatalogAsync(ct))
        {
            var type = TypeOf(row)!;
            yield return Describe(row, id, type);
            if (type != "speech") continue;
            var voices = Property(row, "voices");
            if (voices.ValueKind != JsonValueKind.Array)
            {
                using var client = CreateClient();
                var detail = await NativeHttp.GetAsync<JsonElement>(client, "models/" + Uri.EscapeDataString(id), _ => { }, ct);
                voices = Property(detail, "voices");
            }
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in Array(voices))
            {
                var voice = entry.ValueKind == JsonValueKind.String ? entry.GetString() : String(entry, "id");
                if (!ValidSegment(voice) || !seen.Add(voice!)) continue;
                var model = Describe(row, id, type);
                model.Id = $"{id}/{voice}";
                model.Name += " · " + (String(entry, "name") ?? voice);
                model.Tags = ["voice"];
                yield return model;
            }
        }
    }

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct) => await ResolveModelTypeAsync(model, ct) == "image";

    internal async Task<string?> ResolveModelTypeAsync(string model, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var catalog = await CatalogAsync(timeout.Token);
            var exact = Resolve(catalog, model);
            return TypeOf(exact) ?? (SpeechVoice(model) is not null ? "speech" : null);
        }
        catch (Exception error) when (!ct.IsCancellationRequested && error is HttpRequestException or JsonException or IOException or OperationCanceledException)
        { return null; }
    }

    private async Task<Dictionary<string, JsonElement>> CatalogAsync(CancellationToken ct)
    {
        if (cache.TryGetValue(CatalogKey, out Dictionary<string, JsonElement>? saved) && saved is not null) return saved;
        using var client = CreateClient();
        var root = await NativeHttp.GetAsync<JsonElement>(client, "models", _ => { }, ct);
        if (Property(root, "data") is not { ValueKind: JsonValueKind.Array } data) throw new JsonException("Missing Altare model list.");
        var result = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in Array(data))
            if (String(row, "id") is { Length: > 0 } id && TypeOf(row) is not null) result.TryAdd(id, row);
        if (result.Count > 0) cache.Set(CatalogKey, result, TimeSpan.FromMinutes(5));
        return result;
    }

    private static JsonElement Resolve(Dictionary<string, JsonElement> catalog, string model)
    {
        if (catalog.TryGetValue(model, out var direct)) return direct;
        if (model.StartsWith("altare/", StringComparison.OrdinalIgnoreCase) && catalog.TryGetValue(model[7..], out var canonical)) return canonical;
        return catalog.Values.FirstOrDefault(row => Array(Property(row, "aliases")).Any(alias => alias.ValueKind == JsonValueKind.String
            && model.Equals(alias.GetString(), StringComparison.OrdinalIgnoreCase)));
    }

    private (string Model, string Voice)? SpeechVoice(string model)
    {
        var slash = model.LastIndexOf('/');
        if (slash < 1 || !ValidSegment(model[(slash + 1)..])
            || !cache.TryGetValue(CatalogKey, out Dictionary<string, JsonElement>? catalog) || catalog is null
            || TypeOf(Resolve(catalog, model)) is not null || TypeOf(Resolve(catalog, model[..slash])) != "speech") return null;
        return (model[..slash], model[(slash + 1)..]);
    }

    private static bool ValidSegment(string? value) => value is { Length: > 0 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static string? TypeOf(JsonElement row) => String(row, "type") switch
    {
        "chat" => "language",
        "embedding" => "embedding",
        "rerank" => "reranking",
        "image" => "image",
        "speech" => "speech",
        "transcription" => "transcription",
        _ => null
    };

    private static Model Describe(JsonElement row, string id, string type)
    {
        var pricing = Property(row, "pricing");
        var description = String(row, "description");
        var input = ReportedProviderCost.Amount(Property(pricing, "input"));
        var output = ReportedProviderCost.Amount(Property(pricing, "output"));
        ModelPricing? tokens = input is { } rate && (output is not null || type is "embedding" or "reranking")
            ? new() { Input = rate / 1_000_000m, Output = (output ?? 0) / 1_000_000m,
                InputCacheRead = ReportedProviderCost.Amount(Property(pricing, "cached_input")) / 1_000_000m } : null;

        // The shared pricing contract has token-specific units. Show native media rates in the existing model details, never as token prices.
        var (unitKey, unit) = type switch { "image" => ("image", "image"), "transcription" => ("audio_minute", "audio minute"),
            "speech" => ("characters_1k", "1,000 characters"), _ => ("", "") };
        if (unitKey.Length > 0 && ReportedProviderCost.Amount(Property(pricing, unitKey)) is { } media)
            description = $"{description} ${media.ToString("0.############################", CultureInfo.InvariantCulture)} USD per {unit}.".Trim();
        return new() { Id = id, Type = type, Name = String(row, "name") ?? id, Description = description,
            OwnedBy = String(row, "owned_by") ?? Id, Created = ProviderModelJson.ReadCreated(row), Pricing = tokens,
            ContextWindow = Integer(row, "context_length"), MaxTokens = Integer(row, "max_output_tokens") };
    }

    private static int? Integer(JsonElement source, string key)
        => Property(source, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var count) ? count : null;
}
