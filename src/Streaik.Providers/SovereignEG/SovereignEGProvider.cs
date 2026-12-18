using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;

namespace Streaik.Providers.SovereignEG;

public static class SovereignEGRegistration
{
    public static IServiceCollection AddSovereignEG(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SovereignEGProvider.Id, "https://backend.sovereigneg.com/");
        return services.AddProvider<SovereignEGProvider>(SovereignEGProvider.Id);
    }
}

internal sealed class SovereignEGProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, "v1/")
{
    internal const string Id = "sovereigneg";

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, MediaHttp.Json, stream, mediaOptions: true, legacyMetadata: true);

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, Id, MediaHttp.Json, mediaOptions: true, legacyMetadata: true);
}
