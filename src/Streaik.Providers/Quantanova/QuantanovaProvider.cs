using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;

namespace Streaik.Providers.Quantanova;

public static class QuantanovaRegistration
{
    public static IServiceCollection AddQuantanova(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, QuantanovaProvider.Id, "https://aiapi.quantanova.net/v1/");
        return services.AddProvider<QuantanovaProvider>(QuantanovaProvider.Id);
    }
}

internal sealed class QuantanovaProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "quantanova";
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
