using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers;

public static class LahjaProviderRegistration
{
    public static IServiceCollection AddLahja(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, LahjaProvider.Id, "https://api.lahja.dev/v1/");
        return services.AddProvider<LahjaProvider>(LahjaProvider.Id, "X-Arabic-Dialect");
    }
}

internal sealed class LahjaProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "lahja";
    protected override string ReadModelType(JsonElement model) => "language";
    protected override int? ReadContextWindow(JsonElement model) => base.ReadContextWindow(model) ?? 8192;
}
