using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;

namespace Streaik.Providers;

public static class XALENProviderRegistration
{
    public static IServiceCollection AddXALEN(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, XALENProvider.Id, "https://api.xalen.io/v1/");
        return services.AddProvider<XALENProvider>(XALENProvider.Id);
    }
}

internal sealed class XALENProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "xalen";
    protected override bool AcceptChatOptionEnvelopes => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (!seen.Add(model.Id)) continue;
            model.Type = "language";
            yield return model;
        }
    }
}
