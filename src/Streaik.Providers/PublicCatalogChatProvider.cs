using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

// Model discovery is public; inference still requires the selected provider's bearer key.
internal abstract class PublicCatalogChatProvider(IHttpClientFactory clients, IProviderCredentials credentials, string id)
    : CompatibleChatProvider(clients, credentials, id), INativeChatOptionsProvider
{
    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;
    protected override bool HasPublicCatalog => true;
    protected override string ReadModelType(JsonElement model) => "language";
    protected virtual string ModelsPath => "models";

    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, ModelsPath, static _ => { }, ct);
    }
}

internal sealed class PrimeIntellectProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : PublicCatalogChatProvider(clients, credentials, Id)
{
    internal const string Id = "primeintellect";

    // The gateway also consults this public listing when pricing completed turns.
    protected override Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
        => cache.GetOrCreateAsync(typeof(PrimeIntellectProvider), entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(4);
            return base.FetchModelsAsync(key, ct);
        });

    protected override ModelPricing? Pricing(JsonElement model)
        => ProviderPrices.ReadPair(Property(model, "pricing"), "input_usd_per_mtok", "output_usd_per_mtok")
            is { Input: > 0, Output: > 0 } price
            ? new() { Input = price.Input / 1_000_000m, Output = price.Output / 1_000_000m } : null;

    protected override object BuildCompatiblePayload(ChatCompletionOptions request, bool stream)
    {
        var body = NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);
        if (stream) NativeOptionsPayload.IncludeUsage(body);
        return body;
    }
}

internal sealed class RadianceProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : PublicCatalogChatProvider(clients, credentials, Id)
{
    internal const string Id = "radiance";

    protected override int? ReadMaxTokens(JsonElement model)
        => ProviderModelJson.ReadInt32(model, "max_output_length") ?? base.ReadMaxTokens(model);
}

internal sealed class RoutePlexProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : PublicCatalogChatProvider(clients, credentials, Id)
{
    internal const string Id = "routeplex";
    private const string Router = "routeplex-ai";
    private static readonly Dictionary<string, (string? Strategy, string Name, string Description)> Routes = new(StringComparer.OrdinalIgnoreCase)
    {
        [Router] = (null, "RoutePlex AI Mode", "Automatically select a model based on prompt intent, complexity and domain, with automatic fallbacks."),
        [Router + "-cost"] = ("cost", "RoutePlex AI — Cost", "RoutePlex AI routing optimized for the lowest cost. Best for high-volume, simple tasks."),
        [Router + "-speed"] = ("speed", "RoutePlex AI — Speed", "RoutePlex AI routing optimized for the lowest latency. Best for real-time applications."),
        [Router + "-quality"] = ("quality", "RoutePlex AI — Quality", "RoutePlex AI routing optimized for the best output quality. Best for complex reasoning and coding."),
        [Router + "-balanced"] = ("balanced", "RoutePlex AI — Balanced", "RoutePlex AI routing using a fixed balance between cost and output quality.")
    };

    protected override string ModelsPath => "/api/v1/models";

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var (id, route) in Routes)
            yield return new() { Id = id, Name = route.Name, Description = route.Description, OwnedBy = "RoutePlex", Type = "language" };

        var seen = new HashSet<string>(Routes.Keys, Routes.Comparer);
        await foreach (var model in base.ListModelsAsync(ct))
            if (seen.Add(model.Id)) yield return model;
    }

    protected override int? ReadMaxTokens(JsonElement model)
        => ProviderModelJson.ReadInt32(model, "max_output_tokens") ?? base.ReadMaxTokens(model);

    protected override ModelPricing? Pricing(JsonElement model)
    {
        var price = Property(model, "pricing");
        var input = ProviderPrices.TokenPrice(Property(price, "input_per_1k"));
        var output = ProviderPrices.TokenPrice(Property(price, "output_per_1k"));
        return input is null && output is null || input < 0 || output < 0 ? null
            : new() { Input = (input ?? 0) / 1000m, Output = (output ?? 0) / 1000m };
    }

    public override Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => base.CompleteChatAsync(request, RoutingHeaders(request.Model, headers), ct);

    public override IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => base.StreamChatAsync(request, RoutingHeaders(request.Model, headers), ct);

    private static IReadOnlyDictionary<string, string> RoutingHeaders(string model, IReadOnlyDictionary<string, string> headers)
        => Routes.TryGetValue(model, out var route) && route.Strategy is { } strategy
            ? new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase) { ["X-RoutePlex-Strategy"] = strategy }
            : headers;

    protected override void PrepareCompatibleRequest(ChatCompletionOptions request)
    {
        base.PrepareCompatibleRequest(request);
        foreach (var message in request.Messages)
            if (message.Content is { Kind: ChatMessageContentKind.Parts, Parts: { Count: > 0 } parts }
                && parts.All(part => part is ChatMessageTextPart { AdditionalProperties: null or { Count: 0 }, PromptCacheBreakpoint: null }))
                message.Content = ChatMessageContentExtensions.ToText(message.Content)!;
    }

    protected override object BuildCompatiblePayload(ChatCompletionOptions request, bool stream)
    {
        var body = NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);
        if (Routes.ContainsKey(request.Model)) NativeMediaOptions.Set(body, "model", Router);
        return body;
    }
}
