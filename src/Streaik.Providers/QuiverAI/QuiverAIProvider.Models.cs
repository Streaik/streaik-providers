using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class QuiverAIProvider
{
    private const string OpenResponses = "open_responses";
    private const string SvgGenerate = "svg_generate", SvgVectorize = "svg_vectorize", SvgEdit = "svg_edit", SvgAnimate = "svg_animate";
    private const string IconGenerate = "icon_generate", IconEdit = "icon_edit";
    private static readonly string[] ImageOperations = [SvgGenerate, SvgVectorize, SvgEdit, SvgAnimate, IconGenerate, IconEdit];

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        var models = await CatalogAsync(ct);
        var ids = models.Select(item => String(item, "id")).ToHashSet(StringComparer.Ordinal);
        foreach (var item in models)
        {
            if (String(item, "id") is not { Length: > 0 } id) continue;
            var operations = Property(item, "supported_operations");
            if (HasOperation(item, OpenResponses)) yield return Describe(item, id, "language");
            else if (operations.ValueKind != JsonValueKind.Array || HasOperation(item, SvgGenerate) || HasOperation(item, SvgVectorize))
                yield return Describe(item, id, "image");
            foreach (var operation in ImageOperations)
                if (HasOperation(item, operation) && !ids.Contains($"{operation}/{id}"))
                    yield return Describe(item, id, "image", operation);
        }
    }

    internal static (string? Operation, string Model) SplitModel(string model)
    {
        if (model.StartsWith(Id + "/", StringComparison.OrdinalIgnoreCase)) model = model[(Id.Length + 1)..];
        var slash = model.IndexOf('/');
        return slash > 0 && ImageOperations.Contains(model[..slash], StringComparer.Ordinal)
            ? (model[..slash], model[(slash + 1)..]) : (null, model);
    }

    internal async Task<string> ResolveModelTypeAsync(string model, CancellationToken ct)
    {
        if (SplitModel(model).Operation is not null) return "image";
        var item = await CatalogModelAsync(model, ct);
        if (item.ValueKind == JsonValueKind.Undefined) return "other";
        if (HasOperation(item, OpenResponses)) return "language";
        if (Property(item, "supported_operations").ValueKind != JsonValueKind.Array
            || HasOperation(item, SvgGenerate) || HasOperation(item, SvgVectorize)) return "image";
        return "other";
    }

    private async Task<JsonElement[]> CatalogAsync(CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        var root = await NativeHttp.GetAsync<JsonElement>(client, "models", NativeHttp.Bearer(RequiredKey(credentials, Id)), ct);
        return Array(Property(root, "data")).ToArray();
    }

    private async Task<JsonElement> CatalogModelAsync(string model, CancellationToken ct)
        => (await CatalogAsync(ct)).FirstOrDefault(item => String(item, "id") == model);

    private static bool HasOperation(JsonElement item, string operation)
        => Array(Property(item, "supported_operations")).Any(value => value.ValueKind == JsonValueKind.String && value.ValueEquals(operation));

    private static Model Describe(JsonElement item, string id, string type, string? operation = null)
    {
        var name = String(item, "name") ?? id;
        return new Model
        {
            Id = operation is null ? id : $"{operation}/{id}",
            Name = operation is null ? name : $"{name} ({operation switch
            {
                SvgGenerate => "SVG generation", SvgVectorize => "SVG vectorization", SvgEdit => "SVG edit", SvgAnimate => "SVG animation",
                IconGenerate => "Icon generation", _ => "Icon edit"
            }})",
            Type = type, OwnedBy = String(item, "owned_by") ?? Id, Description = String(item, "description"),
            Created = ProviderModelJson.ReadCreated(item), ContextWindow = Limit("context_length"), MaxTokens = Limit("max_output_length"),
            Pricing = TokenPricing(Property(item, "billing"))
        };

        int? Limit(string field) => Property(item, field) is { ValueKind: JsonValueKind.Number } n && n.TryGetInt32(out var limit) ? limit : null;
    }

    private static ModelPricing? TokenPricing(JsonElement billing)
    {
        if (String(billing, "kind") != "token_usage" || String(billing, "currency") != "USD"
            || String(billing, "unit") != "millicents_per_million_tokens") return null;
        var rates = Property(billing, "rates");
        return Rate("input") is { } input && Rate("output") is { } output
            ? new() { Input = input, Output = output, InputCacheRead = Rate("cached_input"), InputCacheWrite = Rate("cache_write") } : null;

        // One USD is 100,000 millicents; Streaik quotes tokens per million.
        decimal? Rate(string field) => Property(rates, field) is { ValueKind: JsonValueKind.Number } n
            && n.TryGetDecimal(out var rate) && rate >= 0 ? rate / 100_000m : null;
    }
}
