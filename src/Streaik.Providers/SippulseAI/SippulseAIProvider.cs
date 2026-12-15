using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.SippulseAI;

public static class SippulseAIRegistration
{
    public static IServiceCollection AddSippulseAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SippulseAIProvider.Id, "https://api.sippulse.ai/");
        return services.AddProvider<SippulseAIProvider>(SippulseAIProvider.Id);
    }
}

internal sealed class SippulseAIProvider(IHttpClientFactory clients, IProviderCredentials credentials) : IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "sippulseai";
    internal const string SessionTool = "sippulseai_session";
    internal const string ReceiptPrefix = "sippulseai-session-";
    private static readonly HashSet<string> ThreadControls = new(StringComparer.OrdinalIgnoreCase) { "model", "stream", "thread", "raw", "events", "close", "close_thread" };
    private static readonly HashSet<string> RunControls = new(StringComparer.OrdinalIgnoreCase) { "model", "stream", "agent_id", "thread_id", "role", "content", "name", "tool_call_id" };

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (agent, existing, close, create, run) = Plan(request);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var (thread, created) = await OpenThreadAsync(client, key, existing, create, ct);
        var (raw, runResponse) = await NativeHttp.PostJsonAsync(client, Path(thread, "run"), run, Auth(key), headers, Json, ct);
        JsonElement? closed = null;
        if (close) closed = await CloseThreadAsync(client, key, thread, headers, ct);
        var safe = Safe(raw, key);
        var choices = Property(safe, "choices");
        var content = choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0
            ? Property(Property(choices[0], "message"), "content") : default;
        var text = content.ValueKind switch
        {
            JsonValueKind.String => content.GetString()!,
            JsonValueKind.Array => string.Concat(content.EnumerateArray().Select(part => String(part, "text"))),
            _ => throw new JsonException("SippulseAI run did not return message content.")
        };
        var output = new AgentResponses(agent, Id, String(safe, "id"), ProviderModelJson.ReadCreated(safe));
        output.Add(Receipt(agent, thread, safe));
        output.Add(output.Message(text));
        var responseHeaders = NativeHttp.SafeResponseMetadataHeaders(runResponse)
            .Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value!);
        return output.Complete(Metadata(agent, thread, created, safe, null, closed, responseHeaders), Usage(safe));
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var (agent, existing, close, create, run) = Plan(request);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var (thread, created) = await OpenThreadAsync(client, key, existing, create, ct);
        using var message = new HttpRequestMessage(HttpMethod.Post, Path(thread, "stream")) { Content = JsonContent.Create(run, options: Json) };
        Auth(key)(message.Headers);
        message.Headers.Accept.ParseAdd("text/event-stream");
        using var response = await NativeHttp.SendAsync(client, message, ct);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);

        var output = new AgentResponses(agent, Id);
        var events = new List<JsonElement>();
        var text = new StringBuilder();
        var index = -1;
        string? completeText = null;
        JsonElement? final = null;
        ResponseUsage? usage = null;
        var completed = false;
        yield return output.Created();
        await foreach (var frame in SseParser.Create(stream).EnumerateAsync(ct))
        {
            if (string.IsNullOrWhiteSpace(frame.Data)) continue;
            if (frame.Data == "[DONE]") break;
            using var doc = JsonDocument.Parse(frame.Data);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid SippulseAI event.");
            var raw = Safe(doc.RootElement, key);
            events.Add(raw);
            yield return output.InProgress(new { agent_id = agent, thread_id = thread, @event = raw });
            switch (String(raw, "event") ?? frame.EventType)
            {
                case "message_chunk" when String(raw, "content") is { Length: > 0 } delta:
                    if (index < 0)
                    {
                        index = output.NextIndex;
                        foreach (var part in output.StartText()) yield return part;
                    }
                    text.Append(delta);
                    yield return output.TextDelta(index, delta);
                    break;
                case "message_complete":
                    completed = true;
                    completeText = String(raw, "content");
                    final = raw;
                    usage = Usage(raw) ?? usage;
                    break;
                case "message_report":
                    usage = Usage(raw) ?? usage;
                    final = raw;
                    break;
                case "abort" or "error":
                    yield return output.Failed(Metadata(agent, thread, created, raw, events, null,
                        NativeHttp.SafeResponseMetadataHeaders(response)), String(raw, "reason") ?? "SippulseAI turn failed.", usage);
                    yield break;
            }
        }

        if (!completed)
        {
            yield return output.Failed(Metadata(agent, thread, created, final, events, null,
                NativeHttp.SafeResponseMetadataHeaders(response)), "SippulseAI stream ended before message_complete.", usage);
            yield break;
        }
        if (index < 0 && completeText is { Length: > 0 })
            foreach (var part in output.Text(completeText)) yield return part;
        else if (index >= 0)
        {
            var emitted = text.ToString();
            if (completeText is not null && completeText.StartsWith(emitted, StringComparison.Ordinal) && completeText.Length > emitted.Length)
                yield return output.TextDelta(index, completeText[emitted.Length..]);
            foreach (var part in output.EndText(index, completeText ?? emitted)) yield return part;
        }
        JsonElement? closed = null;
        if (close) closed = await CloseThreadAsync(client, key, thread, headers, ct);
        foreach (var part in output.Tool(Receipt(agent, thread, final!.Value))) yield return part;
        yield return output.Finished(Metadata(agent, thread, created, final, events, closed,
            NativeHttp.SafeResponseMetadataHeaders(response)), usage);
    }

    private static (string Agent, string? Thread, bool Close, Dictionary<string, JsonElement> Create, Dictionary<string, JsonElement> Run) Plan(ResponseRequest request)
    {
        if (request.Model is not { Length: > 0 and <= 512 } agent || !agent.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new ProviderRequestException("Use a SippulseAI agent ID as the model.");
        if (request.PreviousResponseId is not null)
            throw new ProviderRequestException("Continue a SippulseAI turn using thread_id or the session receipt.", 422);
        var text = AgentResponses.LatestText(request);
        if (string.IsNullOrWhiteSpace(text)) throw new ProviderRequestException("SippulseAI requires a non-empty user message.");

        var create = AgentWireMetadata.ScopedOptions(request, Id, ThreadControls);
        if (Take("agent_id") is { ValueKind: not JsonValueKind.Undefined } configuredAgent && ReadString(configuredAgent) != agent)
            throw new ProviderRequestException("SippulseAI agent_id must match the selected model.");
        var thread = Take("thread_id") is { ValueKind: not JsonValueKind.Undefined } configuredThread
            ? ReadString(configuredThread) is { } value && ValidThread(value) ? value : throw new ProviderRequestException("Invalid SippulseAI thread_id.")
            : null;
        if (thread is null)
        {
            var receipt = AgentWireMetadata.Receipt(request, Id, SessionTool, ReceiptPrefix, "thread_id");
            if (receipt.ValueKind == JsonValueKind.Undefined)
                receipt = AgentWireMetadata.Receipt(request, Id, SessionTool, ReceiptPrefix, "threadId");
            if ((String(receipt, "thread_id") ?? String(receipt, "threadId")) is { } replay)
            {
                if ((String(receipt, "agent_id") ?? String(receipt, "agentId")) != agent || !ValidThread(replay))
                    throw new ProviderRequestException("The SippulseAI session does not match the selected agent.", 422);
                thread = replay;
            }
        }
        var close = TakeBoolean("close_thread") ?? TakeBoolean("close") ?? false;

        var runOptions = Take("run");
        if (runOptions.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object))
            throw new ProviderRequestException("SippulseAI run options must be an object.");
        var run = NativeMediaOptions.ReadFlat(Id, runOptions.ValueKind == JsonValueKind.Object
            ? runOptions.EnumerateObject().ToDictionary(p => p.Name, p => p.Value) : null, RunControls);
        NativeMediaOptions.Set(create, "agent_id", agent);
        if (!create.Keys.Contains("additional_instructions", StringComparer.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(request.Instructions))
            NativeMediaOptions.Set(create, "additional_instructions", request.Instructions);
        NativeMediaOptions.Set(run, "role", "user");
        NativeMediaOptions.Set(run, "content", text);
        return (agent, thread, close, create, run);

        JsonElement Take(string name)
        {
            var field = create.Keys.FirstOrDefault(key => key.Equals(name, StringComparison.OrdinalIgnoreCase));
            return field is not null && create.Remove(field, out var value) ? value : default;
        }

        bool? TakeBoolean(string name)
        {
            var value = Take(name);
            return value.ValueKind switch
            {
                JsonValueKind.Undefined or JsonValueKind.Null => null,
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw new ProviderRequestException($"SippulseAI {name} must be a boolean.")
            };
        }
    }

    private static async Task<(string Thread, JsonElement? Created)> OpenThreadAsync(HttpClient client, string key, string? existing,
        Dictionary<string, JsonElement> create, CancellationToken ct)
    {
        if (existing is not null) return (existing, null);
        var (raw, _) = await NativeHttp.PostJsonAsync(client, "threads", create, Auth(key), new Dictionary<string, string>(), Json, ct);
        if (String(raw, "id") is not { } id || !ValidThread(id)) throw new JsonException("SippulseAI did not return a valid thread ID.");
        return (id, Safe(raw, key));
    }

    private static async Task<JsonElement> CloseThreadAsync(HttpClient client, string key, string thread,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (raw, _) = await NativeHttp.PostJsonAsync(client, Path(thread, "close"), new Dictionary<string, JsonElement>(),
            Auth(key), headers, Json, ct);
        return Safe(raw, key);
    }

    private static Action<System.Net.Http.Headers.HttpRequestHeaders> Auth(string key) => headers => headers.Add("api-key", key);
    private static bool ValidThread(string value) => value.Length is > 0 and <= 512 && !string.IsNullOrWhiteSpace(value)
        && value is not ("." or "..") && !value.Any(c => char.IsControl(c) || c is '/' or '\\');
    private static string Path(string thread, string action) => $"threads/{Uri.EscapeDataString(thread)}/{action}";
    private static string? ReadString(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static JsonElement Safe(JsonElement value, string key) => NativeMediaOptions.SafeResult(AgentWireMetadata.Safe(value), key);
    private static object Metadata(string agent, string thread, JsonElement? created, JsonElement? raw, List<JsonElement>? events = null,
        JsonElement? closed = null, IReadOnlyDictionary<string, string>? headers = null)
        => new
        {
            agent_id = agent, thread_id = thread, thread = created, raw, events, closed,
            headers
        };

    private static ResponseMcpCallItem Receipt(string agent, string thread, JsonElement raw) => AgentWireMetadata.Activity(Id,
        ReceiptPrefix + Guid.NewGuid().ToString("N"), SessionTool,
        JsonSerializer.SerializeToElement(new { agent_id = agent, thread_id = thread, raw }, Json), new { agent_id = agent, thread_id = thread });

    private static ResponseUsage? Usage(JsonElement data)
    {
        var usage = Property(data, "usage");
        if (usage.ValueKind != JsonValueKind.Object) return null;
        var input = Count("prompt_tokens", "input_tokens", "inputTokens");
        var output = Count("completion_tokens", "output_tokens", "outputTokens");
        return new() { InputTokens = input, OutputTokens = output,
            TotalTokens = Count("total_tokens", "totalTokens") ?? (input is { } i && output is { } o && i <= int.MaxValue - o ? i + o : null) };

        int? Count(params string[] names)
        {
            foreach (var name in names)
                if (Property(usage, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var count) && count >= 0) return count;
            return null;
        }
    }
}
