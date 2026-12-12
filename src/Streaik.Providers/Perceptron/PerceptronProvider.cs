using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers.Perceptron;

public static class PerceptronProviderRegistration
{
    public static IServiceCollection AddPerceptron(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, PerceptronProvider.Id, "https://api.perceptron.inc/v1/");
        return services.AddProvider<PerceptronProvider>(PerceptronProvider.Id);
    }
}

internal sealed class PerceptronProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "perceptron";

    protected override bool AcceptChatOptionEnvelopes => true;
}
