using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class QualquerModeloRegistration
{
    public static IServiceCollection AddQualquerModelo(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, QualquerModeloProvider.Id, "https://api.qualquermodelo.com/v1/");
        return services.AddProvider<QualquerModeloProvider>(QualquerModeloProvider.Id);
    }
}

internal sealed class QualquerModeloProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IImageProvider
{
    internal const string Id = "qualquermodelo";
    protected override bool AcceptChatOptionEnvelopes => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key) yield break;
        var catalog = await FetchModelsAsync(key, ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Array(Property(catalog, "data")))
        {
            // Route suffixes and the upstream namespace are part of the native ID.
            if (String(item, "id") is { Length: > 0 } id && seen.Add(id))
                yield return new Model { Id = id, Type = "other", Name = String(item, "name") ?? id, OwnedBy = String(item, "owned_by") ?? Id,
                    Description = String(item, "description") };
            foreach (var route in Array(Property(item, "free_routes")))
                if (String(route, "route_id") is { Length: > 0 } routeId && seen.Add(routeId))
                    yield return new Model { Id = routeId, Type = "other", Name = routeId, OwnedBy = Id };
        }
    }

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        if (payload.ContainsKey("task") || payload.ContainsKey("callback_url") || payload.ContainsKey("webhook_url") || request.Stream == true)
            throw new ProviderRequestException("Only synchronous QualquerModelo image generation is supported.", 422);
        payload.Remove("stream");
        payload.TryAdd("response_format", JsonSerializer.SerializeToElement("b64_json"));
        using var client = CreateClient();
        var key = ApiKey();
        var raw = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, "images/generations", payload,
            NativeHttp.Bearer(key), headers, Json, ct);
        return CompatibleImageGeneration.ReadResult(NativeMediaOptions.SafeResult(raw, key), Id, "png", wrapProviderMetadata: true);
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("QualquerModelo image editing is not supported.", 422);
}
