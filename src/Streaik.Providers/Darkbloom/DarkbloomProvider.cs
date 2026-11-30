using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class DarkbloomRegistration
{
    public static IServiceCollection AddDarkbloom(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, DarkbloomProvider.Id, "https://api.darkbloom.dev/v1/");
        return services.AddProvider<DarkbloomProvider>(DarkbloomProvider.Id);
    }
}

internal sealed class DarkbloomProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "darkbloom";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id);

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        var body = await FetchModelsAsync(key, ct);
        foreach (var item in Array(Property(body, "data")))
        {
            if (String(item, "id") is not { Length: > 0 } id) continue;
            var pricing = Property(item, "pricing");
            var input = ProviderPrices.TokenPrice(Property(pricing, "prompt"));
            var output = ProviderPrices.TokenPrice(Property(pricing, "completion"));
            yield return new Model
            {
                Id = id, Name = String(item, "name") ?? id, Type = "model", OwnedBy = String(item, "owned_by") ?? Id,
                Created = ProviderModelJson.ReadCreated(item), Description = String(item, "description"),
                ContextWindow = Int(item, "context_length"), MaxTokens = Int(item, "max_output_length"),
                Pricing = input is { } i && output is { } o ? new ModelPricing
                {
                    Input = i, Output = o, InputCacheRead = ProviderPrices.TokenPrice(Property(pricing, "input_cache_read"))
                } : null
            };
        }
    }

    private static int? Int(JsonElement item, string name)
        => Property(item, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : null;
}
