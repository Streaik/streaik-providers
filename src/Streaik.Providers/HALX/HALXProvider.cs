using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers.Decisions;

namespace Streaik.Providers;

public static class HALXRegistration
{
    public static IServiceCollection AddHALX(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, HALXProvider.Id, "https://api.hal-x.ai/");
        return services.AddProvider<HALXProvider>(HALXProvider.Id);
    }
}

internal sealed class HALXProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : StaticTextSystemOneProvider(clients, credentials, Id)
{
    internal const string Id = "halx";

    // Use the key-gated static catalog until HAL-X confirms its authenticated list format.
    protected override string ResolvedName(string model) => model == "thx-01" ? "THX-01"
        : throw new ProviderRequestException("Unknown HAL-X model.", 404);
}
