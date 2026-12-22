using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Inferel;

public static class InferelProviderRegistration
{
    public static IServiceCollection AddInferel(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, InferelProvider.Id, "https://inference.inferel.ai/v1/");
        ProviderServiceCollectionExtensions.AddClient(services, InferelProvider.Queue, "https://console.inferel.ai/api/v1/queue/apikey/");
        PublicMediaDelivery.AddClient(services, InferelProvider.Assets);
        return services.AddProvider<InferelProvider>(InferelProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class InferelProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IResponsesProvider, IMessagesProvider
{
    internal const string Id = "inferel";
    internal const string Queue = "inferel-queue";
    internal const string Assets = "inferel-assets";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        providerOptionsEnvelope: true, legacyMetadata: true);
    private readonly Dictionary<string, JsonElement> details = new(StringComparer.Ordinal);

    protected override bool AcceptChatOptionEnvelopes => true;
    protected override string ReadModelType(JsonElement model) => "language";
    protected override int? ReadMaxTokens(JsonElement model)
        => Property(model, "max_completion_tokens") is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var count)
            ? count : base.ReadMaxTokens(model);

    protected override ModelPricing? Pricing(JsonElement model)
    {
        var raw = Property(model, "pricing");
        return ProviderPrices.ReadPair(raw, "prompt", "completion") is { } pair ? new()
        {
            Input = pair.Input, Output = pair.Output,
            InputCacheRead = ProviderPrices.TokenPrice(Property(raw, "input_cache_read")),
            InputCacheWrite = ProviderPrices.TokenPrice(Property(raw, "input_cache_write"))
        } : null;
    }

    protected override object BuildCompatiblePayload(ChatCompletionOptions request, bool stream)
    {
        var body = NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true,
            scopedOverrides: StreamingOptions);
        if (stream) body.TryAdd("stream_options", JsonSerializer.SerializeToElement(new { include_usage = true }));
        return body;
    }

    private static readonly HashSet<string> StreamingOptions = new(StringComparer.Ordinal) { "stream_options" };

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct)) yield return model;
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var root = await QueueGet("models", ct);
        foreach (var row in Array(Property(root, "model_ids")))
        {
            if (row.ValueKind != JsonValueKind.String || row.GetString() is not { Length: > 0 } id) continue;
            var detail = await ModelDetail(id, ct);
            if (MediaType(detail, id) is not { } type) continue;
            yield return new() { Id = id, Name = String(detail, "name") ?? id, Type = type, OwnedBy = "Inferel", Description = String(detail, "description") };
        }
    }

    private static string? MediaType(JsonElement detail, string model)
        => (String(detail, "model_type") ?? String(detail, "type"))?.ToLowerInvariant() switch
        {
            "image" => "image", "video" => "video",
            null when new[] { "video", "kling", "veo", "wan2", "seedance", "sora", "hunyuan" }.Any(s => model.Contains(s, StringComparison.OrdinalIgnoreCase)) => "video",
            null when new[] { "image", "flux", "sdxl", "diffusion", "imagen", "ideogram", "recraft", "seedream" }.Any(s => model.Contains(s, StringComparison.OrdinalIgnoreCase)) => "image",
            _ => null
        };

    internal async Task<string?> ResolveMediaTypeAsync(string model, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) return null;
        try { return MediaType(await ModelDetail(model, ct), model); }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound) { return null; }
    }

    private async Task<JsonElement> ModelDetail(string model, CancellationToken ct)
    {
        if (details.TryGetValue(model, out var detail)) return detail;
        return details[model] = await QueueGet("models/" + Segment(model), ct);
    }

    private async Task<JsonElement> QueueGet(string path, CancellationToken ct)
    {
        using var client = CreateClient(Queue);
        return await NativeHttp.GetAsync<JsonElement>(client, path, Bearer(ApiKey()), ct);
    }

    private static string Segment(string id) => string.IsNullOrWhiteSpace(id) || id is "." or ".."
        ? throw new ProviderRequestException("Invalid Inferel identifier.") : Uri.EscapeDataString(id);

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);
}
