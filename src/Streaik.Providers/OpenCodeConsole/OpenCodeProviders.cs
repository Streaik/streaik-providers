using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers;

public static class OpenCodeConsoleProviderRegistration
{
    public static IServiceCollection AddOpenCodeConsole(this IServiceCollection services)
    {
        OpenCodeInferenceProvider.AddClient(services, OpenCodeConsoleProvider.Id, "");
        PublicMediaDelivery.AddClient(services, OpenCodeConsoleProvider.Assets);
        return services.AddProvider<OpenCodeConsoleProvider>(OpenCodeConsoleProvider.Id, OpenCodeInferenceProvider.ForwardedHeaders);
    }
}

public static class OpenCodeGoProviderRegistration
{
    public static IServiceCollection AddOpenCodeGo(this IServiceCollection services)
    {
        OpenCodeInferenceProvider.AddClient(services, OpenCodeGoProvider.Id, "go/");
        return services.AddProvider<OpenCodeGoProvider>(OpenCodeGoProvider.Id, OpenCodeInferenceProvider.ForwardedHeaders);
    }
}

internal sealed partial class OpenCodeConsoleProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : OpenCodeInferenceProvider(clients, credentials, Id)
{
    internal const string Id = "opencodeconsole";
    internal const string Assets = Id + "-assets";
}

internal sealed class OpenCodeGoProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : OpenCodeInferenceProvider(clients, credentials, Id)
{
    internal const string Id = "opencodego";
}
