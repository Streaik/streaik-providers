using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class StellarBaseRegistration
{
    public static IServiceCollection AddStellarBase(this IServiceCollection services)
    {
        services.AddMemoryCache();
        ProviderServiceCollectionExtensions.AddClient(services, StellarBaseProvider.Id, "https://cloud.stellarbase.ai/");
        return services.AddProvider<StellarBaseProvider>(StellarBaseProvider.Id);
    }
}

internal sealed partial class StellarBaseProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, "v1/"), IImageProvider, ITranscriptionProvider, INativeAudioTranscriptionProvider
{
    internal const string Id = "stellarbase";
    private const string Chat = "/v1/chat/completions", Embeddings = "/v1/embeddings",
        Generate = "/v1/images/generations", Edit = "/v1/images/edits", Transcription = "/v1/audio/transcriptions";
    private static readonly Dictionary<string, string> Policies = new(StringComparer.Ordinal)
    {
        ["@route:cheap-first"] = "Cheap First", ["@route:fast-first"] = "Fast First",
        ["@route:best"] = "Best", ["@route:balanced"] = "Balanced (Default)",
        ["@route:code"] = "Code", ["@route:long-context"] = "Long Context"
    };

    internal static bool IsPolicy(string model) => model.StartsWith("@route:", StringComparison.Ordinal);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        var catalog = await CatalogAsync(key, ct);
        var seen = new HashSet<(string, string)>();
        foreach (var item in Array(catalog))
        {
            if (String(item, "id") is not { Length: > 0 } id || Policies.ContainsKey(id)) continue;
            foreach (var type in Types(item))
                if (seen.Add((id, type)))
                    yield return new() { Id = id, Type = type, Name = String(item, "display_name") ?? String(item, "name") ?? id,
                        OwnedBy = String(item, "owned_by") ?? Id, ContextWindow = ReadContextWindow(item),
                        Created = ProviderModelJson.ReadCreated(item), Description = String(item, "description") };
        }
        foreach (var (id, name) in Policies)
            yield return new() { Id = id, Type = "language", OwnedBy = "stellarcloud", Name = $"StellarCloud Routing: {name}" };
    }

    internal async Task<string?> ResolveModelTypeAsync(string model, CancellationToken ct)
    {
        if (IsPolicy(model)) return "language";
        try
        {
            var types = Array(await CatalogAsync(ApiKey(), ct)).Where(item => String(item, "id") == model)
                .SelectMany(Types).ToHashSet(StringComparer.Ordinal);
            // On a chat route prefer chat if the same ID is also available on dedicated media routes.
            return types.Contains("language") ? "language" : types.Contains("image") ? "image"
                : types.Contains("transcription") ? "transcription" : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            // An unavailable discovery service must not prevent an explicit chat request.
            return null;
        }
    }

    private async Task<JsonElement> CatalogAsync(string key, CancellationToken ct)
    {
        var cacheKey = (Id, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))));
        if (cache.TryGetValue(cacheKey, out JsonElement cached)) return cached;
        var items = Property(await FetchModelsAsync(key, ct), "data");
        if (items.ValueKind != JsonValueKind.Array) throw new JsonException("Missing StellarCloud model catalog.");
        cache.Set(cacheKey, items, TimeSpan.FromMinutes(2));
        return items;
    }

    private static IEnumerable<string> Types(JsonElement model) => Array(Property(model, "endpoints"))
        .Where(endpoint => endpoint.ValueKind == JsonValueKind.String)
        .Select(endpoint => endpoint.GetString() switch
        {
            Chat => "language", Embeddings => "embedding", Generate or Edit => "image", Transcription => "transcription", _ => null
        }).OfType<string>().Distinct(StringComparer.Ordinal);

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
    {
        var payload = NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);
        // The upstream sends usage in its final chunk without OpenAI's stream_options opt-in.
        payload.Remove("stream_options");
        if (!payload.TryGetValue("messages", out var messages) || messages.ValueKind != JsonValueKind.Array) return payload;
        var native = Copy(messages)!.AsArray();
        foreach (var message in native.OfType<JsonObject>())
            if (message["content"] is JsonArray parts && parts.Count > 0
                && parts.All(part => part is JsonObject obj && obj["type"] is JsonValue type && type.TryGetValue<string>(out var kind)
                    && kind == "text" && obj["text"] is JsonValue text && text.TryGetValue<string>(out _)))
                message["content"] = string.Concat(parts.Select(part => part!["text"]!.GetValue<string>()));
        NativeMediaOptions.Set(payload, "messages", native);
        return payload;
    }

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await base.CompleteChatAsync(request, headers, ct);
        if (string.IsNullOrWhiteSpace(result.Model)) result.Model = request.Model;
        return result;
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var model = request.Model;
        await foreach (var update in base.StreamChatAsync(request, headers, ct))
        {
            if (!string.IsNullOrWhiteSpace(update.Model)) model = update.Model;
            else update.Model = model;
            yield return update;
        }
    }
}
