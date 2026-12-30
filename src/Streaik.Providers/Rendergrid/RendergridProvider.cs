using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Messages;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class RendergridRegistration
{
    public static IServiceCollection AddRendergrid(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, RendergridProvider.Id, (_, client) =>
        {
            client.BaseAddress = new Uri("https://api.rendergrid.io/");
            client.Timeout = TimeSpan.FromMinutes(16);
        });
        PublicMediaDelivery.AddClient(services, RendergridProvider.Assets);
        return services.AddProvider<RendergridProvider>(RendergridProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class RendergridProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id, "v1/"), IResponsesProvider, IMessagesProvider, INativeChatOptionsProvider
{
    internal const string Id = "rendergrid", Assets = "rendergrid-assets";
    private const string Media = "api/public/v1/";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, prefix: "v1/", defaultAnthropicVersion: "2023-06-01", providerOptionsEnvelope: true);
    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;
    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);
    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);
    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);
    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);

    private async Task<JsonElement> MediaCatalogAsync(CancellationToken ct)
    {
        using var client = CreateClient();
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, Media + "models", ChatAuth(), ct);
        return Property(catalog, "models");
    }

    internal async Task<string?> ResolveTypeAsync(string model, CancellationToken ct)
    {
        if (model is "gpt-6.2-sol" or "gpt-6.2-astra" or "gpt-6.3-astra") return "language";
        return String(Array(await MediaCatalogAsync(ct)).FirstOrDefault(row => String(row, "id") == model), "category");
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var media = await MediaCatalogAsync(ct);
        var seen = new HashSet<(string, string)>();
        var mediaIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in Array(media))
        {
            if (String(row, "id") is not { Length: > 0 } id) continue;
            mediaIds.Add(id);
            var type = String(row, "category");
            if (type is not ("image" or "video") || !seen.Add((id, type))) continue;
            // These are per-operation tiers, not token rates. Only final inference costs are billed.
            yield return new() { Id = id, Type = type, Name = String(row, "display_name") ?? id, OwnedBy = "Rendergrid" };
        }
        using var client = CreateClient();
        JsonElement list;
        try { list = await NativeHttp.GetAsync<JsonElement>(client, "v1/models", ChatAuth(), ct); }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Forbidden) { yield break; }
        foreach (var row in Array(Property(list, "data")))
        {
            if (String(row, "id") is not { Length: > 0 } id || !seen.Add((id, "language")) ||
                mediaIds.Contains(id) && Property(row, "context_window").ValueKind == JsonValueKind.Undefined) continue;
            yield return new() { Id = id, Type = "language", OwnedBy = String(row, "owned_by") ?? "Rendergrid",
                Name = String(row, "display_name") ?? id, ContextWindow = Limit(row, "context_window"), MaxTokens = Limit(row, "max_output_tokens") };
        }
        static int? Limit(JsonElement row, string name) => Property(row, name) is { ValueKind: JsonValueKind.Number } n && n.TryGetInt32(out var v) ? v : null;
    }
}
