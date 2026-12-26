using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers;

public static class FaurInferRegistration
{
    public static IServiceCollection AddFaurInfer(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, FaurInferProvider.Id, "https://inference.compute66.com/v1/");
        return services.AddProvider<FaurInferProvider>(FaurInferProvider.Id);
    }
}

internal sealed class FaurInferProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "faurinfer";

    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;
    protected override string ReadModelType(JsonElement model) => "language";
}
