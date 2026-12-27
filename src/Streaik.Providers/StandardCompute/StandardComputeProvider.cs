using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class StandardComputeRegistration
{
    public static IServiceCollection AddStandardCompute(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, StandardComputeProvider.Id, "https://api.stdcmpt.com/v1/");
        return services.AddProvider<StandardComputeProvider>(StandardComputeProvider.Id);
    }
}

internal sealed class StandardComputeProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleTextProvider(clients, credentials, Id, "messages", nativeOptionEnvelopes: true)
{
    internal const string Id = "standardcompute";
    protected override bool AcceptChatOptionEnvelopes => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        // StandardCompute's catalog is public; only inference uses the caller's key.
        var body = await NativeHttp.GetAsync<JsonElement>(client, "models", _ => { }, ct);
        foreach (var item in Array(Property(body, "data")))
        {
            if (String(item, "id") is not { Length: > 0 } id || Property(item, "active").ValueKind == JsonValueKind.False) continue;
            yield return new Model
            {
                Id = id, Name = String(item, "display_name") ?? id, OwnedBy = String(item, "owned_by") ?? Id,
                Type = "language", Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item),
                ContextWindow = Property(item, "context_length") is { ValueKind: JsonValueKind.Number } context
                    && context.TryGetInt32(out var size) ? size : null
            };
        }
    }
}
