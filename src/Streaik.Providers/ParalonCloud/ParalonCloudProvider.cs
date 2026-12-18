using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class ParalonCloudRegistration
{
    public static IServiceCollection AddParalonCloud(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ParalonCloudProvider.Id, "https://paraloncloud.com/v1/");
        return services.AddProvider<ParalonCloudProvider>(ParalonCloudProvider.Id);
    }
}

internal sealed class ParalonCloudProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "paraloncloud";
    protected override bool AcceptChatOptionEnvelopes => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        foreach (var item in Array(Property(await FetchModelsAsync(key, ct), "data")))
        {
            if (String(item, "id") is not { Length: > 0 } model || Property(item, "active").ValueKind == JsonValueKind.False) continue;
            var context = Property(item, "max_context");
            yield return new Model { Id = model, Name = String(item, "name") ?? model, OwnedBy = String(item, "owned_by") ?? Id,
                Type = "language", ContextWindow = context.ValueKind == JsonValueKind.Number && context.TryGetInt32(out var size) ? size : null };
        }
    }
}
