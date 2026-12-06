using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;

namespace Streaik.Providers;

public static class AINativeProviderRegistration
{
    public static IServiceCollection AddAINative(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, "ainative", "https://api.ainative.studio/");
        return services.AddProvider<AINativeProvider>("ainative");
    }
}

internal sealed class AINativeProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, "ainative", "api/v1/public/"), INativeChatOptionsProvider
{
    protected override bool HasPublicCatalog => true;

    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, "v1/models", static _ => { }, ct);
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
