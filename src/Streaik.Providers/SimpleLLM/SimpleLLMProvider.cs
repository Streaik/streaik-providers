using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers.SimpleLLM;

public static class SimpleLLMProviderRegistration
{
    public static IServiceCollection AddSimpleLLM(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SimpleLLMProvider.Id, "https://api.simplellm.eu/v1/");
        return services.AddProvider<SimpleLLMProvider>(SimpleLLMProvider.Id);
    }
}

internal sealed class SimpleLLMProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "simplellm";
    protected override bool AcceptChatOptionEnvelopes => true;
    protected override string ReadModelType(JsonElement model) => "language";
}
