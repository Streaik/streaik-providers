using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class AgDevRegistration
{
    public static IServiceCollection AddAgDev(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AgDevProvider.Id, "https://api.ag.dev/v0.1/");
        return services.AddProvider<AgDevProvider>(AgDevProvider.Id);
    }
}

internal sealed class AgDevProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider
{
    public const string Id = "agdev";
    private const string RunTool = "agdev_run";

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var agents = await NativeHttp.GetAsync<JsonElement>(client, "agents", h => h.Add("X-API-Key", key), ct);
        if (agents.ValueKind != JsonValueKind.Array) throw new JsonException("AgDev did not return an agent array.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var agent in agents.EnumerateArray())
        {
            if (String(agent, "id") is not { } id || !ValidSegment(id) || !seen.Add(id)) continue;
            var publication = Property(agent, "isPublished").ValueKind == JsonValueKind.True ? "Published" : "Unpublished";
            if (Property(agent, "hasChanges").ValueKind == JsonValueKind.True) publication += " (unpublished changes)";
            yield return new Model { Id = id, Name = String(agent, "name") ?? id, OwnedBy = "AgDev", Type = "language",
                Description = $"{String(agent, "description")}\n{publication}. Each turn starts a new run with a JSON object as input.".Trim(),
                Created = DateTimeOffset.TryParse(String(agent, "createdAt"), out var date) ? date.ToUnixTimeSeconds() : null,
                Tags = ["agent"] };
        }
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var turn = Prepare(request);
        await foreach (var _ in RunAsync(turn, headers, ct)) { }
        var wire = new AgentResponses(turn.Agent, Id, responseId: turn.RunId);
        wire.Add(Tool(turn));
        wire.Add(wire.Message(Text(turn), Sources(turn)));
        return Result(wire, turn);
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var turn = Prepare(request);
        AgentResponses? wire = null;
        await foreach (var changed in RunAsync(turn, headers, ct))
        {
            if (wire is null)
            {
                wire = new AgentResponses(turn.Agent, Id, responseId: turn.RunId);
                yield return wire.Created();
                yield return wire.StartTool(Tool(turn, starting: true));
            }
            if (changed.Count != 0 || Active(turn)) yield return wire.InProgress(Metadata(turn, changed));
        }

        if (wire is null) throw new JsonException("AgDev did not return a run.");
        yield return wire.EndTool(0, Tool(turn));
        var text = Text(turn);
        var index = wire.NextIndex;
        foreach (var evt in wire.StartText()) yield return evt;
        if (text.Length > 0) yield return wire.TextDelta(index, text);
        foreach (var evt in wire.EndText(index, text, Sources(turn))) yield return evt;
        if (Active(turn)) yield return wire.Incomplete(Result(wire, turn));
        else if (Failed(turn)) yield return wire.Failed(Result(wire, turn));
        else yield return wire.Finished(Metadata(turn));
    }

    private static Turn Prepare(ResponseRequest request)
    {
        if (request.Model is not { } agent || !ValidSegment(agent))
            throw new ProviderRequestException("AgDev requires a model of the form agdev/agent-id.");
        // The agent owns the workflow. Only the latest user turn is sent upstream.
        var latest = AgentResponses.LatestText(request);
        Dictionary<string, JsonElement> body = [];
        if (request.AdditionalProperties?.TryGetValue(Id, out var options) == true && options.ValueKind != JsonValueKind.Null)
        {
            if (options.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("AgDev options must be an object.");
            foreach (var pair in options.EnumerateObject()) body[pair.Name] = pair.Value;
        }
        body.Remove("gateway", out var controls);
        if (controls.ValueKind is not (JsonValueKind.Object or JsonValueKind.Undefined or JsonValueKind.Null))
            throw new ProviderRequestException("AgDev gateway controls must be an object.");
        var wait = Seconds(controls, "wait_seconds", 300, 0, 28800);
        var poll = Seconds(controls, "poll_seconds", 2, 0.01, 30);
        var include = Property(controls, "include_events");
        if (include.ValueKind is not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Undefined or JsonValueKind.Null))
            throw new ProviderRequestException("AgDev gateway.include_events must be a boolean.");
        JsonElement input;
        try { input = JsonSerializer.Deserialize<JsonElement>(latest ?? ""); }
        catch (JsonException) { throw new ProviderRequestException("AgDev requires a JSON object in the latest user turn (use {} for no inputs)."); }
        if (input.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("AgDev requires a JSON object in the latest user turn.");
        foreach (var pair in input.EnumerateObject()) body[pair.Name] = pair.Value;
        return new(agent, body, wait, poll, include.ValueKind != JsonValueKind.False);
    }

    private static TimeSpan Seconds(JsonElement controls, string name, double fallback, double min, double max)
    {
        var value = Property(controls, name);
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return TimeSpan.FromSeconds(fallback);
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var seconds) || !double.IsFinite(seconds) || seconds < min || seconds > max)
            throw new ProviderRequestException($"AgDev gateway.{name} must be between {min} and {max}.");
        return TimeSpan.FromSeconds(seconds);
    }

    private async IAsyncEnumerable<List<JsonElement>> RunAsync(Turn turn, IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var runs = $"agents/{Uri.EscapeDataString(turn.Agent)}/runs";
        // A POST starts work. Never retry it or reconstruct a run from conversation history.
        var start = await Send(client, HttpMethod.Post, runs, key, headers, turn.Body, ct);
        turn.RunId = String(start.Raw, "id") ?? throw new JsonException("AgDev did not return a run ID.");
        if (!ValidSegment(turn.RunId)) throw new JsonException("AgDev returned an invalid run ID.");
        SetRun(turn, start);
        var run = $"{runs}/{Uri.EscapeDataString(turn.RunId)}";
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (turn.Wait > TimeSpan.Zero) budget.CancelAfter(turn.Wait);
        yield return await EventsAsync(turn, client, run, key, headers, budget.Token, ct);
        while (Active(turn) && turn.Wait > TimeSpan.Zero && !budget.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(turn.Poll, budget.Token);
                var reply = await Send(client, HttpMethod.Get, run, key, headers, null, budget.Token, allowRateLimit: true);
                if (reply.RetryAfter is { } delay)
                {
                    await Task.Delay(delay, budget.Token);
                    continue;
                }
                SetRun(turn, reply);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested) { break; }
            yield return await EventsAsync(turn, client, run, key, headers, budget.Token, ct);
        }
        ct.ThrowIfCancellationRequested();
    }

    private static async Task<List<JsonElement>> EventsAsync(Turn turn, HttpClient client, string run, string key,
        IReadOnlyDictionary<string, string> headers, CancellationToken budget, CancellationToken ct)
    {
        List<JsonElement> changed = [];
        if (!turn.IncludeEvents) return changed;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            for (var offset = 0; ; offset += 100)
            {
                // Events can change in place, so re-read earlier pages and only report changes.
                var reply = await Send(client, HttpMethod.Get, $"{run}/events?limit=100&offset={offset}", key, headers, null, budget);
                if (reply.Raw.ValueKind != JsonValueKind.Array) throw new JsonException("AgDev did not return an event array.");
                var count = seen.Count;
                foreach (var evt in reply.Raw.EnumerateArray())
                {
                    var id = String(evt, "id") ?? throw new JsonException("AgDev event is missing an ID.");
                    seen.Add(id);
                    if (turn.Events.TryGetValue(id, out var past) && JsonElement.DeepEquals(past, evt)) continue;
                    turn.Events[id] = evt;
                    changed.Add(evt);
                }
                if (reply.Raw.GetArrayLength() < 100) break;
                if (count == seen.Count) throw new JsonException("AgDev event pagination did not advance.");
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        { turn.Warnings.Add("AgDev run events were unavailable or invalid."); }
        return changed;
    }

    private static async Task<Reply> Send(HttpClient client, HttpMethod method, string path, string key,
        IReadOnlyDictionary<string, string> headers, Dictionary<string, JsonElement>? body, CancellationToken ct, bool allowRateLimit = false)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-API-Key", key);
        request.Headers.Accept.ParseAdd("application/json");
        if (body is not null) request.Content = JsonContent.Create(body);
        NativeHttp.ApplyHeaders(request, headers);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (allowRateLimit && response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var retry = response.Headers.RetryAfter;
            var delay = retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow) ?? TimeSpan.FromSeconds(2);
            return new(default, [], delay < TimeSpan.Zero ? TimeSpan.Zero : delay > TimeSpan.FromHours(8) ? TimeSpan.FromHours(8) : delay);
        }
        await NativeHttp.EnsureSuccessAsync(response, request, client.DefaultRequestHeaders, ct);
        return new(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), NativeHttp.SafeResponseMetadataHeaders(response));
    }

    private static bool ValidSegment(string value) => !string.IsNullOrWhiteSpace(value) && value is not ("." or "..")
        && !value.Any(c => char.IsControl(c) || c is '/' or '\\' or '?' or '#');

    private static bool Active(Turn turn) => turn.Status is "pending" or "running";
    private static bool Failed(Turn turn) => turn.Status == "error";

    private static void SetRun(Turn turn, Reply reply)
    {
        if (String(reply.Raw, "id") != turn.RunId || String(reply.Raw, "agentId") != turn.Agent)
            throw new JsonException("AgDev returned a mismatched agent or run ID.");
        var status = String(reply.Raw, "status");
        if (status is not ("pending" or "running" or "done" or "error"))
            throw new JsonException("AgDev returned an unknown run status.");
        turn.Status = status;
        turn.Reply = reply;
    }

    private static string Error(Turn turn) => String(Property(turn.Reply.Raw, "error"), "message") ?? "AgDev run failed.";

    private static string Text(Turn turn)
    {
        if (Failed(turn)) return Error(turn);
        if (Active(turn)) return $"AgDev run {turn.RunId}: {turn.Status}.";
        var data = Property(turn.Reply.Raw, "resultData");
        if (data.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return "";
        return String(turn.Reply.Raw, "resultType") == "document" && String(data, "result") is { } text ? text : data.GetRawText();
    }

    private static object[] Sources(Turn turn)
        => String(turn.Reply.Raw, "resultType") != "document" ? []
            : Array(Property(Property(turn.Reply.Raw, "resultData"), "sources"))
                .Where(source => Uri.TryCreate(String(source, "url"), UriKind.Absolute, out var url) && url.Scheme is "http" or "https")
                .DistinctBy(source => String(source, "url"))
                .Select(source => (object)new { type = "url_citation", url = String(source, "url"),
                    title = String(source, "title") ?? String(source, "url"), start_index = 0, end_index = Text(turn).Length }).ToArray();

    private static object Metadata(Turn turn, List<JsonElement>? events = null) => new
    {
        agent_id = turn.Agent, run_id = turn.RunId, status = turn.Status, tool_name = RunTool, wait_timed_out = events is null && Active(turn),
        raw = turn.Reply.Raw, headers = turn.Reply.Headers, events = events is null ? turn.Events.Values.ToArray() : events.ToArray(),
        warnings = turn.Warnings.ToArray()
    };

    private static ResponseMcpCallItem Tool(Turn turn, bool starting = false) => new()
    {
        Id = $"mcp_{turn.RunId}", Name = RunTool, ServerLabel = Id, Arguments = JsonSerializer.Serialize(turn.Body),
        Status = starting || Active(turn) ? "in_progress" : Failed(turn) ? "failed" : "completed",
        Error = !starting && Failed(turn) ? JsonSerializer.SerializeToElement(Error(turn)) : null,
        Output = starting || Failed(turn) ? null : turn.Reply.Raw
    };

    private static ResponseResult Result(AgentResponses wire, Turn turn)
    {
        var result = wire.Result(Failed(turn) ? "failed" : Active(turn) ? "incomplete" : "completed", Metadata(turn));
        if (Failed(turn)) result.Error = new() { Code = "agdev_run_failed", Message = Error(turn) };
        return result;
    }

    private sealed record Reply(JsonElement Raw, Dictionary<string, string> Headers, TimeSpan? RetryAfter = null);
    private sealed record Turn(string Agent, Dictionary<string, JsonElement> Body, TimeSpan Wait, TimeSpan Poll, bool IncludeEvents)
    {
        internal string? RunId;
        internal string? Status;
        internal Reply Reply = null!;
        internal readonly Dictionary<string, JsonElement> Events = new(StringComparer.Ordinal);
        internal readonly HashSet<string> Warnings = new(StringComparer.Ordinal);
    }
}
