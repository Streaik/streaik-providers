using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class TokenHubRegistration
{
    public static IServiceCollection AddTokenHub(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, TokenHubProvider.Id, "https://tokenhub.link/v1/");
        ProviderServiceCollectionExtensions.AddClient(services, TokenHubProvider.Catalog, "https://www.tokenhub.link/");
        return services.AddProvider<TokenHubProvider>(TokenHubProvider.Id);
    }
}

internal sealed class TokenHubProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "tokenhub", Catalog = "tokenhub-catalog";
    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient(Catalog);
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "public/v1/models", _ => { }, ct);
        foreach (var item in Array(Property(catalog, "data")))
            if (String(item, "id") is { Length: > 0 } id && Property(item, "active").ValueKind != JsonValueKind.False)
                yield return new() { Id = id, Name = String(item, "display_name") ?? id, Type = "language",
                    OwnedBy = String(item, "provider") ?? Id, Description = String(item, "description"),
                    ContextWindow = ReadContextWindow(item), MaxTokens = ReadMaxTokens(item) };
    }
}
