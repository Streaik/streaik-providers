using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Helicone;

public static class HeliconeRegistration
{
    public static IServiceCollection AddHelicone(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, HeliconeProvider.Id, "https://ai-gateway.helicone.ai/v1/");
        ProviderServiceCollectionExtensions.AddClient(services, HeliconeProvider.Registry, "https://api.helicone.ai/v1/public/model-registry/");
        return services.AddProvider<HeliconeProvider>(HeliconeProvider.Id);
    }
}

internal sealed class HeliconeProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "helicone", Registry = "helicone-registry";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, providerOptionsEnvelope: true, legacyMetadata: true);
    protected override bool AcceptChatOptionEnvelopes => true;
    public bool UsesScopedChatOptions => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient(Registry);
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "models", static _ => { }, ct);
        foreach (var item in Array(Property(Property(catalog, "data"), "models")))
        {
            if (String(item, "id") is not { Length: > 0 } id || Property(item, "active").ValueKind == JsonValueKind.False) continue;
            yield return new() { Id = id, Type = "language", Name = String(item, "name") ?? id,
                OwnedBy = String(item, "author") ?? Id, Description = String(item, "description"),
                ContextWindow = Property(item, "contextLength") is { ValueKind: JsonValueKind.Number } window && window.TryGetInt32(out var size)
                    ? size : ReadContextWindow(item) };
        }
    }

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);
}
