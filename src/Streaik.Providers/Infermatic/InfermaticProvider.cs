using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Infermatic;

public static class InfermaticProviderRegistration
{
    public static IServiceCollection AddInfermatic(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, InfermaticProvider.Id, "https://api.totalgpt.ai/v1/");
        return services.AddProvider<InfermaticProvider>(InfermaticProvider.Id);
    }
}

internal sealed class InfermaticProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, "")
{
    internal const string Id = "infermatic";

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        foreach (var entry in Array(Property(await FetchModelsAsync(key, ct), "data")))
        {
            ct.ThrowIfCancellationRequested();
            if (String(entry, "id") is not { } id || string.IsNullOrWhiteSpace(id)) continue;
            yield return new Model { Id = id, Name = id, Type = "language", OwnedBy = String(entry, "owned_by") ?? Id,
                Created = Property(entry, "created") is { ValueKind: JsonValueKind.Number } created && created.TryGetInt64(out var time) ? time : null };
        }
    }
}
