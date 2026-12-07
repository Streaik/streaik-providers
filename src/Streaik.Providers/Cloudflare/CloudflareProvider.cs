using System.Runtime.CompilerServices;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;

namespace Streaik.Providers;

public static class CloudflareServiceCollectionExtensions
{
    public static IServiceCollection AddCloudflare(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, CloudflareProvider.Id, (sp, client) =>
        {
            var account = sp.GetRequiredService<IConfiguration>()["Providers:cloudflare:AccountId"]?.Trim();
            if (string.IsNullOrEmpty(account) || !account.All(char.IsAsciiHexDigit))
                throw new ProviderRequestException("Configure the Cloudflare Workers AI account ID.", 503);
            client.BaseAddress = new Uri($"https://api.cloudflare.com/client/v4/accounts/{account}/ai/v1/");
        });
        return services.AddProvider<CloudflareProvider>(CloudflareProvider.Id);
    }
}

internal sealed class CloudflareProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, "")
{
    internal const string Id = "cloudflare";

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            var leaf = model.Id[(model.Id.LastIndexOf('/') + 1)..];
            if (model.Type == "model" && leaf.StartsWith("bge-", StringComparison.OrdinalIgnoreCase)
                && !leaf.StartsWith("bge-reranker", StringComparison.OrdinalIgnoreCase)) model.Type = "embedding";
            yield return model;
        }
    }
}
