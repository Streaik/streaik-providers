using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Mibyan;

public static class MibyanRegistration
{
    public static IServiceCollection AddMibyan(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, MibyanProvider.Id, "https://api.mibyanai.com/v1/");
        services.AddMemoryCache();
        return services.AddProvider<MibyanProvider>(MibyanProvider.Id, "anthropic-version");
    }
}

internal sealed class MibyanProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleChatProvider(clients, credentials, Id, errorCode: Code), INativeChatOptionsProvider, IResponsesProvider, IMessagesProvider
{
    internal const string Id = "mibyan";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, providerOptionsEnvelope: true, legacyMetadata: true, errorCode: Code);
    private static string? Code(JsonElement body) => String(Property(body, "error"), "code");
    protected override bool AcceptChatOptionEnvelopes => true;

    public override IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        (request.StreamOptions ??= new()).IncludeUsage ??= true;
        return base.StreamChatAsync(request, headers, ct);
    }

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);
    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);
    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);
    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);

    // Only the anonymous catalog is shared. Project availability is scoped to the current key.
    private async Task<Dictionary<string, JsonElement>> CatalogAsync(CancellationToken ct)
    {
        var key = (Id, "public-models");
        if (cache.TryGetValue(key, out Dictionary<string, JsonElement>? cached) && cached is not null) return cached;
        using var client = CreateClient();
        var root = await NativeHttp.GetAsync<JsonElement>(client, "/api/public/v1/models", _ => { }, ct);
        var rows = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var row in Array(Property(root, "data")))
            if (String(row, "id") is { Length: > 0 } id) rows.TryAdd(id, row);
        return cache.Set(key, rows, TimeSpan.FromMinutes(5));
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var catalog = await CatalogAsync(ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var configured = !string.IsNullOrWhiteSpace(ConfiguredApiKey());
        if (configured)
            await foreach (var project in base.ListModelsAsync(ct))
                if (seen.Add(project.Id))
                {
                    project.Type = "language";
                    yield return catalog.TryGetValue(project.Id, out var row) ? Describe(project.Id, row) : project;
                }
        foreach (var (id, row) in catalog)
        {
            if (configured && (id == "mibyan-4.1" || String(row, "owned_by") == Id)) continue;
            if (seen.Add(id)) yield return Describe(id, row);
        }
    }

    private Model Describe(string id, JsonElement row) => new()
    {
        Id = id, Type = "language", OwnedBy = String(row, "owned_by") ?? Id, Name = String(row, "name") ?? id,
        Description = ReadModelDescription(row), Created = ProviderModelJson.ReadCreated(row),
        ContextWindow = ReadContextWindow(row), Pricing = Prices(row)
    };

    private static ModelPricing? Prices(JsonElement row)
    {
        var prices = Property(row, "pricing");
        decimal? Rate(string field) => decimal.TryParse(String(prices, field), NumberStyles.Float, CultureInfo.InvariantCulture,
            out var rate) && rate >= 0 ? rate : null;
        return Rate("prompt") is { } input && Rate("completion") is { } output
            ? new() { Input = input, Output = output, InputCacheRead = Rate("input_cache_read") } : null;
    }

    internal async Task<ModelPricing?> RatesAsync(string model, CancellationToken ct)
    {
        var row = (await CatalogAsync(ct)).GetValueOrDefault(model);
        // A separate reasoning tariff cannot be calculated from aggregate output tokens.
        return Property(Property(row, "pricing"), "internal_reasoning").ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            ? Prices(row) : null;
    }
}
