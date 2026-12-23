using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class MusherRegistration
{
    public static IServiceCollection AddMusher(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, MusherProvider.Id, (sp, client) =>
        {
            var settings = sp.GetService<IProviderRequestSettings>();
            var config = sp.GetRequiredService<IConfiguration>();
            var slug = settings?.Require(MusherProvider.Id, "Slug") ?? config["Providers:musher:Slug"] ?? config["MUSHER_SLUG"];
            var hash = settings?.Require(MusherProvider.Id, "Hash") ?? config["Providers:musher:Hash"] ?? config["MUSHER_HASH"];
            if (!LabelPart(slug) || !LabelPart(hash) || slug!.Length + 1 + hash!.Length > 63)
                throw new ProviderRequestException("Provide the exact Slug and Hash from the Musher inference gateway hostname.", settings is null ? 503 : 400);
            client.BaseAddress = new Uri($"https://{slug}-{hash}.llm.musher.ai/");
        });
        return services.AddProvider<MusherProvider>(MusherProvider.Id, "anthropic-version", "anthropic-beta");
    }

    private static bool LabelPart(string? label) => label is { Length: > 0 and <= 63 }
        && char.IsAsciiLetterOrDigit(label[0]) && char.IsAsciiLetterOrDigit(label[^1])
        && label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');
}

internal sealed class MusherProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, "openai/v1/"), IMessagesProvider
{
    internal const string Id = "musher";
    private const string AnthropicPath = "anthropic/v1/";
    private readonly BearerTextEndpoints text = new(clients, new InferenceCredentials(credentials), Id,
        messagesPath: AnthropicPath + "messages", defaultAnthropicVersion: "2023-06-01", messagesApiKeyOnly: true, providerOptionsEnvelope: true);

    internal async Task<bool> IsMessagesOnlyAsync(string model, CancellationToken ct)
    {
        // Check the documented names on each protocol. Never retry a generation on another protocol.
        if (model is "." or "..") return false;
        var key = InferenceKey(ApiKey());
        using var client = CreateClient();
        var path = "models/" + Uri.EscapeDataString(model);
        try
        {
            var (_, openaiError) = await ModelsAsync(client, CompatiblePath(path), Bearer(key), ct);
            if (openaiError is null) return false;
            var (_, anthropicError) = await ModelsAsync(client, AnthropicPath + path, AnthropicAuth(key), ct);
            return anthropicError is null;
        }
        catch (HttpRequestException) when (!ct.IsCancellationRequested) { return false; }
    }

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, MessageHeaders(headers), ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, MessageHeaders(headers), ct);

    protected override Action<HttpRequestHeaders> ChatAuth() => Bearer(InferenceKey(ApiKey()));

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true);

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true);

    protected override Dictionary<string, string?> EmbeddingResponseHeaders(Dictionary<string, string?> headers)
    {
        var safe = base.EmbeddingResponseHeaders(headers);
        foreach (var name in new[] { "X-Musher-Request-Id", "X-Musher-Model", "X-Musher-Upstream-Vendor", "X-Musher-Upstream-Model", "X-Musher-Config-Revision" })
            if (headers.TryGetValue(name, out var value)) safe[name] = value;
        return safe;
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key) yield break;
        InferenceKey(key);
        using var client = CreateClient();
        var (openai, openaiError) = await ModelsAsync(client, CompatiblePath("models"), Bearer(key), ct);
        var (anthropic, anthropicError) = await ModelsAsync(client, AnthropicPath + "models", AnthropicAuth(key), ct);
        if (openaiError is not null && anthropicError is not null) throw openaiError;

        var seen = new HashSet<(string, string)>();
        foreach (var row in Array(Property(openai, "data")))
        {
            if (String(row, "id") is not { Length: > 0 } model) continue;
            var outputs = Array(Property(Property(row, "architecture"), "output_modalities"))
                .Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()).ToArray();
            var embedding = outputs.Contains("embedding") || outputs.Contains("embeddings");
            if (embedding && seen.Add((model, "embedding"))) yield return OpenAiModel(row, model, "embedding");
            if ((!embedding || outputs.Contains("text")) && seen.Add((model, "language"))) yield return OpenAiModel(row, model, "language");
        }
        foreach (var row in Array(Property(anthropic, "data")))
        {
            if (String(row, "id") is not { Length: > 0 } model || !seen.Add((model, "language"))) continue;
            yield return new() { Id = model, Name = String(row, "display_name") ?? model, Type = "language", OwnedBy = Id,
                Created = ProviderModelJson.ReadCreated(row), ContextWindow = PositiveInt(row, "max_input_tokens"), MaxTokens = PositiveInt(row, "max_tokens") };
        }
    }

    private static async Task<(JsonElement Body, HttpRequestException? Disabled)> ModelsAsync(HttpClient client, string path,
        Action<HttpRequestHeaders> auth, CancellationToken ct)
    {
        try { return (await NativeHttp.GetAsync<JsonElement>(client, path, auth, ct), null); }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound) { return (default, ex); }
    }

    private static Action<HttpRequestHeaders> AnthropicAuth(string key) => headers =>
    {
        headers.Add("x-api-key", key);
        headers.Add("anthropic-version", "2023-06-01");
    };

    private static Model OpenAiModel(JsonElement row, string model, string type) => new()
    {
        Id = model, Name = String(row, "name") ?? model, Type = type, OwnedBy = String(row, "owned_by") ?? Id,
        Created = ProviderModelJson.ReadCreated(row), ContextWindow = PositiveInt(row, "context_length"),
        MaxTokens = PositiveInt(Property(row, "top_provider"), "max_completion_tokens"),
        Pricing = PricingFor(row)
    };

    private static ModelPricing? PricingFor(JsonElement row)
    {
        var pricing = Property(row, "pricing");
        var price = ProviderPrices.ReadPair(pricing, "prompt", "completion");
        if (price is null) return null;
        price.InputCacheRead = ProviderPrices.TokenPrice(Property(pricing, "input_cache_read"));
        price.InputCacheWrite = ProviderPrices.TokenPrice(Property(pricing, "input_cache_write"));
        return price;
    }

    private static int? PositiveInt(JsonElement row, string name) => Property(row, name) is { ValueKind: JsonValueKind.Number } value
        && value.TryGetInt32(out var number) && number > 0 ? number : null;

    private static Dictionary<string, string> MessageHeaders(IReadOnlyDictionary<string, string> headers)
        => headers.Where(header => header.Key.Equals("anthropic-version", StringComparison.OrdinalIgnoreCase)
            || header.Key.Equals("anthropic-beta", StringComparison.OrdinalIgnoreCase)).ToDictionary(StringComparer.OrdinalIgnoreCase);

    private static string InferenceKey(string key) => key.StartsWith("mush_inf_", StringComparison.Ordinal) ? key
        : throw new ProviderRequestException("Musher inference requires an inference gateway key, not an organization API key or session token.", 401);

    private sealed class InferenceCredentials(IProviderCredentials inner) : IProviderCredentials
    {
        public string? GetApiKey(string providerId) => inner.GetApiKey(providerId) is { Length: > 0 } key ? InferenceKey(key) : null;
    }
}
