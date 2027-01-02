using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class WebvinesRegistration
{
    public static IServiceCollection AddWebvines(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, WebvinesProvider.Id, "https://ai.webvines.de/v1/");
        return services.AddProvider<WebvinesProvider>(WebvinesProvider.Id);
    }
}

internal sealed class WebvinesProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, "")
{
    internal const string Id = "webvines";

    protected override Action<object, HttpResponseMessage> ObserveTextResponse => ReportedProviderCost.RemoveEcho;

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
}
