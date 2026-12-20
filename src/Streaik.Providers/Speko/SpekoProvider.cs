using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Speko;

public static class SpekoRegistration
{
    public static IServiceCollection AddSpeko(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SpekoProvider.Id, "https://api.speko.dev/v1/");
        PublicMediaDelivery.AddClient(services, SpekoProvider.Assets);
        return services.AddProvider<SpekoProvider>(SpekoProvider.Id);
    }
}

internal sealed partial class SpekoProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IChatCompletionsProvider, INativeChatOptionsProvider, IModelListingProvider
{
    internal const string Id = "speko";
    bool INativeChatOptionsProvider.UsesScopedChatOptions => true; // Keep native tool declarations separate from translated client tools.
    internal const string Assets = "speko-assets";
    private const string Completion = "complete";
    private const string Speech = "synthesize";
    private const string Transcription = "transcribe";
    private static readonly HashSet<string> ChatReserved = new(StringComparer.OrdinalIgnoreCase) { "model", "messages", "input", "stream" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        yield return Describe(Completion, "Speko Complete", "language");
        yield return Describe(Transcription, "Speko Transcribe", "transcription");
        yield return Describe(Speech, "Speko Synthesize", "speech");
        using var client = clients.CreateClient(Id);
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "tts/models", Auth(), ct);
        if (Property(catalog, "data") is not { ValueKind: JsonValueKind.Array } models) throw new JsonException("Missing Speko TTS catalog.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in models.EnumerateArray())
            if (Property(row, "routable").ValueKind == JsonValueKind.True && String(row, "id") is { Length: > 0 } id && seen.Add(id))
                yield return Describe(id, String(row, "model") ?? id, "speech", String(row, "provider"));

        // The voice catalog supplies one exact vendor/model/voice pairing per record.
        var cursor = "";
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        do
        {
            var path = "tts/voices?limit=100" + (cursor.Length == 0 ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
            var voices = await NativeHttp.GetAsync<JsonElement>(client, path, Auth(), ct);
            foreach (var row in Array(Property(voices, "data")))
            {
                var target = Property(row, "use_with");
                if (String(target, "voice") is not { Length: > 0 } voice || String(target, "model") is not { Length: > 0 } model
                    || String(target, "provider") is not { Length: > 0 } vendor) continue;
                var qualified = String(row, "model_id");
                qualified = qualified is not null && seen.Contains(qualified) ? qualified : model.Contains(':') ? model : $"{vendor}:{model}";
                if (!seen.Contains(qualified)) continue;
                var entry = Describe($"{qualified}/{Uri.EscapeDataString(voice)}", String(row, "name") ?? voice, "speech", vendor);
                entry.Tags = ["voice"];
                if (seen.Add(entry.Id)) yield return entry;
            }
            cursor = String(voices, "next_cursor") ?? "";
            if (cursor.Length != 0 && (!cursors.Add(cursor) || cursors.Count >= 100)) throw new JsonException("Speko voice discovery did not terminate.");
        } while (cursor.Length != 0);
    }

    private static Model Describe(string id, string name, string type, string? vendor = null) => new()
    {
        Id = id, Name = name, Type = type, OwnedBy = vendor ?? Id
    };

    private Action<System.Net.Http.Headers.HttpRequestHeaders> Auth() => NativeHttp.Bearer(RequiredKey(credentials, Id));

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var id = $"chatcmpl-{Guid.NewGuid():N}";
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var routing = new List<JsonElement>();
        var serverTools = new List<JsonElement>();
        var inline = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        await foreach (var (eventName, frame) in CompleteAsync(request, headers, ct))
        {
            if (eventName == "meta") routing.Add(frame);
            else if (eventName == "server_tool_call") serverTools.Add(frame);
            else if (eventName == "tool_call" && String(frame, "id") is { Length: > 0 } toolId) inline[toolId] = frame;
            else if (eventName == "done")
            {
                var calls = InlineCalls(frame, inline).Select(call => ToolCall(call, null)).ToArray();
                return ConvertWire<ChatCompletion>(new
                {
                    id, created, model = request.Model, choices = new[] { new { index = 0, message = new { role = "assistant", content = String(frame, "text"), tool_calls = calls.Length == 0 ? null : calls },
                        finish_reason = calls.Length == 0 ? "stop" : "tool_calls" } }, usage = Usage(frame), metadata = NativeMetadata(frame, routing, serverTools)
                });
            }
        }
        throw new IOException("Speko completion did not finish.");
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var id = $"chatcmpl-{Guid.NewGuid():N}";
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var routing = new List<JsonElement>();
        var serverTools = new List<JsonElement>();
        var inline = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var started = false;
        var receivedText = false;
        await foreach (var (eventName, frame) in CompleteAsync(request, headers, ct))
        {
            if (!started)
            {
                started = true;
                yield return Chunk(new { role = "assistant" });
            }
            switch (eventName)
            {
                case "meta": routing.Add(frame); break;
                case "server_tool_call": serverTools.Add(frame); break; // Status only: never emit as a caller-executed function.
                case "delta" when String(frame, "text") is { Length: > 0 } text:
                    receivedText = true;
                    yield return Chunk(new { content = text });
                    break;
                case "tool_call" when String(frame, "id") is { Length: > 0 } callId:
                    inline[callId] = frame;
                    break;
                case "done":
                    if (!receivedText && String(frame, "text") is { Length: > 0 } finalText) yield return Chunk(new { content = finalText });
                    // The terminal list is authoritative, so never dispatch intermediate server tool hops to callers.
                    var calls = InlineCalls(frame, inline).Select((call, index) => ToolCall(call, index)).ToArray();
                    if (calls.Length != 0) yield return Chunk(new { tool_calls = calls });
                    yield return Chunk(new { }, calls.Length == 0 ? "stop" : "tool_calls");
                    yield return new ChatCompletionUpdate
                    {
                        Id = id, Model = request.Model, Created = created, Usage = Usage(frame),
                        AdditionalProperties = new() { ["metadata"] = JsonSerializer.SerializeToElement(NativeMetadata(frame, routing, serverTools), Json) }
                    };
                    yield break;
            }
        }

        ChatCompletionUpdate Chunk(object delta, string? finish = null) => ConvertWire<ChatCompletionUpdate>(new
        {
            id, created, model = request.Model, choices = new[] { new { index = 0, delta, finish_reason = finish } }
        });
    }

    private async IAsyncEnumerable<(string Event, JsonElement Frame)> CompleteAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (request.Model != Completion) throw new ProviderRequestException("Unknown Speko completion model.", 404);
        if (request.ResponseFormat is not null || request.NumberOfChoices is > 1)
            throw new ProviderRequestException("Speko Complete does not support structured output or multiple choices.", 422);
        var native = NativeMediaOptions.Read(Id, request.AdditionalProperties, ChatReserved, legacyMetadata: true);
        var wire = JsonSerializer.SerializeToElement(request, Json);
        var body = new Dictionary<string, JsonElement>();
        foreach (var field in new[] { "intent", "temperature", "maxTokens", "systemPrompt", "constraints", "reasoningEffort", "tools", "toolChoice", "parallelToolCalls", "maxToolHops" })
            if (native.TryGetValue(field, out var value)) body.Add(field, value);
        body["intent"] = RequireIntent(body.GetValueOrDefault("intent"));
        NativeMediaOptions.Set(body, "messages", Array(Property(wire, "messages")).Select(ChatMessage).ToArray());
        if (request.Temperature is { } temperature) NativeMediaOptions.Set(body, "temperature", temperature);
        if ((request.MaxCompletionTokens ?? request.MaxTokens) is { } max) NativeMediaOptions.Set(body, "maxTokens", max);
        if (Property(wire, "reasoning_effort") is { ValueKind: JsonValueKind.String } effort) body["reasoningEffort"] = effort;
        if (Property(wire, "parallel_tool_calls") is { ValueKind: JsonValueKind.True or JsonValueKind.False } parallel) body["parallelToolCalls"] = parallel;
        if (Property(wire, "tool_choice") is { ValueKind: JsonValueKind.Object or JsonValueKind.String } choice) body["toolChoice"] = choice;
        var tools = Array(Property(wire, "tools")).Select(tool =>
        {
            if (String(tool, "type") != "function" || Property(tool, "function") is not { ValueKind: JsonValueKind.Object } function)
                throw new ProviderRequestException("Speko Complete accepts function tools and Speko-native tools.", 422);
            return ConvertWire<JsonElement>(new { name = String(function, "name"), description = String(function, "description") ?? "",
                parameters = Property(function, "parameters") is { ValueKind: JsonValueKind.Object } parameters ? parameters : ConvertWire<JsonElement>(new { type = "object" }) });
        }).Concat(Array(body.GetValueOrDefault("tools"))).ToArray();
        if (tools.Length > 0) NativeMediaOptions.Set(body, "tools", tools);

        using var client = clients.CreateClient(Id);
        using var message = NativeHttp.Post("complete", body, Auth(), headers, Json, "text/event-stream");
        using var response = await NativeHttp.SendAsync(client, message, ct, ErrorText);
        await foreach (var part in EventsAsync(response, ct)) yield return part;
    }

    private static object ChatMessage(JsonElement message)
    {
        var role = String(message, "role");
        if (role == "developer") role = "system";
        if (role is not ("system" or "user" or "assistant" or "tool")) throw new ProviderRequestException("Unsupported Speko message role.", 422);
        var input = Property(message, "content");
        var content = input.ValueKind == JsonValueKind.Array ? string.Concat(input.EnumerateArray().Select(part => String(part, "type") == "text"
            ? String(part, "text") : throw new ProviderRequestException("Speko Complete accepts text messages only.", 422))) : String(message, "content") ?? "";
        var body = new Dictionary<string, object?> { ["role"] = role, ["content"] = content };
        if (role == "tool") body["toolCallId"] = String(message, "tool_call_id") ?? throw new ProviderRequestException("Speko tool messages require a tool call ID.");
        if (Property(message, "isError") is { ValueKind: JsonValueKind.True or JsonValueKind.False } error) body["isError"] = error;
        if (Property(message, "tool_calls") is { ValueKind: JsonValueKind.Array } calls)
            body["toolCalls"] = calls.EnumerateArray().Select(call => String(call, "type") == "function" ? new
            {
                id = String(call, "id"), name = String(Property(call, "function"), "name"), args = String(Property(call, "function"), "arguments")
            } : throw new ProviderRequestException("Speko Complete accepts function tool calls only.", 422)).ToArray();
        return body;
    }

    private static async IAsyncEnumerable<(string Event, JsonElement Frame)> EventsAsync(HttpResponseMessage response, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var (name, data) in NativeHttp.ReadNamedSseAsync(response, ct))
        {
            if (data == "[DONE]") break;
            var frame = JsonSerializer.Deserialize<JsonElement>(data, Json);
            var eventName = name is null or "message" ? String(frame, "type") : name;
            if (eventName is null) throw new JsonException("Speko event did not specify its type.");
            if (eventName == "error") throw new ProviderRequestException(ErrorText(frame) ?? "Speko inference failed.", 502);
            yield return (eventName, frame);
            if (eventName == "done") yield break;
        }
        throw new IOException("Speko did not emit a terminal event.");
    }

    private static JsonElement RequireIntent(JsonElement intent, string? language = null)
    {
        if (intent.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object))
            throw new ProviderRequestException("Speko intent must be an object.", 422);
        var configured = Property(intent, "language");
        if (configured.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(configured.GetString())) return intent;
        if (configured.ValueKind != JsonValueKind.Undefined || string.IsNullOrWhiteSpace(language))
            throw new ProviderRequestException("Speko requires an explicit intent.language.", 422);

        // The compatibility audio routes also accept an explicit language field.
        var fields = intent.ValueKind == JsonValueKind.Object ? intent.EnumerateObject().ToDictionary(field => field.Name, field => field.Value) : new();
        NativeMediaOptions.Set(fields, "language", language);
        return ConvertWire<JsonElement>(fields);
    }
    private static string? ErrorText(JsonElement value) => String(value, "error") ?? String(value, "message") ?? String(value, "code");
    private static T ConvertWire<T>(object source) => JsonSerializer.SerializeToElement(source, Json).Deserialize<T>(Json)
        ?? throw new JsonException("Unable to map Speko result.");

    private static object ToolCall(JsonElement frame, int? index)
    {
        var function = new { name = String(frame, "name"), arguments = String(frame, "args") };
        var id = String(frame, "id") ?? throw new JsonException("Missing Speko tool ID.");
        return index is { } value ? new { index = value, id, type = "function", function } : new { id, type = "function", function };
    }

    private static IEnumerable<JsonElement> InlineCalls(JsonElement terminal, Dictionary<string, JsonElement> inline)
        => Property(terminal, "toolCalls") is { ValueKind: JsonValueKind.Array } calls ? Array(calls) : inline.Values;

    private static Dictionary<string, JsonElement> NativeMetadata(JsonElement frame, List<JsonElement> routing, List<JsonElement> serverTools)
        => NativeMediaOptions.Metadata(Id, new { result = frame, routing, serverToolCalls = serverTools });

    private static ChatCompletionUsage? Usage(JsonElement frame)
    {
        if (Property(frame, "usage") is not { ValueKind: JsonValueKind.Object } usage) return null;
        var prompt = Property(usage, "promptTokens").GetInt32();
        var completion = Property(usage, "completionTokens").GetInt32();
        return new ChatCompletionUsage { PromptTokens = prompt, CompletionTokens = completion, TotalTokens = prompt + completion };
    }
}
