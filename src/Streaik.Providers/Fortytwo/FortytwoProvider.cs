using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Fortytwo;

public static class FortytwoRegistration
{
    public static IServiceCollection AddFortytwo(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, FortytwoProvider.Id, "https://api.fortytwo.network/v1/");
        return services.AddProvider<FortytwoProvider>(FortytwoProvider.Id);
    }
}

internal sealed class FortytwoProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "fortytwo";
    protected override bool AcceptChatOptionEnvelopes => true;
    public bool UsesScopedChatOptions => true;
    protected override string ReadModelType(JsonElement model) => "language";
    protected override ModelPricing? Pricing(JsonElement model)
        => ProviderPrices.ReadPair(Property(model, "pricing"), "prompt", "completion");
}
