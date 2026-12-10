using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class AgenticsRegistration
{
    public const string Id = "agentics";

    public static IServiceCollection AddAgentics(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, Id, "https://api.agentics.co.za/v1/");
        PublicMediaDelivery.AddClient(services, AgenticsProvider.Assets);
        services.AddMemoryCache();
        return services.AddProvider<AgenticsProvider>(Id);
    }
}

internal sealed partial class AgenticsProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleChatEmbeddingProvider(clients, credentials, AgenticsRegistration.Id, ""), IResponsesProvider,
        IImageModelRoutingProvider, IStreamingImagesProvider, IChatAudioRoutingProvider, IStreamingSpeechProvider, ITranscriptionProvider
{
    internal const string Assets = "agentics-assets";
    private const string Id = AgenticsRegistration.Id;
    private const string Agent = "agent";

    protected override JsonElement EmbeddingMetadataBody(JsonElement body) => NativeMediaOptions.SafeResult(body, ApiKey());

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key) yield break;
        var known = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (id, type) in new[] { (Agent, "language"), ("embed", "embedding"), ("tts", "speech"), ("stt", "transcription") })
        {
            known.Add(id);
            yield return new() { Id = id, Name = id, OwnedBy = Id, Type = type, Tags = id == Agent ? ["agent"] : null };
        }
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (!known.Add(model.Id)) continue;
            if (model.Type == "model") model.Type = model.Id.Contains("embed", StringComparison.OrdinalIgnoreCase) ? "embedding" : "language";
            yield return model;
        }
        using var client = CreateClient();
        foreach (var model in await ImageModelsAsync(client, key, ct))
            if (known.Add(model.Id)) yield return model;
        using var request = new HttpRequestMessage(HttpMethod.Get, "audio/voices");
        request.Headers.Authorization = new("Bearer", key);
        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) yield break; // Voice discovery is optional for the API key.
        var voices = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        foreach (var voice in Array(Property(voices, "voices")))
        {
            if (String(voice, "id") is not { Length: > 0 } voiceId || !known.Add($"tts/{voiceId}")) continue;
            var tags = new List<string> { "voice" };
            if (String(voice, "gender") is { Length: > 0 } gender) tags.Add(gender);
            if (voiceId == String(voices, "defaultVoice")) tags.Add("default");
            yield return new() { Id = $"tts/{voiceId}", Name = String(voice, "name") ?? voiceId, Type = "speech", OwnedBy = Id, Tags = [.. tags] };
        }
    }

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct)
    {
        if (model is Agent or "embed" || IsSpeechModel(model) || IsTranscriptionModel(model)) return false;
        using var client = CreateClient();
        return (await ImageModelsAsync(client, ApiKey(), ct)).Any(item => item.Id == model);
    }

    private async Task<Model[]> ImageModelsAsync(HttpClient client, string key, CancellationToken ct)
    {
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        var cacheKey = (Id, "image-models", digest);
        if (cache.TryGetValue(cacheKey, out var cached) && cached is Model[] models) return models;
        var body = await NativeHttp.GetAsync<JsonElement>(client, "images/models", Bearer(key), ct);
        models = Array(Property(body, "data")).Where(item => String(item, "name") is { Length: > 0 }).Select(item => new Model
        {
            Id = String(item, "name")!, Name = String(item, "name")!, Type = "image", OwnedBy = String(item, "provider") ?? Id,
            Description = String(item, "description")
        }).ToArray();
        cache.Set(cacheKey, models, TimeSpan.FromMinutes(15));
        return models;
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var turn = new AgentResponses(Agent, Id);
        ResponseResult? completed = null;
        await foreach (var _ in AgentTurnAsync(turn, request, headers, ct, result => completed = result)) { }
        return completed!;
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var turn = new AgentResponses(Agent, Id);
        await foreach (var part in AgentTurnAsync(turn, request, headers, ct, _ => { })) yield return part;
    }

    private async IAsyncEnumerable<ResponseStreamPart> AgentTurnAsync(AgentResponses turn, ResponseRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct, Action<ResponseResult> completed)
    {
        var payload = AgentResponses.Options(request, Id);
        var messages = request.Input?.Items?.OfType<ResponseInputMessage>().ToList() ?? [];
        if (messages.Count > 0 && !payload.ContainsKey("context"))
            NativeMediaOptions.Set(payload, "context", messages.Take(messages[^1].Role == ResponseRole.User ? messages.Count - 1 : messages.Count)
                .Select(message => new { role = message.Role.ToString().ToLowerInvariant(), content = MessageText(message) })
                .Where(message => !string.IsNullOrWhiteSpace(message.content)).ToArray());
        if (!payload.ContainsKey("message"))
        {
            var message = request.Input?.Text ?? (messages.LastOrDefault(m => m.Role == ResponseRole.User) is { } user
                ? MessageText(user) : request.Instructions);
            if (string.IsNullOrWhiteSpace(message)) throw new ProviderRequestException("Agentics requires a user message.");
            NativeMediaOptions.Set(payload, "message", message);
        }
        if (request.MaxOutputTokens is { } limit && !payload.ContainsKey("maxTokens")) NativeMediaOptions.Set(payload, "maxTokens", limit);
        if (!payload.ContainsKey("tools") && request.Tools is { Count: > 0 })
            NativeMediaOptions.Set(payload, "tools", request.Tools.Select(tool => tool.Extra?.GetValueOrDefault("name") is { ValueKind: JsonValueKind.String } name
                ? name.GetString() : tool.Type).OfType<string>().ToArray());

        var key = ApiKey();
        using var client = CreateClient();
        var raw = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, "agent/message", payload, Bearer(key), headers, Json, ct);
        var safe = NativeMediaOptions.SafeResult(raw, key);
        var usage = Property(raw, "tokensUsed").ValueKind == JsonValueKind.Number && Property(raw, "tokensUsed").TryGetInt32(out var tokens)
            ? new ResponseUsage { TotalTokens = tokens } : null;
        var text = String(safe, "response") ?? String(safe, "message") ?? String(safe, "text") ?? String(safe, "output");
        yield return turn.Created();
        if (string.IsNullOrWhiteSpace(text) && Property(safe, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
        {
            var failure = turn.Failed(safe, "Agentics could not complete the agent turn.", usage);
            completed(failure.Response!);
            yield return failure;
            yield break;
        }
        if (text is { Length: > 0 }) foreach (var part in turn.Text(text)) yield return part;
        var finish = turn.Finished(safe, usage);
        completed(finish.Response!);
        yield return finish;
    }

    private static string MessageText(ResponseInputMessage message) => message.Content.Text ?? string.Join('\n',
        (message.Content.Parts ?? []).Select(part => part is InputTextPart text ? text.Text
            : throw new ProviderRequestException("The Agentics agent accepts text messages.", 422)));
}
