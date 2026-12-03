using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;

namespace Streaik.Providers.Auriko;

public static class AurikoRegistration
{
    public static IServiceCollection AddAuriko(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, "auriko", "https://api.auriko.ai/v1/");
        return services.AddProvider<AurikoProvider>("auriko");
    }
}

internal sealed class AurikoProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, "auriko"), INativeChatOptionsProvider
{
    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await base.CompleteChatAsync(request, headers, ct);
        if (result.Metadata?.ContainsKey("gateway") != true)
            result.MetadataExtensions = ReportedProviderCost.Attach(result.MetadataExtensions, Cost(result.Usage));
        return result;
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var part in base.StreamChatAsync(request, headers, ct))
        {
            part.AdditionalProperties = ReportedProviderCost.Chat(part.AdditionalProperties, Cost(part.Usage));
            yield return part;
        }
    }

    private static decimal? Cost(ChatCompletionUsage? usage)
        => ReportedProviderCost.Amount(usage?.AdditionalProperties?.GetValueOrDefault("estimated_cost") ?? default)
            ?? ReportedProviderCost.Amount(usage?.AdditionalProperties?.GetValueOrDefault("cost") ?? default);
}
