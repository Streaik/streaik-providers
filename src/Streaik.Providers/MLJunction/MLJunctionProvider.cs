using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;

namespace Streaik.Providers.MLJunction;

public static class MLJunctionRegistration
{
    public static IServiceCollection AddMLJunction(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, MLJunctionProvider.Id, "https://api.mljunction.com/v1/");
        return services.AddProvider<MLJunctionProvider>(MLJunctionProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class MLJunctionProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleTextProvider(clients, credentials, Id, "/anthropic/v1/messages", nativeOptionEnvelopes: true)
{
    internal const string Id = "mljunction";

    protected override string ChatEndpointPath => "/openai/v1/chat/completions";
    protected override bool AcceptChatOptionEnvelopes => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (model.Type == "model") model.Type = "language";
            yield return model;
        }
    }
}
