using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;

namespace Streaik.Providers;

public static class TierUpRegistration
{
    public static IServiceCollection AddTierUp(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, TierUpProvider.Id, "https://api.tierup.ai/v1/");
        return services.AddProvider<TierUpProvider>(TierUpProvider.Id);
    }
}

internal sealed class TierUpProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "tierup";

    protected override bool AcceptChatOptionEnvelopes => true;

    public override IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => StaticModelListing.ListAsync(Id, ConfiguredApiKey(), ct);

    protected override void PrepareCompatibleRequest(ChatCompletionOptions request)
    {
        base.PrepareCompatibleRequest(request);
        if (request.Tools?.Any() != true)
        {
            request.Tools = null!;
            request.ToolChoice = null;
        }
    }
}
