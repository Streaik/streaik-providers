using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class ConcentrateRegistration
{
    public static IServiceCollection AddConcentrate(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ConcentrateProvider.Id, "https://api.concentrate.ai/v1/");
        return services.AddProvider<ConcentrateProvider>(ConcentrateProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class ConcentrateProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleTextProvider(clients, credentials, Id, "messages")
{
    internal const string Id = "concentrate";

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        var body = await NativeHttp.GetAsync<JsonElement>(client, "models", _ => { }, ct);
        foreach (var item in Array(body))
        {
            if (String(item, "slug") is not { Length: > 0 } slug) continue;
            yield return new() { Id = slug, Name = String(item, "name") ?? slug, Description = String(item, "description"),
                OwnedBy = String(item, "owned_by") ?? Id, Type = "language" };
        }
    }
}
