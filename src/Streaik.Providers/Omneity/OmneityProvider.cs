using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers;

public static class OmneityRegistration
{
    public static IServiceCollection AddOmneity(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, OmneityProvider.Id, "https://api.sawalni.com/v1/");
        return services.AddProvider<OmneityProvider>(OmneityProvider.Id);
    }
}

internal sealed class OmneityProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "omneity";
    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;
    protected override string ReadModelType(JsonElement model) => "language";
}
