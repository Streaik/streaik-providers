using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class ShengsuanyunProviderRegistration
{
   

    public static IServiceCollection AddShengsuanyun(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ShengsuanyunProvider.Id, "https://router.shengsuanyun.com/api/v1/");
        return services.AddProvider<ShengsuanyunProvider>(ShengsuanyunProvider.Id);
    }
}


internal sealed class ShengsuanyunProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "shengsuanyun";
    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "models", _ => { }, ct);
        foreach (var item in Array(Property(catalog, "data")))
        {
            if (String(item, "id") is not { Length: > 0 } id || Property(item, "active").ValueKind == JsonValueKind.False) continue;
            yield return new Model
            {
                Id = id, Name = String(item, "name") ?? id, Type = ReadModelType(item) ?? "language",
                OwnedBy = String(item, "company") ?? String(item, "owned_by") ?? Id,
                Description = ReadModelDescription(item), ContextWindow = ReadContextWindow(item), MaxTokens = ReadMaxTokens(item),
                Created = ProviderModelJson.ReadCreated(item)
            };
        }
    }
}
