using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Nodion;

public static class NodionProviderRegistration
{
    public static IServiceCollection AddNodion(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, NodionProvider.Id, "https://api.nodion.ai/v1/");
        return services.AddProvider<NodionProvider>(NodionProvider.Id);
    }
}

internal sealed class NodionProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "nodion";

    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;
    protected override string ReadModelType(JsonElement model) => "language";
    protected override ModelPricing? Pricing(JsonElement model)
        => ProviderPrices.ReadPair(Property(model, "pricing"), "prompt", "completion");
}
