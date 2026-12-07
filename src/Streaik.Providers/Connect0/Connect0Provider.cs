using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class Connect0ProviderRegistration
{
    public static IServiceCollection AddConnect0(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, Connect0Provider.Id, "https://api.connect0.ai/");
        return services.AddProvider<Connect0Provider>(Connect0Provider.Id);
    }
}

internal sealed partial class Connect0Provider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IResponsesProvider, INativeChatOptionsProvider, IModelListingProvider
{
    internal const string Id = "connect0";
    private const string ReceiptName = "connect0_agent_run";
    private static readonly Regex Account = new(@"\A[a-z][a-z0-9-]{1,28}[a-z0-9]\z", RegexOptions.CultureInvariant);
    private static readonly Regex Agent = new(@"\A[a-z][a-z0-9-]{0,38}[a-z0-9]\z", RegexOptions.CultureInvariant);
    private static readonly (string Suffix, string Operation, string Name)[] Operations =
    [
        ("/detail", "get_agent", "Read agent"), ("/runs", "list_runs", "List runs"),
        ("/runs/detail", "get_run", "Read run"), ("/runs/cancel", "cancel_run", "Cancel run"),
        ("/runs/replay", "replay_run", "Replay run"), ("/runs/stream", "stream_run", "Stream run"),
        ("/threads", "list_threads", "List threads"), ("/threads/messages", "get_messages", "Read thread messages")
    ];
    private sealed record Route(string Model, string Account, string? Agent, string Operation)
    {
        internal string AgentsPath => $"v1/accounts/{Account}/agents";
        internal string AgentPath => $"v1/agents/{Account}/{Agent}";
        internal string RunPath(string runId) => $"{AgentPath}/runs/{Escape(runId)}";
    }
    private sealed record Reply(JsonElement Raw, int HttpStatus, Dictionary<string, string> Headers);
    private sealed record Turn(Route Route, Reply Reply, string? Run, string? Thread);

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var accounts = await SendAsync(client, key, HttpMethod.Get, "v1/accounts", null, ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var account in Items(accounts.Raw))
        {
            var slug = String(account, "slug");
            if (slug is null || !Account.IsMatch(slug) || !seen.Add(slug)) continue;
            var prefix = $"{slug}/agents";
            yield return OperationModel(prefix, $"List agents in {slug}");
            var agents = await SendAsync(client, key, HttpMethod.Get, $"v1/accounts/{prefix}", null, ct);
            foreach (var agent in Items(agents.Raw))
            {
                var name = String(agent, "slug");
                if (name is null || !Agent.IsMatch(name) || !seen.Add($"{prefix}/{name}")) continue;
                var path = $"{prefix}/{name}";
                yield return OperationModel(path + "/detail", $"Read agent {name}");
                if (String(agent, "status") == "revoked") continue;
                yield return new() { Id = path, Name = String(agent, "display_name") ?? name, Description = String(agent, "description"),
                    Created = DateTimeOffset.TryParse(String(agent, "installed_at"), out var installed) ? installed.ToUnixTimeSeconds() : null,
                    OwnedBy = "Connect0", Type = "language", Tags = ["agent", "tools"] };
                foreach (var (suffix, _, label) in Operations.Skip(1)) yield return OperationModel(path + suffix, $"{label} for {name}");
            }
        }
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (route, options) = Prepare(request);
        if (route.Operation == "stream_run") throw Invalid("Connect0 run event streams require a streaming request.");
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var deadline = Deadline(options, ct, out var until);
        var turn = await ExecuteAsync(client, key, route, request, options, deadline.Token);
        if (route.Operation is "create_run" or "replay_run") turn = await WaitAsync(client, key, turn, until, ct);
        var wire = new AgentResponses(route.Model, Id);
        wire.Add(Receipt(turn));
        if (Text(turn) is { Length: > 0 } text) wire.Add(wire.Message(text));
        return wire.Result(Status(turn), Metadata(turn));
    }

    private static async Task<Turn> ExecuteAsync(HttpClient client, string key, Route route, ResponseRequest request,
        Dictionary<string, JsonElement> options, CancellationToken ct)
    {
        string? run = null, thread = null;
        var path = route.AgentPath;
        var method = HttpMethod.Get;
        Dictionary<string, JsonElement>? body = null;
        switch (route.Operation)
        {
            case "list_agents": path = route.AgentsPath; break;
            case "get_agent": break;
            case "create_run":
                method = HttpMethod.Post;
                path += "/runs";
                thread = Identity(request, route, options, "thread_id", "threadId", required: false);
                body = RunBody(request, options, thread);
                break;
            case "list_runs": path += "/runs" + Query(options, "limit", "cursor", "status"); break;
            case "list_threads": path += "/threads" + Query(options, "limit"); break;
            case "get_messages":
                thread = Identity(request, route, options, "thread_id", "threadId");
                path += $"/threads/{Escape(thread!)}/messages";
                break;
            default:
                run = Identity(request, route, options, "run_id", "runId");
                path = route.RunPath(run!);
                if (route.Operation == "cancel_run") { method = HttpMethod.Post; path += "/cancel"; }
                if (route.Operation == "replay_run")
                {
                    method = HttpMethod.Post;
                    body = ReplayBody(options);
                    var agentId = await AgentIdAsync(client, key, route, ct);
                    path = $"{route.AgentsPath}/{Escape(agentId)}/runs/{Escape(run!)}/replay";
                    run = null; // The created run, not the original, is polled or streamed.
                }
                break;
        }
        var reply = await SendAsync(client, key, method, path, body, ct);
        if (route.Operation is "create_run" or "replay_run")
            run = Segment(String(reply.Raw, "id") ?? String(reply.Raw, "run_id"), "run ID");
        return new(route, reply, run, String(reply.Raw, "thread_id") ?? thread);
    }

    private static Dictionary<string, JsonElement> RunBody(ResponseRequest request, Dictionary<string, JsonElement> options, string? thread)
    {
        var text = request.Input?.Items?.OfType<ResponseInputMessage>().Reverse().Where(item => item.Role == ResponseRole.User)
            .Select(item => item.Content.Text ?? string.Join('\n', (item.Content.Parts ?? []).OfType<InputTextPart>().Select(part => part.Text)))
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? request.Input?.Text;
        var input = options.GetValueOrDefault("input");
        if (!string.IsNullOrWhiteSpace(text))
        {
            var value = ParseJsonOrText(text);
            if (value.ValueKind == JsonValueKind.Object) input = value;
        }
        if (input.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) input = Element(new { });
        if (input.ValueKind != JsonValueKind.Object) throw Invalid("Connect0 input must be a JSON object.");

        var payload = PayloadFields(options, "input", "thread_id", "threadId", "thread_title", "threadTitle", "project_id", "projectId", "trigger_kind", "triggerKind");
        payload["input"] = input;
        if (thread is not null) payload["thread_id"] = Element(thread);
        if (Option(options, "thread_title", "threadTitle") is { } title)
        {
            if (title.Length > 200) throw Invalid("Connect0 thread_title exceeds 200 characters.");
            payload["thread_title"] = Element(title);
        }
        if (Option(options, "project_id", "projectId") is { } project) payload["project_id"] = Element(Uuid(project, "project_id"));
        if (Option(options, "trigger_kind", "triggerKind") is { } trigger)
        {
            if (trigger is not ("manual" or "rest" or "cron" or "webhook" or "mcp" or "agent" or "telegram" or "email" or "slack" or "a2a" or "text" or "pubsub"))
                throw Invalid("Unsupported Connect0 trigger_kind.");
            payload["trigger_kind"] = Element(trigger);
        }
        return payload;
    }

    private static Dictionary<string, JsonElement> ReplayBody(Dictionary<string, JsonElement> options)
    {
        var mode = Option(options, "mode") ?? "in_place";
        if (mode is not ("in_place" or "fork")) throw Invalid("Connect0 replay mode must be in_place or fork.");
        var payload = PayloadFields(options, "mode", "fork_at_message_id", "forkAtMessageId", "input_override");
        payload["mode"] = Element(mode);
        if (Option(options, "fork_at_message_id", "forkAtMessageId") is { } fork) payload["fork_at_message_id"] = Element(Uuid(fork, "fork_at_message_id"));
        if (options.GetValueOrDefault("input_override") is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } input)
        {
            if (input.ValueKind != JsonValueKind.Object) throw Invalid("Connect0 input_override must be an object.");
            payload["input_override"] = input;
        }
        return payload;
    }

    private static Dictionary<string, JsonElement> PayloadFields(Dictionary<string, JsonElement> options, params string[] handled)
        => options.Where(pair => !handled.Contains(pair.Key, StringComparer.OrdinalIgnoreCase)
            && !new[] { "wait_seconds", "run_id", "runId", "account_slug", "agent_slug", "agent_id", "cursor", "event_name", "raw", "status", "http_status" }
                .Contains(pair.Key, StringComparer.OrdinalIgnoreCase)).ToDictionary();

    private static async Task<Turn> WaitAsync(HttpClient client, string key, Turn turn, DateTimeOffset until, CancellationToken ct)
    {
        if (Terminal(turn.Reply.Raw)) return turn;
        using var poll = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var remaining = until - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero) return turn;
        poll.CancelAfter(remaining);
        var delay = RetryDelay(turn.Reply.Headers.GetValueOrDefault("Retry-After"));
        try
        {
            while (!Terminal(turn.Reply.Raw))
            {
                await Task.Delay(delay, poll.Token);
                try
                {
                    var reply = await SendAsync(client, key, HttpMethod.Get, turn.Route.RunPath(turn.Run!), null, poll.Token);
                    turn = turn with { Reply = reply, Thread = String(reply.Raw, "thread_id") ?? turn.Thread };
                    delay = RetryDelay(reply.Headers.GetValueOrDefault("Retry-After"));
                }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
                { delay = RetryDelay(ex.Data["Retry-After"] as string); }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && poll.IsCancellationRequested) { }
        return turn;
    }

    private static TimeSpan RetryDelay(string? value) => TimeSpan.FromSeconds(int.TryParse(value, out var seconds) ? Math.Clamp(seconds, 1, 30) : 2);

    private static CancellationTokenSource Deadline(Dictionary<string, JsonElement> options, CancellationToken ct, out DateTimeOffset until)
    {
        var seconds = 90;
        if (options.TryGetValue("wait_seconds", out var wait) && (wait.ValueKind != JsonValueKind.Number || !wait.TryGetInt32(out seconds) || seconds is < 1 or > 300))
            throw Invalid("Connect0 wait_seconds must be between 1 and 300.");
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
        until = DateTimeOffset.UtcNow.AddSeconds(seconds);
        return deadline;
    }

    private static (Route Route, Dictionary<string, JsonElement> Options) Prepare(ResponseRequest request)
    {
        if (request.Tools?.Count > 0) throw Invalid("Connect0 agents execute their configured tools, not gateway tools.", 422);
        var model = request.Model ?? "";
        var parts = model.Split('/', 4);
        if (parts.Length < 2 || !Account.IsMatch(parts[0]) || parts[1] != "agents" || (parts.Length > 2 && !Agent.IsMatch(parts[2])))
            throw Invalid("Expected a Connect0 account-scoped agent model.");
        var operation = parts.Length switch
        {
            2 => "list_agents", 3 => "create_run", _ => Operations.FirstOrDefault(item => item.Suffix[1..] == parts[3]).Operation
        };
        if (operation is null) throw Invalid("Unknown Connect0 agent operation.");
        return (new(model, parts[0], parts.ElementAtOrDefault(2), operation), AgentResponses.Options(request, Id));
    }

    private static string? Identity(ResponseRequest request, Route route, Dictionary<string, JsonElement> options, string name, string alias, bool required = true)
    {
        var identity = Option(options, name, alias);
        foreach (var item in request.Input?.Items?.Reverse() ?? [])
        {
            if (identity is not null) break;
            var output = item switch
            {
                ResponseMcpCallItem { Name: ReceiptName, Output: { } receipt } => Element(receipt),
                ResponseFunctionCallOutputItem { CallId: { } callId, Output: { } receipt } when callId.StartsWith("connect0-run-", StringComparison.Ordinal)
                    => receipt is string text ? ParseJsonOrText(text) : Element(receipt),
                _ => default
            };
            var structured = Property(output, "structuredContent");
            if (structured.ValueKind == JsonValueKind.Object) output = structured;
            if (String(output, "account_slug") == route.Account && String(output, "agent_slug") == route.Agent) identity = String(output, name);
        }
        return identity is not null ? Uuid(identity, name) : required ? throw Invalid($"Connect0 {name} is required in provider options or a matching run receipt.") : null;
    }

    private static async Task<string> AgentIdAsync(HttpClient client, string key, Route route, CancellationToken ct)
        => Segment(String((await SendAsync(client, key, HttpMethod.Get, route.AgentPath, null, ct)).Raw, "id"), "agent ID");

    private static async Task<Reply> SendAsync(HttpClient client, string key, HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        NativeHttp.Bearer(key)(request.Headers);
        request.Headers.Accept.ParseAdd("application/json");
        if (body is not null) request.Content = JsonContent.Create(body, options: Json);
        if (method == HttpMethod.Get)
        {
            using var result = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (result.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var rateLimit = new HttpRequestException("Connect0 rate limit exceeded.", null, result.StatusCode);
                rateLimit.Data["Retry-After"] = result.Headers.RetryAfter?.ToString();
                throw rateLimit;
            }
            await NativeHttp.EnsureSuccessAsync(result, request, client.DefaultRequestHeaders, ct);
            return await ReadReplyAsync(result, key, ct);
        }
        using var response = await NativeHttp.SendAsync(client, request, ct);
        return await ReadReplyAsync(response, key, ct);
    }

    private static async Task<Reply> ReadReplyAsync(HttpResponseMessage response, string key, CancellationToken ct)
    {
        var raw = response.StatusCode == HttpStatusCode.NoContent ? Element(new { }) : await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        return new(NativeMediaOptions.SafeResult(raw, key), (int)response.StatusCode, SafeHeaders(response, key));
    }

    private static Dictionary<string, string> SafeHeaders(HttpResponseMessage response, string key)
        => response.Headers.Where(pair => pair.Key.ToLowerInvariant() is "ratelimit-limit" or "ratelimit-remaining" or "ratelimit-reset" or "retry-after" or "x-request-id")
            .ToDictionary(pair => pair.Key, pair => string.Join(", ", pair.Value).Replace(key, "[redacted]", StringComparison.Ordinal), StringComparer.OrdinalIgnoreCase);

    private static object Metadata(Turn turn) => new { account_slug = turn.Route.Account, agent_slug = turn.Route.Agent,
        agent_id = String(turn.Reply.Raw, "agent_id"), run_id = turn.Run, thread_id = turn.Thread, status = String(turn.Reply.Raw, "status"),
        http_status = turn.Reply.HttpStatus, raw = turn.Reply.Raw, headers = turn.Reply.Headers };

    private static ResponseMcpCallItem Receipt(Turn turn) => new()
    {
        Id = $"connect0-run-{turn.Run ?? Guid.NewGuid().ToString("N")}", ServerLabel = Id, Name = ReceiptName, Status = "completed",
        Arguments = Element(new { account_slug = turn.Route.Account, agent_slug = turn.Route.Agent, operation = turn.Route.Operation }).GetRawText(),
        Output = Element(new { account_slug = turn.Route.Account, agent_slug = turn.Route.Agent, agent_id = String(turn.Reply.Raw, "agent_id"),
            run_id = turn.Run, thread_id = turn.Thread, status = String(turn.Reply.Raw, "status"), operation = turn.Route.Operation, raw = turn.Reply.Raw })
    };

    private static bool Terminal(JsonElement raw) => String(raw, "status") is "succeeded" or "completed" or "failed" or "timeout" or "budget_blocked" or "cancelled" or "awaiting_input";
    private static string Status(Turn turn) => turn.Route.Operation is "create_run" or "get_run" or "replay_run" or "stream_run"
        ? String(turn.Reply.Raw, "status") switch { "succeeded" or "completed" => "completed", "failed" or "cancelled" => "failed", _ => "incomplete" }
        : "completed";
    private static string? Text(Turn turn)
    {
        if (turn.Route.Operation is not ("create_run" or "get_run" or "replay_run" or "stream_run")) return null;
        var output = Property(turn.Reply.Raw, "output");
        return output.ValueKind == JsonValueKind.String ? output.GetString()
            : String(output, "text") ?? String(output, "reply") ?? String(output, "message") ?? String(output, "answer");
    }

    private static IEnumerable<JsonElement> Items(JsonElement raw) => Property(raw, "items") is { ValueKind: JsonValueKind.Array } items
        ? items.EnumerateArray() : throw new JsonException("Connect0 discovery response has no items array.");
    private static Model OperationModel(string id, string name) => new() { Id = id, Name = name, Description = name,
        OwnedBy = "Connect0", Type = "language", Tags = ["agent", "operation"] };
    private static JsonElement Element(object? value) => value is JsonElement json ? json : JsonSerializer.SerializeToElement(value, Json);
    private static JsonElement ParseJsonOrText(string value)
    {
        try { using var json = JsonDocument.Parse(value); return json.RootElement.Clone(); }
        catch (JsonException) { return Element(value); }
    }
    private static string? Option(Dictionary<string, JsonElement> options, params string[] keys)
        => keys.Select(name => options.GetValueOrDefault(name)).Where(value => value.ValueKind == JsonValueKind.String)
            .Select(value => value.GetString()).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
    private static string Query(Dictionary<string, JsonElement> options, params string[] keys)
    {
        var query = keys.Where(key => options.GetValueOrDefault(key).ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
            .Select(key => $"{key}={Escape(options[key].ToString())}").ToArray();
        return query.Length == 0 ? "" : "?" + string.Join('&', query);
    }
    private static string Escape(string value) => Uri.EscapeDataString(value);
    private static string Uuid(string value, string name) => Guid.TryParseExact(value, "D", out var id) ? id.ToString() : throw Invalid($"Connect0 {name} must be a UUID.");
    private static string Segment(string? value, string name) => value is { Length: > 0 and <= 128 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
        ? value : throw new JsonException($"Connect0 returned an invalid {name}.");
    private static ProviderRequestException Invalid(string message, int status = 400) => new(message, status);
}
