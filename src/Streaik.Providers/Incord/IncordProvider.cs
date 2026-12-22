using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Incord;

public static class IncordRegistration
{
    public static IServiceCollection AddIncord(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, IncordProvider.Id, "https://api.incord.ai/v1/cloud/");
        return services.AddProvider<IncordProvider>(IncordProvider.Id);
    }
}

internal sealed class IncordProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, "")
{
    internal const string Id = "incord";

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "models", _ => { }, ct);
        var data = Property(catalog, "data");
        if (data.ValueKind != JsonValueKind.Array) throw new JsonException("Invalid Incord model catalog.");
        var seen = new HashSet<(string, string)>();

        // The public Manthan routing catalog includes language models without modality fields.
        // The embeddings endpoint is documented separately; don't invent a catalog row or price for it.
        foreach (var item in data.EnumerateArray())
        {
            if (String(item, "id") is not { Length: > 0 } id || string.IsNullOrWhiteSpace(id)) continue;
            var output = Property(item, "output_modalities");
            var type = id == "qwen3-embedding" ? "embedding"
                : output.ValueKind != JsonValueKind.Array || output.EnumerateArray().Any(value => value.ValueKind == JsonValueKind.String && value.ValueEquals("text"))
                    ? "language" : null;
            if (type is null || !seen.Add((id, type))) continue;
            yield return new()
            {
                Id = id, Type = type, Name = String(item, "name") ?? id, OwnedBy = String(item, "owned_by") ?? Id,
                Description = ReadModelDescription(item), ContextWindow = ReadContextWindow(item),
                MaxTokens = ProviderModelJson.ReadInt32(item, "max_output_tokens"), Pricing = Pricing(item)
            };
        }
    }

    protected override ModelPricing? Pricing(JsonElement model)
    {
        var pricing = Property(model, "pricing");
        // The live catalog's prompt/completion fields are already USD per token.
        return String(pricing, "currency") == "USD" ? ProviderPrices.ReadPair(pricing, "prompt", "completion") : null;
    }
}
