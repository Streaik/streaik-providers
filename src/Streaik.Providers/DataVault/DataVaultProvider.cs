using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class DataVaultRegistration
{
    public static IServiceCollection AddDataVault(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, DataVaultProvider.Id, "https://api.datavault.com.pk/v1/");
        return services.AddProvider<DataVaultProvider>(DataVaultProvider.Id);
    }
}

internal sealed class DataVaultProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, "")
{
    internal const string Id = "datavault";

    // An untyped OpenAI list entry does not establish which endpoint accepts it.
    protected override IEnumerable<string?> ReadModelTypes(JsonElement model)
    {
        var type = String(model, "type");
        var endpoints = Array(Property(model, "supported_endpoints")).Where(e => e.ValueKind == JsonValueKind.String)
            .Select(e => e.GetString()?.TrimStart('/')).ToArray();
        if (type is "language" or "chat" or "chat.completions" || endpoints.Any(e => e is "v1/chat/completions" or "chat/completions"))
            yield return "language";
        if (type is "embedding" or "embeddings" || endpoints.Any(e => e is "v1/embeddings" or "embeddings"))
            yield return "embedding";
    }
}
