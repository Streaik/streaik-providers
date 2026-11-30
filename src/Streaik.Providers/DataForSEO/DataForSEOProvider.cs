using System.Net.Http.Json;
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

public static class DataForSEORegistration
{
    public static IServiceCollection AddDataForSEO(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, DataForSEOProvider.Id, "https://api.dataforseo.com/");
        services.AddHttpClient(DataForSEOProvider.Id, client => client.Timeout = TimeSpan.FromMinutes(3));
        services.AddMemoryCache();
        return services.AddProvider<DataForSEOProvider>(DataForSEOProvider.Id);
    }
}

internal sealed partial class DataForSEOProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : IResponsesProvider, IModelListingProvider, INativeChatOptionsProvider
{
    internal const string Id = "dataforseo";
    private static readonly string[] Endpoints = ["chat_gpt", "claude", "gemini", "perplexity"];
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "model_name", "input", "messages", "instructions", "stream", "stream_options", "store", "background",
        "previous_response_id", "conversation", "tools", "tool_choice", "response_format", "metadata", "text"
    };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        foreach (var (endpoint, model) in await CatalogAsync(key, ct))
            yield return new Model { Id = $"{endpoint}/{model}", Name = model, OwnedBy = endpoint, Type = "model" };
    }

    private async Task<(string Endpoint, string Model)[]> CatalogAsync(string key, CancellationToken ct)
    {
        var cacheKey = (Id, "models", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))));
        if (cache.TryGetValue(cacheKey, out (string, string)[]? entry) && entry is not null) return entry;
        using var client = clients.CreateClient(Id);
        var models = new List<(string, string)>();
        foreach (var endpoint in Endpoints)
        {
            var body = await NativeHttp.GetAsync<JsonElement>(client, Path(endpoint, "models"), h => h.Authorization = new("Basic", key), ct);
            if (Property(body, "status_code").ValueKind != JsonValueKind.Undefined) EnsureSuccess(body, "catalog");
            var tasks = Property(body, "tasks");
            if (tasks.ValueKind != JsonValueKind.Array) throw new JsonException("DataForSEO model catalog is missing tasks.");
            foreach (var task in Array(tasks))
            {
                if (Property(task, "status_code").ValueKind != JsonValueKind.Undefined) EnsureSuccess(task, "catalog task");
                foreach (var item in Array(Property(task, "result")))
                    if (String(item, "model_name") is { } name && !string.IsNullOrWhiteSpace(name)) models.Add((endpoint, name));
            }
        }
        return cache.Set(cacheKey, models.Distinct().ToArray(), TimeSpan.FromMinutes(30));
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = BuildPayload(request);
        var key = RequiredKey(credentials, Id);
        var (endpoint, model) = await ResolveModelAsync(request.Model, key, ct);
        payload["model_name"] = model;
        using var client = clients.CreateClient(Id);
        var body = await JsonAsync<JsonElement>(client, HttpMethod.Post, Path(endpoint, "live"), JsonContent.Create(new[] { payload }, options: Json),
            "Basic", key, headers, ct);
        EnsureSuccess(body, "response");
        var task = Single(body, "tasks");
        EnsureSuccess(task, "task");
        var result = Single(task, "result");
        var items = Property(result, "items");
        if (items.ValueKind != JsonValueKind.Array) throw new JsonException("DataForSEO live result is missing items.");
        return MapResponse(endpoint, model, body, task, result, items);
    }

    private async Task<(string Endpoint, string Model)> ResolveModelAsync(string? value, string key, CancellationToken ct)
    {
        var model = value?.Trim();
        if (string.IsNullOrWhiteSpace(model)) throw new ProviderRequestException("A DataForSEO model is required.");
        var slash = model.IndexOf('/');
        if (slash > 0 && Endpoints.FirstOrDefault(name => name.Equals(model[..slash], StringComparison.OrdinalIgnoreCase)) is { } endpoint)
        {
            var name = model[(slash + 1)..].Trim();
            if (name.Length == 0) throw new ProviderRequestException("A DataForSEO model name is required.");
            return (endpoint, name);
        }
        foreach (var match in await CatalogAsync(key, ct))
            if (match.Model.Equals(model, StringComparison.OrdinalIgnoreCase)) return match;
        throw new ProviderRequestException("Unknown DataForSEO model. Use an endpoint-qualified model ID to select a platform.");
    }

    private static Dictionary<string, object?> BuildPayload(ResponseRequest request)
    {
        if (request.Tools is { Count: > 0 } || request.ToolChoice is not null)
            throw new ProviderRequestException("DataForSEO live responses do not support client tools.", 422);
        if (request.Text is not null)
        {
            var text = JsonSerializer.SerializeToElement(request.Text, Json);
            var format = Property(text, "format");
            if (format.ValueKind != JsonValueKind.Undefined && String(format, "type") != "text")
                throw new ProviderRequestException("DataForSEO live responses do not support structured output.", 422);
        }
        if (request.PreviousResponseId is not null || request.Conversation is not null || request.Store == true || request.Background == true)
            throw new ProviderRequestException("DataForSEO requires complete conversation history and does not store or queue responses.", 422);

        var payload = NativeMediaOptions.Read(Id, request.AdditionalProperties, Controls).ToDictionary(p => p.Key, p => (object?)p.Value);
        var instructions = new List<string>();
        if (!string.IsNullOrWhiteSpace(request.Instructions)) instructions.Add(request.Instructions);
        var messages = new List<(string Role, string Text)>();
        if (request.Input?.Text is { } plain) messages.Add(("user", plain));
        foreach (var item in request.Input?.Items ?? [])
        {
            if (item is not ResponseInputMessage message || message.Content.Parts?.Any(p => p is not (InputTextPart or OutputTextPart)) == true)
                throw new ProviderRequestException("DataForSEO supports text messages only.", 422);
            var text = message.Content.Text ?? string.Join('\n', (message.Content.Parts ?? []).Select(p => p switch
            { InputTextPart input => input.Text, OutputTextPart output => output.Text, _ => "" }));
            switch (message.Role)
            {
                case ResponseRole.System or ResponseRole.Developer when messages.Count == 0: instructions.Add(text); break;
                case ResponseRole.User: messages.Add(("user", text)); break;
                case ResponseRole.Assistant: messages.Add(("ai", text)); break;
                default: throw new ProviderRequestException("DataForSEO system messages must precede the conversation.", 422);
            }
        }
        if (messages.Count == 0)
        {
            if (!payload.TryGetValue("user_prompt", out var supplied) || supplied is not JsonElement { ValueKind: JsonValueKind.String } prompt
                || string.IsNullOrWhiteSpace(prompt.GetString())) throw new ProviderRequestException("DataForSEO requires a final user message or native user_prompt.");
        }
        else if (messages[^1].Role != "user" || string.IsNullOrWhiteSpace(messages[^1].Text))
            throw new ProviderRequestException("DataForSEO requires a nonempty final user message.");
        if (messages.Count > 11 || messages.Any(m => m.Text.Length > 500) || string.Join('\n', instructions).Length > 500)
            throw new ProviderRequestException("DataForSEO permits ten history messages and 500 characters per message.");
        if (messages.Count > 0) payload.TryAdd("user_prompt", messages[^1].Text);
        if (messages.Count > 1) payload.TryAdd("message_chain", messages.Take(messages.Count - 1).Select(m => new { role = m.Role, message = m.Text }).ToArray());
        if (instructions.Count > 0) payload.TryAdd("system_message", string.Join('\n', instructions));
        if (request.MaxOutputTokens is { } length) payload.TryAdd("max_output_tokens", length);
        if (request.Temperature is { } temperature) payload.TryAdd("temperature", temperature);
        if (request.TopP is { } topP) payload.TryAdd("top_p", topP);
        return payload;
    }

    private static string Path(string endpoint, string action) => $"v3/ai_optimization/{endpoint}/llm_responses/{action}";

    private static void EnsureSuccess(JsonElement value, string context)
    {
        var code = Int(value, "status_code") ?? throw new JsonException($"DataForSEO {context} has no status code.");
        if (code != 20000) throw new IOException($"DataForSEO {context} failed with status code {code}.");
    }

    private static JsonElement Single(JsonElement value, string name)
        => Property(value, name) is { ValueKind: JsonValueKind.Array } array && array.GetArrayLength() == 1
            ? array[0] : throw new JsonException($"DataForSEO expected exactly one entry in {name}.");

    private static int? Int(JsonElement item, string name)
        => Property(item, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : null;
}
