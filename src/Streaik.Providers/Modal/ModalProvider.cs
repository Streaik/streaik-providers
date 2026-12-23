using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers;

public static class ModalProviderRegistration
{
    public static IServiceCollection AddModal(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ModalProvider.Id, (sp, client) =>
        {
            var requested = sp.RequestSetting(ModalProvider.Id, "Endpoint");
            var endpoint = requested ?? sp.GetRequiredService<IConfiguration>()["Providers:modal:Endpoint"]?.Trim();
            if (endpoint is not { Length: > 0 and <= 63 } || !char.IsAsciiLetterOrDigit(endpoint[0])
                || !char.IsAsciiLetterOrDigit(endpoint[^1]) || endpoint.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
                throw new ProviderRequestException("Modal Endpoint must be a deployment identifier (letters, digits, or hyphens).", requested is null ? 503 : 400);
            client.BaseAddress = new Uri($"https://api.{endpoint}.modal.direct/v1/");
        });
        return services.AddProvider<ModalProvider>(ModalProvider.Id);
    }
}

internal sealed class ModalProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "modal";
    protected override bool AcceptChatOptionEnvelopes => true;
}
