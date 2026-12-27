using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Aditya;

public static class AdityaProviderRegistration
{
    public static IServiceCollection AddAditya(this IServiceCollection services)
    {
        services.AddMemoryCache();
        ProviderServiceCollectionExtensions.AddClient(services, AdityaProvider.Id, (_, client) =>
        {
            client.BaseAddress = new Uri("https://api.adityalab.in/v1/");
            // Aditya can wait 16 minutes before returning a non-streamed reasoning response.
            client.Timeout = TimeSpan.FromSeconds(970);
        });
        return services.AddProvider<AdityaProvider>(AdityaProvider.Id);
    }
}

internal sealed class AdityaProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleChatProvider(clients, credentials, Id, errorCode: body => String(body, "code")), INativeChatOptionsProvider
{
    internal const string Id = "adityalab";
    private static readonly object PublicPricingCacheKey = new();

    protected override object BuildCompatiblePayload(ChatCompletionOptions request, bool stream)
    {
        var body = NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true);
        if (body.TryGetValue("tools", out var tools) && tools.ValueKind == JsonValueKind.Array && tools.GetArrayLength() == 0)
            body.Remove("tools"); // The shared DTO materializes absent tools; Aditya does not accept the field.
        foreach (var name in body.Keys.ToArray())
        {
            if (name.Equals("conversation_id", StringComparison.OrdinalIgnoreCase) && body[name].ValueKind != JsonValueKind.Null)
                throw new ProviderRequestException("Aditya requests are stateless; send the full message history without conversation_id.");
            if (name.Equals("conversation_id", StringComparison.OrdinalIgnoreCase) || name is "store" or "stream_options") body.Remove(name);
        }
        return body;
    }

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await base.CompleteChatAsync(request, headers, ct);
        MapReasoningUsage(result.Usage);
        if (result.Usage is not null && await PublicRateAsync(request.Model, ct) is { } rate)
            result.AdditionalProperties = AttachRate(result.AdditionalProperties, rate);
        return result;
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var part in base.StreamChatAsync(request, headers, ct))
        {
            MapReasoningUsage(part.Usage);
            if (part.Usage is not null && await PublicRateAsync(request.Model, ct) is { } rate)
                part.AdditionalProperties = AttachRate(part.AdditionalProperties, rate);
            yield return part;
            if (part.AdditionalProperties?.ContainsKey("error") == true) yield break;
        }
    }

    private static void MapReasoningUsage(ChatCompletionUsage? usage)
    {
        if (usage?.AdditionalProperties?.GetValueOrDefault("reasoning_tokens") is not { ValueKind: JsonValueKind.Number } native
            || !native.TryGetInt32(out var count) || count < 0) return;
        // Keep both native completion_tokens (visible answer only) and the original reasoning_tokens on the wire.
        usage.CompletionTokensDetails ??= new();
        usage.CompletionTokensDetails.ReasoningTokens ??= count;
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var fetched = false;
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (!fetched)
            {
                fetched = true;
                await PublicRateAsync(model.Id, ct);
            }
            yield return model;
        }
    }

    private async Task<JsonElement?> PublicRateAsync(string model, CancellationToken ct)
    {
        var card = await cache.GetOrCreateAsync(PublicPricingCacheKey, async entry =>
        {
            using var client = CreateClient();
            client.Timeout = TimeSpan.FromSeconds(5);
            try
            {
                var rate = await NativeHttp.GetAsync<JsonElement>(client, "pricing", static _ => { }, ct);
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5);
                return rate;
            }
            catch (Exception error) when (!ct.IsCancellationRequested && error is HttpRequestException or JsonException or OperationCanceledException)
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(15);
                return default;
            }
        });
        if (String(card, "currency") != "INR" || String(card, "per") is not { } unit) return null;
        var rate = Array(Property(card, "models")).FirstOrDefault(item => String(item, "id") == model);
        if (rate.ValueKind == JsonValueKind.Undefined) rate = Property(card, "default");
        return ProviderPrices.ReadPair(rate, "input", "output") is not { } pair ? null
            : JsonSerializer.SerializeToElement(new { currency = "INR", per = unit, input = pair.Input, output = pair.Output });
    }

    private static Dictionary<string, JsonElement> AttachRate(Dictionary<string, JsonElement>? extra, JsonElement rate)
    {
        extra ??= new(StringComparer.Ordinal);
        var native = extra.GetValueOrDefault("providerMetadata");
        var metadata = native.ValueKind == JsonValueKind.Object ? native.EnumerateObject().ToDictionary(item => item.Name, item => item.Value)
            : new(StringComparer.Ordinal);
        metadata[Id] = JsonSerializer.SerializeToElement(new { pricing = rate });
        extra["providerMetadata"] = JsonSerializer.SerializeToElement(metadata);
        return extra;
    }
}
