using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.MemoryRouter;

public static class MemoryRouterRegistration
{
    public static IServiceCollection AddMemoryRouter(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, MemoryRouterProvider.Id, "https://api.memoryrouter.ai/v1/");
        return services.AddProvider<MemoryRouterProvider>(MemoryRouterProvider.Id);
    }
}

internal sealed class MemoryRouterProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "memoryrouter";
    protected override bool AcceptChatOptionEnvelopes => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        var catalog = await FetchModelsAsync(key, ct);
        var ids = Array(Property(catalog, "models")).Select(model => model.ValueKind == JsonValueKind.String ? model.GetString() : null)
            .Prepend(String(catalog, "default"));
        foreach (var id in ids.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase))
            yield return new() { Id = id!, Name = id!, OwnedBy = Id, Type = "language" };
    }
}
