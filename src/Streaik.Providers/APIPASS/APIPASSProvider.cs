using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class APIPASSRegistration
{
    public static IServiceCollection AddAPIPASS(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, APIPASSProvider.Id, "https://api.apipass.dev/v1/");
        return services.AddProvider<APIPASSProvider>(APIPASSProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class APIPASSProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleTextProvider(clients, credentials, Id, "messages")
{
    internal const string Id = "apipass";

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        var body = await FetchModelsAsync(key, ct);
        foreach (var item in Array(Property(body, "models")))
        {
            if (String(item, "id") is not { Length: > 0 } model) continue;
            yield return new()
            {
                Id = model, Name = String(item, "display_name") ?? model, OwnedBy = String(item, "owned_by") ?? Id,
                Type = "language", Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item),
                ContextWindow = Property(item, "context_length") is { ValueKind: JsonValueKind.Number } context
                    && context.TryGetInt32(out var size) ? size : null
            };
        }
    }
}
