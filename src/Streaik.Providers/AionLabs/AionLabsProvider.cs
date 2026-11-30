using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class AionLabsProviderRegistration
{
    public static IServiceCollection AddAionLabs(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AionLabsProvider.Id, "https://api.aionlabs.ai/v1/");
        return services.AddProvider<AionLabsProvider>(AionLabsProvider.Id);
    }
}

internal sealed class AionLabsProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "aionlabs";
    private readonly BearerTextEndpoints _text = new(clients, credentials, Id);

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamResponseAsync(request, headers, ct);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        // Discovery is opt-in in Streaik, even though the upstream catalog is public.
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        using var client = CreateClient();
        var body = await NativeHttp.GetAsync<JsonElement>(client, "models", static _ => { }, ct);
        var items = body.ValueKind == JsonValueKind.Array ? body
            : Property(body, "models") is { ValueKind: JsonValueKind.Array } models ? models : Property(body, "data");
        foreach (var item in Array(items))
        {
            if (String(item, "id") is not { Length: > 0 } id) continue;
            var prices = Property(item, "pricing");
            var input = Price(prices, "prompt") ?? Price(prices, "input");
            var output = Price(prices, "completion") ?? Price(prices, "output");
            yield return new Model
            {
                Id = id, Name = String(item, "name") ?? id, OwnedBy = "AionLabs", Type = "language",
                Description = String(item, "description"), ContextWindow = Integer(item, "context_length"),
                MaxTokens = Integer(item, "max_completion_tokens"),
                Created = DateTimeOffset.TryParse(String(item, "date"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
                    ? date.ToUnixTimeSeconds() : ProviderModelJson.ReadCreated(item),
                Pricing = input is >= 0 && output is >= 0
                    ? new() { Input = input.Value, Output = output.Value, InputCacheRead = Price(prices, "input_cache_read") } : null
            };
        }
    }

    private static int? Integer(JsonElement item, string key)
        => Property(item, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : null;

    private static decimal? Price(JsonElement item, string key)
        => ProviderPrices.TokenPrice(Property(item, key)) is >= 0 and var price ? price : null;
}
