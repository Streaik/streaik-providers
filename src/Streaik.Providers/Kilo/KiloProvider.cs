using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Kilo;

public static class KiloProviderRegistration
{
    public static IServiceCollection AddKilo(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, KiloProvider.Id, "https://api.kilo.ai/api/gateway/");
        return services.AddProvider<KiloProvider>(KiloProvider.Id);
    }
}

internal sealed class KiloProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "kilo";
    protected override bool HasPublicCatalog => true;

    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, "models", static _ => { }, ct);
    }

    protected override ModelPricing? Pricing(JsonElement model)
        => ProviderPrices.ReadPair(Property(model, "pricing"), "prompt", "completion");

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            model.Type = "language";
            yield return model;
        }
    }

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await base.CompleteChatAsync(request, headers, ct);
        result.AdditionalProperties = WithCost(result.Usage, result.AdditionalProperties);
        return result;
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var part in base.StreamChatAsync(request, headers, ct))
        {
            part.AdditionalProperties = WithCost(part.Usage, part.AdditionalProperties);
            yield return part;
        }
    }

    private static Dictionary<string, JsonElement>? WithCost(ChatCompletionUsage? usage, Dictionary<string, JsonElement>? fields)
    {
        if (usage?.AdditionalProperties?.TryGetValue("cost_details", out var details) != true
            || ReportedProviderCost.Amount(Property(details, "upstream_inference_cost")) is not { } amount)
            return fields;

        // Keep the provider's original amount and breakdown alongside the normalized cost.
        usage.AdditionalProperties.TryAdd("cost", JsonSerializer.SerializeToElement(amount));
        return ReportedProviderCost.Chat(fields, amount);
    }
}
