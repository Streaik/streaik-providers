using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class LumecoderRegistration
{
    public static IServiceCollection AddLumecoder(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, LumecoderProvider.Id, "https://api.lumecoder.com/v1/");
        return services.AddProvider<LumecoderProvider>(LumecoderProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class LumecoderProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : BearerTextEndpoints(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        providerOptionsEnvelope: true, legacyMetadata: true), IModelListingProvider
{
    internal const string Id = "lumecoder";

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        using var client = CreateClient();
        var result = await NativeHttp.GetAsync<JsonElement>(client, "models", Auth(), ct);
        foreach (var item in Array(Property(result, "data")))
            if (String(item, "id") is { Length: > 0 } model && Property(item, "active").ValueKind != JsonValueKind.False)
                yield return new() { Id = model, Name = String(item, "name") ?? model, Type = "language",
                    OwnedBy = String(item, "owned_by") ?? Id, Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item) };
    }
}
