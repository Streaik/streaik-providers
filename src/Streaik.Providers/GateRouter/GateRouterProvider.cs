using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;

namespace Streaik.Providers.GateRouter;

public static class GateRouterRegistration
{
    public static IServiceCollection AddGateRouter(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, GateRouterProvider.Id, "https://api.gaterouter.ai/openai/v1/");
        return services.AddProvider<GateRouterProvider>(GateRouterProvider.Id);
    }
}

internal sealed class GateRouterProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "gaterouter";

    protected override bool AcceptChatOptionEnvelopes => true;
    protected override bool HasPublicCatalog => true;

    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, CompatiblePath("models"), _ => { }, ct);
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            model.Type = "language";
            yield return model;
        }
    }
}
