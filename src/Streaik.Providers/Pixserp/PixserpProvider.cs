using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class PixserpRegistration
{
    public static IServiceCollection AddPixserp(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, PixserpProvider.Id, "https://pixserp.com/api/v1/");
        return services.AddProvider<PixserpProvider>(PixserpProvider.Id);
    }
}

internal sealed class PixserpProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "pixserp";
    private readonly BearerTextEndpoints _responses = new(clients, credentials, Id, providerOptionsEnvelope: true, legacyMetadata: true);
    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;

    protected override string? ReadModelDescription(JsonElement model)
    {
        var details = new List<string>();
        if (base.ReadModelDescription(model) is { Length: > 0 } description) details.Add(description);
        if (String(model, "depth") is { Length: > 0 } depth) details.Add($"{depth} depth.");
        // This is a fixed request price, not a token rate.
        if (ProviderPrices.TokenPrice(Property(model, "price_per_request_usd")) is >= 0 and var price)
            details.Add($"${price.ToString("0.############################", CultureInfo.InvariantCulture)} per request.");
        if (Property(model, "max_tool_calls") is { ValueKind: JsonValueKind.Number } limit && limit.TryGetInt32(out var count))
            details.Add($"Max {count.ToString(CultureInfo.InvariantCulture)} tool calls.");
        return details.Count > 0 ? string.Join(' ', details) : null;
    }

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _responses.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _responses.StreamResponseAsync(request, headers, ct);
}
