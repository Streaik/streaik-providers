using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.WaveSpeed;

public static class WaveSpeedRegistration
{
    public static IServiceCollection AddWaveSpeed(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, WaveSpeedProvider.Id, "https://llm.wavespeed.ai/v1/");
        return services.AddProvider<WaveSpeedProvider>(WaveSpeedProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class WaveSpeedProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IResponsesProvider, IMessagesProvider, INativeChatOptionsProvider
{
    internal const string Id = "wavespeed";
    private readonly BearerTextEndpoints _text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01");

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamResponseAsync(request, headers, ct);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamMessageAsync(request, headers, ct);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        var key = ConfiguredApiKey();
        var body = await NativeHttp.GetAsync<JsonElement>(client, "models", string.IsNullOrWhiteSpace(key) ? _ => { } : Bearer(key), ct);
        foreach (var item in Array(body.ValueKind == JsonValueKind.Array ? body : Property(body, "data")))
        {
            ct.ThrowIfCancellationRequested();
            var model = String(item, "id");
            if (string.IsNullOrWhiteSpace(model)) continue;
            yield return new() { Id = model, Name = String(item, "name") ?? model, Type = "language", OwnedBy = String(item, "owned_by") ?? Id,
                Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item),
                ContextWindow = ProviderModelJson.ReadInt32(item, "context_window"), MaxTokens = ProviderModelJson.ReadInt32(item, "max_tokens"), Pricing = Pricing(item) };
        }
    }

    protected override ModelPricing? Pricing(JsonElement model)
    {
        var pricing = Property(model, "pricing");
        var currency = String(pricing, "currency") ?? String(model, "currency");
        if (currency is not null && !currency.Equals("USD", StringComparison.OrdinalIgnoreCase)) return null;
        var unit = String(pricing, "unit");
        var perMillion = string.Equals(unit, "per_1m_tokens", StringComparison.OrdinalIgnoreCase);
        if (unit is not null && !perMillion) return null;
        if (Price("input") is not { } input || Price("output") is not { } output) return null;
        return new() { Input = input, Output = output, InputCacheRead = Price("input_cache_read"), InputCacheWrite = Price("input_cache_write") };

        decimal? Price(string name) => (Amount(name + "_per_1m_tokens") ?? (perMillion ? Amount(name) : null)) / 1_000_000m;
        decimal? Amount(string name) => Property(pricing, name) is { ValueKind: JsonValueKind.Number } value
            && value.TryGetDecimal(out var number) && number >= 0 ? number : null;
    }
}
