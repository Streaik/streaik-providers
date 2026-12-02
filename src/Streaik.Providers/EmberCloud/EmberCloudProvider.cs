using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class EmberCloudRegistration
{
    public static IServiceCollection AddEmberCloud(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, EmberCloudProvider.Id, "https://api.embercloud.ai/v1/");
        return services.AddProvider<EmberCloudProvider>(EmberCloudProvider.Id);
    }
}

internal sealed class EmberCloudProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "embercloud";

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var key = ConfiguredApiKey();
        if (string.IsNullOrWhiteSpace(key)) yield break;
        var body = await FetchModelsAsync(key, ct);
        foreach (var item in Array(Property(body, "data")))
        {
            if (String(item, "id") is not { Length: > 0 } id || Property(item, "active").ValueKind == JsonValueKind.False) continue;
            yield return new()
            {
                Id = id, Name = String(item, "name") ?? id, OwnedBy = String(item, "owned_by") ?? Id, Type = "language",
                Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item),
                ContextWindow = Limit(item, "context_length"), MaxTokens = Limit(item, "max_output_length"),
                Pricing = ProviderPrices.ReadPair(Property(item, "pricing"), "prompt", "completion")
            };
        }
    }

    private static int? Limit(JsonElement model, string field)
        => Property(model, field) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var limit) ? limit : null;
}
