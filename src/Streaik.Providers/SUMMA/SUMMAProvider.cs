using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers;

public static class SUMMARegistration
{
    public static IServiceCollection AddSUMMA(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SUMMAProvider.Id, "https://alpha.backend.summachat.com/api/v1/");
        return services.AddProvider<SUMMAProvider>(SUMMAProvider.Id);
    }
}

internal sealed class SUMMAProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "summa";
    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;
    protected override string ReadModelType(JsonElement model) => "language";
}
