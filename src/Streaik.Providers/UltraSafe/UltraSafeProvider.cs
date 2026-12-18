using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;

namespace Streaik.Providers;

public static class UltraSafeProviderRegistration
{
    public static IServiceCollection AddUltraSafe(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, UltraSafeProvider.Id, "https://api.us.tech/v1/");
        return services.AddProvider<UltraSafeProvider>(UltraSafeProvider.Id);
    }
}

internal sealed class UltraSafeProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "ultrasafe";
    protected override bool AcceptChatOptionEnvelopes => true;

    protected override Action<HttpRequestHeaders> ChatAuth() => HeaderAuth(ApiKey());

    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, "models", HeaderAuth(key), ct);
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            // Media and reranking were not implemented in the legacy adapter.
            if (model.Type?.Trim().ToLowerInvariant() is not (null or "" or "model" or "chat" or "text" or "llm" or "language")) continue;
            model.Type = "language";
            yield return model;
        }
    }

    private static Action<HttpRequestHeaders> HeaderAuth(string key) => headers => headers.Add("x-api-key", key);
}
