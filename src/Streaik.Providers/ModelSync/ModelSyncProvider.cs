using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.ModelSync;

public static class ModelSyncRegistration
{
    public static IServiceCollection AddModelSync(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ModelSyncProvider.Id, "https://api.modelsync.ai/v1/");
        return services.AddProvider<ModelSyncProvider>(ModelSyncProvider.Id);
    }
}

internal sealed class ModelSyncProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "modelsync";
    protected override bool AcceptChatOptionEnvelopes => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "models", _ => { }, ct);
        if (Property(catalog, "models") is not { ValueKind: JsonValueKind.Array } models)
            throw new JsonException("ModelSync did not return a models array.");

        foreach (var row in models.EnumerateArray())
            if (String(row, "id") is { Length: > 0 } id && Property(row, "active").ValueKind != JsonValueKind.False)
                yield return new() { Id = id, Name = String(row, "name") ?? id, Type = "language",
                    OwnedBy = String(row, "owned_by") ?? Id, Description = String(row, "description") };
    }
}
