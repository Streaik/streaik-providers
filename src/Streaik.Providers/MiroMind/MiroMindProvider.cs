using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.MiroMind;

public static class MiroMindProviderRegistration
{
    public static IServiceCollection AddMiroMind(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, MiroMindProvider.Id, "https://api.miromind.ai/v1/");
        return services.AddProvider<MiroMindProvider>(MiroMindProvider.Id);
    }
}

internal sealed class MiroMindProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "miromind";
    private readonly BearerTextEndpoints _text = new(clients, credentials, Id, providerOptionsEnvelope: true, legacyMetadata: true);

    protected override bool AcceptChatOptionEnvelopes => true;

    protected override int? ReadMaxTokens(JsonElement model)
        => Property(model, "max_completion_tokens") is { ValueKind: JsonValueKind.Number } max && max.TryGetInt32(out var tokens)
            ? tokens : base.ReadMaxTokens(model);

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamResponseAsync(request, headers, ct);
}
