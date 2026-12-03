using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class CircuitNotionRegistration
{
    public static IServiceCollection AddCircuitNotion(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, "circuitnotion", "https://api.circuitnotion.com/v1/");
        return services.AddProvider<CircuitNotionProvider>("circuitnotion");
    }
}

internal sealed class CircuitNotionProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, "circuitnotion"), INativeChatOptionsProvider
{
    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        var result = await FetchModelsAsync(key, ct);
        foreach (var entry in Array(Property(result, "data")))
        {
            ct.ThrowIfCancellationRequested();
            if (String(entry, "id") is not { Length: > 0 } id) continue;
            yield return new Model
            {
                Id = id, Name = String(entry, "name") ?? id, Type = "language",
                OwnedBy = String(entry, "owned_by") ?? ProviderId, Description = String(entry, "description"),
                ContextWindow = Integer(entry, "context_window"), MaxTokens = Integer(entry, "max_output_tokens"),
                Created = ProviderModelJson.ReadCreated(entry)
            };
        }
    }

    private static int? Integer(JsonElement value, string name)
        => Property(value, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var result) ? result : null;
}
