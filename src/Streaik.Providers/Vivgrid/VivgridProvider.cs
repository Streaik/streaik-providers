using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class VivgridProviderRegistration
{
    public static IServiceCollection AddVivgrid(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, VivgridProvider.Id, "https://api.vivgrid.com/v1/");
        PublicMediaDelivery.AddClient(services, VivgridProvider.Assets);
        services.AddMemoryCache();
        return services.AddProvider<VivgridProvider>(VivgridProvider.Id);
    }
}

internal sealed partial class VivgridProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleChatProvider(clients, credentials, Id), IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "vivgrid", Assets = Id + "-assets";
    private readonly BearerTextEndpoints _responses = new(clients, credentials, Id, providerOptionsEnvelope: true, legacyMetadata: true);
    protected override bool AcceptChatOptionEnvelopes => true;

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _responses.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _responses.StreamResponseAsync(request, headers, ct);

    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        // Media routing uses this same catalog. Do not mix lists from different API keys.
        var partition = (Id, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))));
        if (cache.TryGetValue<JsonElement>(partition, out var cached)) return cached;
        var page = await base.FetchModelsAsync(key, ct);
        if (page.ValueKind != JsonValueKind.Array && Property(page, "data").ValueKind != JsonValueKind.Array)
            throw new JsonException("Vivgrid returned no model catalog.");
        cache.Set(partition, page, TimeSpan.FromMinutes(5));
        return page;
    }

    internal async Task<Model?> FindModelAsync(string model, CancellationToken ct)
    {
        try
        {
            await foreach (var entry in ListModelsAsync(ct))
                if (entry.Id == model) return entry;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            // Catalog downtime does not block a request that explicitly names the provider.
        }
        return null;
    }
}
