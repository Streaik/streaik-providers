using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers;

public static class OndeInferenceRegistration
{
    public static IServiceCollection AddOndeInference(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, OndeInferenceProvider.Id, "https://cloud.ondeinference.com/v1/");
        return services.AddProvider<OndeInferenceProvider>(OndeInferenceProvider.Id);
    }
}

// The app ID and secret together are the bearer token for both discovery and chat.
internal sealed class OndeInferenceProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "ondeinference";
    protected override bool AcceptChatOptionEnvelopes => true;
    bool INativeChatOptionsProvider.UsesScopedChatOptions => true;
    protected override string ReadModelType(JsonElement model) => "language";
}
