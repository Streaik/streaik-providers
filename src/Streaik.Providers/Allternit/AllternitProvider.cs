using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class AllternitRegistration
{
    public static IServiceCollection AddAllternit(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AllternitProvider.Id, "https://api.allternit.com/v1/");
        return services.AddProvider<AllternitProvider>(AllternitProvider.Id);
    }
}

internal sealed class AllternitProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "allternit";
    private sealed record Turn(string Agent, string? Conversation, JsonElement? Metadata, Dictionary<string, JsonElement> Payload);

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? after = null;
        do
        {
            var path = "agents?limit=100" + (after is null ? "" : "&after=" + Uri.EscapeDataString(after));
            var page = await NativeHttp.GetAsync<JsonElement>(client, path, NativeHttp.Bearer(key), ct);
            var data = Property(page, "data");
            if (data.ValueKind != JsonValueKind.Array) throw new JsonException("Allternit agent list must contain data.");
            foreach (var item in data.EnumerateArray())
            {
                var agent = Segment(Required(item, "id"));
                if (seen.Add(agent)) yield return new() { Id = agent, Name = String(item, "name") ?? agent,
                    OwnedBy = "Allternit", Type = "language", Tags = ["agent", "stateful", "tools"] };
            }
            var more = Property(page, "has_more");
            if (more.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new JsonException("Missing Allternit pagination state.");
            if (!more.GetBoolean()) yield break;
            var next = data.GetArrayLength() > 0 ? Required(data[data.GetArrayLength() - 1], "id") : null;
            if (next is null || next == after || !cursors.Add(next)) throw new JsonException("Allternit pagination did not advance.");
            after = next;
        } while (true);
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var turn = Prepare(request, false);
        using var client = clients.CreateClient(Id);
        var key = RequiredKey(credentials, Id);
        var conversation = await ResolveAsync(client, turn, key, ct);
        var raw = await PostAsync(client, $"conversations/{conversation}/messages", turn.Payload, key, ct);
        var response = new AgentResponses(turn.Agent, Id);
        response.Add(response.Message(Completed(raw, conversation)));
        return response.Complete(Metadata(conversation, raw, key), Usage(raw));
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var turn = Prepare(request, true);
        using var client = clients.CreateClient(Id);
        var key = RequiredKey(credentials, Id);
        var conversation = await ResolveAsync(client, turn, key, ct);
        using var http = new HttpRequestMessage(HttpMethod.Post, $"conversations/{conversation}/messages") { Content = JsonContent.Create(turn.Payload) };
        http.Headers.Accept.ParseAdd("text/event-stream");
        http.Headers.Authorization = new("Bearer", key);
        using var upstream = await NativeHttp.SendAsync(client, http, ct);
        var response = new AgentResponses(turn.Agent, Id);
        var text = new StringBuilder();
        var tools = new Dictionary<string, (int Index, ResponseMcpCallItem Item)>(StringComparer.Ordinal);
        var events = new List<JsonElement>();
        int? textIndex = null;
        yield return response.Created();
        await foreach (var (type, raw) in ReadEvents(upstream, ct))
        {
            if (type == "error") throw new IOException("Allternit returned a stream error.");
            if (type is "tool.started" or "tool.completed" or "tool.failed")
            {
                var safe = NativeMediaOptions.SafeResult(raw, key);
                events.Add(safe);
                var call = Required(raw, "tool_call_id");
                if (!tools.TryGetValue(call, out var active))
                {
                    active = (response.NextIndex, new ResponseMcpCallItem { Id = call, Name = Required(raw, "name"),
                        ServerLabel = Id, Arguments = safe.TryGetProperty("input", out var input) ? input.GetRawText() : "{}",
                        Status = "in_progress", AdditionalProperties = NativeMediaOptions.Metadata(Id, new { conversation_id = conversation, raw = safe }) });
                    tools.Add(call, active);
                    yield return response.StartTool(active.Item);
                }
                if (type != "tool.started" && active.Item.Status == "in_progress")
                {
                    var failed = type == "tool.failed";
                    active.Item.Status = failed ? "failed" : "completed";
                    if (failed) active.Item.Error = safe.TryGetProperty("error", out var error) ? error : safe;
                    else active.Item.Output = safe.TryGetProperty("output", out var output) ? output : safe;
                    active.Item.AdditionalProperties = NativeMediaOptions.Metadata(Id, new { conversation_id = conversation, raw = safe });
                    yield return response.EndTool(active.Index, active.Item);
                }
                continue;
            }
            if (type is not ("message.delta" or "message.completed")) continue;
            var completed = type == "message.completed";
            var delta = completed ? Completed(raw, conversation) : String(raw, "delta") ?? throw new JsonException("Missing Allternit delta.");
            if (completed)
            {
                if (!delta.StartsWith(text.ToString(), StringComparison.Ordinal)) throw new IOException("Allternit final reply did not match streamed text.");
                delta = delta[text.Length..];
            }
            if (textIndex is null)
            {
                textIndex = response.NextIndex;
                foreach (var part in response.StartText()) yield return part;
            }
            if (delta.Length > 0)
            {
                text.Append(delta);
                yield return response.TextDelta(textIndex.Value, delta);
            }
            if (!completed) continue;
            foreach (var part in response.EndText(textIndex.Value, text.ToString())) yield return part;
            yield return response.Finished(Metadata(conversation, raw, key, events), Usage(raw));
            yield break;
        }
        throw new IOException("Allternit stream ended before message.completed.");
    }

    private static Turn Prepare(ResponseRequest request, bool stream)
    {
        var agent = Segment(request.Model);
        var text = AgentResponses.LatestText(request);
        var payload = AgentResponses.Options(request, Id);
        var conversation = payload.Remove("conversation_id", out var existing) ? Segment(existing.ValueKind == JsonValueKind.String ? existing.GetString() : null) : null;
        JsonElement? metadata = payload.Remove("metadata", out var value) ? value : null;
        if (metadata is { ValueKind: not JsonValueKind.Object }) throw new ProviderRequestException("Allternit conversation metadata must be an object.");
        if (!payload.TryGetValue("content", out var content)) content = JsonSerializer.SerializeToElement(text);
        if (content.ValueKind != JsonValueKind.String || content.GetString() is not { Length: >= 1 and <= 16000 })
            throw new ProviderRequestException("Allternit requires 1–16,000 characters of text.");
        payload["content"] = content;
        NativeMediaOptions.Set(payload, "stream", stream);
        return new(agent, conversation, metadata, payload);
    }

    private static async Task<string> ResolveAsync(HttpClient client, Turn turn, string key, CancellationToken ct)
    {
        if (turn.Conversation is { } conversation)
        {
            var existing = await NativeHttp.GetAsync<JsonElement>(client, $"conversations/{conversation}", NativeHttp.Bearer(key), ct);
            if (String(existing, "agent_id") != turn.Agent || String(existing, "id") != conversation)
                throw new ProviderRequestException("Allternit conversation does not belong to the selected agent.");
            return conversation;
        }
        var body = new Dictionary<string, JsonElement>();
        if (turn.Metadata is { } metadata) body["metadata"] = metadata;
        return Segment(Required(await PostAsync(client, $"agents/{turn.Agent}/conversations", body, key, ct), "id"));
    }

    private static Task<JsonElement> PostAsync(HttpClient client, string path, object body, string key, CancellationToken ct)
        => JsonAsync<JsonElement>(client, HttpMethod.Post, path, JsonContent.Create(body), "Bearer", key, new Dictionary<string, string>(), ct);

    private static string Segment(string? id) => id is { Length: > 0 and <= 256 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
        ? id : throw new ProviderRequestException("Invalid Allternit agent or conversation identifier.");

    private static string Required(JsonElement obj, string field) => String(obj, field) is { Length: > 0 } value ? value
        : throw new JsonException($"Allternit response is missing {field}.");

    private static string Completed(JsonElement raw, string conversation)
    {
        if (String(raw, "conversation_id") != conversation) throw new JsonException("Allternit replied for a different conversation.");
        if (String(raw, "status") != "completed") throw new IOException("Allternit did not complete the turn.");
        _ = Required(raw, "id");
        return String(raw, "content") ?? throw new JsonException("Allternit response is missing content.");
    }

    private static object Metadata(string conversation, JsonElement raw, string key, List<JsonElement>? events = null)
        => new { conversation_id = conversation, raw = NativeMediaOptions.SafeResult(raw, key), tool_events = events };

    private static ResponseUsage? Usage(JsonElement raw)
    {
        int? Count(string name) => Property(raw, name) switch
        {
            { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
            { ValueKind: JsonValueKind.Number } value when value.TryGetInt32(out var n) && n >= 0 => n,
            _ => throw new JsonException($"Invalid Allternit token count: {name}.")
        };
        var input = Count("tokens_in");
        var output = Count("tokens_out");
        return input is null && output is null ? null : new() { InputTokens = input, OutputTokens = output,
            TotalTokens = input is { } i && output is { } o ? checked(i + o) : null };
    }

    private static async IAsyncEnumerable<(string? Type, JsonElement Raw)> ReadEvents(HttpResponseMessage upstream,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (upstream.Content.Headers.ContentType?.MediaType != "text/event-stream") throw new IOException("Allternit did not return SSE.");
        using var reader = new StreamReader(await upstream.Content.ReadAsStreamAsync(ct));
        var data = new StringBuilder();
        string? type = null;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.StartsWith("event:", StringComparison.Ordinal)) type = line[6..].TrimStart(' ');
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (data.Length > 0) data.Append('\n');
                data.Append(line[5..].TrimStart(' '));
                if (data.Length > 4 * 1024 * 1024) throw new IOException("Allternit SSE event is too large.");
            }
            else if (line.Length == 0)
            {
                if (data.Length > 0 && type is "message.delta" or "message.completed" or "tool.started" or "tool.completed" or "tool.failed" or "error")
                {
                    using var document = JsonDocument.Parse(data.ToString());
                    yield return (type, document.RootElement.Clone());
                }
                type = null;
                data.Clear();
            }
        }
    }
}
