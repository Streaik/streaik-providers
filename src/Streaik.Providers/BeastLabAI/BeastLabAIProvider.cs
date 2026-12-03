using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;

namespace Streaik.Providers.BeastLabAI;

public static class BeastLabAIRegistration
{
    public static IServiceCollection AddBeastLabAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, "beastlabai", "https://api.beastlab.ai/v1/");
        return services.AddProvider<BeastLabAIProvider>("beastlabai");
    }
}

internal sealed class BeastLabAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, "beastlabai"), INativeChatOptionsProvider
{
    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await base.CompleteChatAsync(request, headers, ct);
        if (result.Metadata?.ContainsKey("gateway") != true)
            result.MetadataExtensions = ReportedProviderCost.Attach(result.MetadataExtensions, Cost(result.AdditionalProperties) ?? Cost(result.Usage?.AdditionalProperties));
        return result;
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        decimal? latestCost = null;
        await foreach (var part in base.StreamChatAsync(request, headers, ct))
        {
            var reported = Cost(part.AdditionalProperties) ?? Cost(part.Usage?.AdditionalProperties);
            latestCost = reported ?? latestCost;
            if (reported is not null || part.Usage is not null || part.Choices?.Any(choice => choice.FinishReason is { Length: > 0 }) == true)
                part.AdditionalProperties = ReportedProviderCost.Chat(part.AdditionalProperties, latestCost);
            yield return part;
        }
    }

    private static decimal? Cost(Dictionary<string, JsonElement>? fields)
        => fields is null ? null : ReportedProviderCost.Amount(fields.FirstOrDefault(field => field.Key.Equals("cost", StringComparison.OrdinalIgnoreCase)).Value);
}
