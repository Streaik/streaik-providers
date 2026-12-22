using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;

namespace Streaik.Providers.UncensoredChat;

public static class UncensoredChatRegistration
{
    public static IServiceCollection AddUncensoredChat(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, UncensoredChatProvider.Id, "https://uncensored.chat/api/v1/");
        return services.AddProvider<UncensoredChatProvider>(UncensoredChatProvider.Id);
    }
}

internal sealed class UncensoredChatProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, UncensoredChatProvider.Id), INativeChatOptionsProvider
{
    internal const string Id = "uncensoredchat";
    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;

    public override IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => StaticModelListing.ListAsync(Id, ConfiguredApiKey(), ct);
}
