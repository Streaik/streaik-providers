using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.GooseAI;

public static class GooseAIRegistration
{
    public static IServiceCollection AddGooseAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, GooseAIProvider.Id, "https://api.goose.ai/v1/");
        return services.AddProvider<GooseAIProvider>(GooseAIProvider.Id);
    }
}

internal sealed class GooseAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IChatCompletionsProvider, INativeChatOptionsProvider, IModelListingProvider
{
    internal const string Id = "gooseai";
    public bool UsesScopedChatOptions => true;

    private static readonly HashSet<string> SamplingFields = new(StringComparer.Ordinal)
    {
        "temperature", "top_p", "max_tokens", "n", "min_tokens", "stop", "logit_bias", "top_k", "tfs", "top_a",
        "typical_p", "logprobs", "echo", "presence_penalty", "frequency_penalty", "repetition_penalty",
        "repetition_penalty_slope", "repetition_penalty_range"
    };
    private static readonly HashSet<string> NonNativeFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "messages", "prompt", "stream", "store", "tools", "tool_choice", "response_format" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "engines", NativeHttp.Bearer(key), ct);
        foreach (var row in Array(Property(catalog, "data")))
            if (String(row, "id") is { Length: > 0 } id && Property(row, "ready").ValueKind != JsonValueKind.False)
                yield return new() { Id = id, Name = String(row, "name") ?? id, Description = String(row, "description"),
                    OwnedBy = String(row, "owner") ?? Id, Type = "language", Created = ProviderModelJson.ReadCreated(row) };
    }

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        var key = RequiredKey(credentials, Id);
        using var message = NativeHttp.Post(PathFor(request.Model), Payload(request, false), NativeHttp.Bearer(key), headers, Json, "application/json");
        using var response = await NativeHttp.SendAsync(client, message, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var body = Map(NativeMediaOptions.SafeResult(raw, key), request.Model, false, new());
        return body.Deserialize<ChatCompletion>(Json) ?? throw new JsonException("Missing GooseAI completion.");
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        var key = RequiredKey(credentials, Id);
        using var message = NativeHttp.Post(PathFor(request.Model), Payload(request, true), NativeHttp.Bearer(key), headers, Json, "text/event-stream");
        using var response = await NativeHttp.SendAsync(client, message, ct);
        var state = new CompletionState();
        await foreach (var (eventName, data) in NativeHttp.ReadNamedSseAsync(response, ct))
        {
            if (eventName == "error") throw new IOException("GooseAI reported a stream error.");
            if (data.Trim() == "[DONE]") break;
            using var frame = JsonDocument.Parse(data);
            var body = Map(NativeMediaOptions.SafeResult(frame.RootElement, key), request.Model, true, state);
            yield return body.Deserialize<ChatCompletionUpdate>(Json) ?? throw new JsonException("Invalid GooseAI stream update.");
        }
        if (state.Started.Count == 0 || !state.Started.SetEquals(state.Finished))
            throw new IOException("GooseAI ended the stream before all completions finished.");
    }

    private static string PathFor(string model)
        => string.IsNullOrWhiteSpace(model) || model is "." or ".."
            ? throw new ProviderRequestException("A valid GooseAI engine is required.")
            : $"engines/{Uri.EscapeDataString(model)}/completions";

    private static Dictionary<string, object?> Payload(ChatCompletionOptions request, bool stream)
    {
        if (request.Tools.Any() || request.ToolChoice is not null || request.Functions?.Any() == true || request.FunctionCall is not null ||
            request.ResponseFormat is not null || request.Audio is not null || request.Modalities?.Any(mode => mode != "text") == true)
            throw new ProviderRequestException("GooseAI supports text completions, not tools or structured output.", 422);

        string? prompt = null;
        foreach (var message in request.Messages)
        {
            var content = message.Content;
            if (message.Role is "tool" or "function" || message.ToolCalls?.Any() == true || message.FunctionCall is not null ||
                content.Parts?.Any(part => part is not ChatMessageTextPart) == true)
                throw new ProviderRequestException("GooseAI accepts text-only input without tool history.", 422);
            if (message.Role != "user") continue;
            var text = content.Text ?? string.Join('\n', (content.Parts ?? []).OfType<ChatMessageTextPart>().Select(p => p.Text));
            if (!string.IsNullOrWhiteSpace(text)) prompt = text;
        }
        if (prompt is null) throw new ProviderRequestException("GooseAI requires a nonempty user prompt.", 422);

        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, NonNativeFields, legacyMetadata: true);
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, value) in options)
            if (SamplingFields.Contains(name)) payload[name] = value;
        Set("temperature", request.Temperature);
        Set("top_p", request.TopP);
        Set("max_tokens", request.MaxCompletionTokens ?? request.MaxTokens);
        Set("n", request.NumberOfChoices);
        Set("stop", request.Stop);
        Set("frequency_penalty", request.FrequencyPenalty);
        Set("presence_penalty", request.PresencePenalty);
        Set("logit_bias", request.LogitBias);
        if (request.Logprobs is true) payload.TryAdd("logprobs", request.TopLogprobs ?? 1);
        if (request.Logprobs is false) payload.Remove("logprobs");
        payload["prompt"] = prompt;
        payload["stream"] = stream;
        return payload;

        void Set(string name, object? value)
        {
            if (value is not null) payload[name] = value;
        }
    }

    private static JsonElement Map(JsonElement raw, string model, bool streaming, CompletionState state)
    {
        if (raw.ValueKind != JsonValueKind.Object || Property(raw, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw new IOException("GooseAI reported a completion error.");
        var rows = Property(raw, "choices");
        var usage = Property(raw, "usage");
        if (rows.ValueKind != JsonValueKind.Array && usage.ValueKind != JsonValueKind.Object || !streaming && !Array(rows).Any())
            throw new JsonException("GooseAI returned no completion choices.");

        var choices = new List<Dictionary<string, object?>>();
        foreach (var row in Array(rows))
        {
            if (row.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid GooseAI choice.");
            var choice = Fields(row);
            var index = Property(row, "index") is { ValueKind: JsonValueKind.Number } i && i.TryGetInt32(out var n) && n >= 0 ? n : choices.Count;
            var role = state.Started.Add(index) || !streaming ? "assistant" : null;
            var reason = String(row, "finish_reason");
            if (!string.IsNullOrEmpty(reason)) state.Finished.Add(index);
            choice["index"] = index;
            choice.Remove("text");
            choice[streaming ? "delta" : "message"] = new { role, content = String(row, "text") };
            if (!streaming && string.IsNullOrEmpty(reason)) choice["finish_reason"] = "stop";
            choices.Add(choice);
        }

        var mapped = Fields(raw);
        state.Id ??= String(raw, "id") ?? $"chatcmpl-{Guid.NewGuid():N}";
        if (Property(raw, "created") is { ValueKind: JsonValueKind.Number } date && date.TryGetInt64(out var created)) state.Created = created;
        mapped["id"] = state.Id;
        mapped["created"] = state.Created;
        mapped["object"] = streaming ? "chat.completion.chunk" : "chat.completion";
        mapped["model"] = String(raw, "model") ?? model;
        mapped["choices"] = choices;
        if (usage.ValueKind == JsonValueKind.Object && Property(usage, "total_tokens").ValueKind == JsonValueKind.Undefined)
        {
            var counts = Fields(usage);
            counts["total_tokens"] = Tokens(usage, "prompt_tokens") + Tokens(usage, "completion_tokens");
            mapped["usage"] = counts;
        }
        return JsonSerializer.SerializeToElement(mapped, Json);
    }

    private static Dictionary<string, object?> Fields(JsonElement element)
        => element.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value, StringComparer.Ordinal);

    private static long Tokens(JsonElement usage, string name)
        => Property(usage, name) is { ValueKind: JsonValueKind.Number } count && count.TryGetInt32(out var value) ? value : 0;

    private sealed class CompletionState
    {
        public string? Id { get; set; }
        public long Created { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        public HashSet<int> Started { get; } = [];
        public HashSet<int> Finished { get; } = [];
    }
}
