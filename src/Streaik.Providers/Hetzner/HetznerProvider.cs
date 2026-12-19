using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class HetznerRegistration
{
    public static IServiceCollection AddHetzner(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, HetznerProvider.Id, "https://inference.hetzner.com/v1/");
        return services.AddProvider<HetznerProvider>(HetznerProvider.Id);
    }
}

internal sealed class HetznerProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "hetzner";
    protected override bool AcceptChatOptionEnvelopes => true;

    protected override int? ReadContextWindow(JsonElement model)
        => Property(model, "max_model_len") is { ValueKind: JsonValueKind.Number } window && window.TryGetInt32(out var length)
            ? length : base.ReadContextWindow(model);
}
