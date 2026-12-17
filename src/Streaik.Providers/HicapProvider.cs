using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class HicapProviderRegistration
{
    public static IServiceCollection AddHicap(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, HicapProvider.Id, "https://api.hicap.ai/v1/");
        return services.AddProvider<HicapProvider>(HicapProvider.Id);
    }
}

internal sealed class HicapProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "hicap";
    protected override bool HasPublicCatalog => true;
    protected override bool AcceptChatOptionEnvelopes => true;
    protected override Action<HttpRequestHeaders> ChatAuth()
    {
        var key = ApiKey();
        return headers => headers.Add("api-key", key);
    }

    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, "models", static _ => { }, ct);
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.PostAsync<Dictionary<string, JsonElement>, ResponseResult>(client, "responses",
            ResponsePayload(request, false), ChatAuth(), headers, ResponseJson.Default, ct);
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        await foreach (var part in NativeHttp.StreamAsync<Dictionary<string, JsonElement>, ResponseStreamPart>(client, "responses",
            ResponsePayload(request, true), ChatAuth(), headers, ResponseJson.Default,
            part => part.Type is "response.completed" or "response.failed" or "response.incomplete" or "error", ct))
            yield return part;
    }

    private static Dictionary<string, JsonElement> ResponsePayload(ResponseRequest request, bool stream)
        => NativeOptionsPayload.Build(request, Id, ResponseJson.Default, stream, mediaOptions: true, legacyMetadata: true);
}
