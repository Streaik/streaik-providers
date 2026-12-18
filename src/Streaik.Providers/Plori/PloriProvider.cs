using System.Net.Http.Headers;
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

public static class PloriRegistration
{
    public static IServiceCollection AddPlori(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, PloriProvider.Id, "https://api.plori.ai/v1/");
        return services.AddProvider<PloriProvider>(PloriProvider.Id, "Idempotency-Key");
    }
}

internal sealed record PloriSession(string ItemId, string Model, Guid SessionId, string? RunId);

internal interface IPloriSessionReceipts
{
    void EnsureAvailable();
    string Write(PloriSession session);
    PloriSession Read(string token);
}

internal sealed class PloriProvider(IHttpClientFactory clients, IProviderCredentials credentials, IPloriSessionReceipts? receipts = null)
    : IResponsesProvider, IModelListingProvider, INativeChatOptionsProvider
{
    internal const string Id = "plori", SessionTool = "plori_session", ReceiptPrefix = "plori-session-";
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private static readonly HashSet<string> NoReservedFields = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> CommonOptions = new(StringComparer.Ordinal)
        { "max_turn_tokens", "max_turn_seconds", "max_advisor_spend_micro_usd", "callback_url", "callback_secret", "github_token", "github_server_url" };
    private static readonly HashSet<string> WorkspaceOptions = new(StringComparer.Ordinal)
        { "executor_agent_id", "context", "max_spend_micro_usd", "max_run_seconds", "models", "eval_group", "expected_outputs" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var workspaces = await ListWorkspacesAsync(client, key, ct);
        foreach (var workspace in workspaces)
        {
            ct.ThrowIfCancellationRequested();
            if (String(workspace, "state") is not (null or "active") || ReadUuid(workspace, "id") is not { } uuid) continue;
            var slug = $"workspace/{uuid:D}";
            if (seen.Add(slug)) yield return Model(slug, String(workspace, "name") ?? $"Workspace {uuid:D}");
        }
        var agents = await SendAsync(client, key, "agents", ct);
        if (agents.ValueKind != JsonValueKind.Array) throw new JsonException("Plori returned an invalid agent list.");
        foreach (var agent in Array(agents))
        {
            ct.ThrowIfCancellationRequested();
            if (ReadUuid(agent, "id") is not { } uuid || String(agent, "kind") == "independent"
                || String(agent, "lifecycle_state") is "retired" or "deleting" or "deleted"
                || Property(agent, "deleting").ValueKind == JsonValueKind.True) continue;
            var slug = $"agent/{uuid:D}";
            if (seen.Add(slug)) yield return Model(slug, $"Agent: {String(agent, "name") ?? uuid.ToString("D")}");
        }

        static Model Model(string slug, string label) => new() { Id = slug, Name = label, OwnedBy = "Plori", Type = "language", Tags = ["agent"] };
    }

    private static async Task<JsonElement[]> ListWorkspacesAsync(HttpClient client, string key, CancellationToken ct)
    {
        JsonElement list;
        try { list = await SendAsync(client, key, "workspaces", ct); }
        catch (ProviderRequestException ex) when (ex.Status == 404) { return []; } // Workspace API is cohort-gated.
        if (list.ValueKind == JsonValueKind.Object)
            list = list.TryGetProperty("workspaces", out var rows) ? rows : Property(list, "items");
        if (list.ValueKind != JsonValueKind.Array) throw new JsonException("Plori returned an invalid workspace list.");
        return Array(list).ToArray();
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in StreamResponseAsync(request, headers, ct))
        {
            if (part is ResponseCompleted completed) return completed.Response;
            if (part is ResponseFailed failed) return failed.Response;
            if (part is ResponseIncompleteEvent incomplete) return incomplete.Response;
        }
        throw new JsonException("Plori returned no terminal response.");
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var key = RequiredKey(credentials, Id);
        var target = Target.Parse(request.Model);
        var message = AgentResponses.LatestText(request);
        if (string.IsNullOrWhiteSpace(message)) throw new ProviderRequestException("Plori requires a non-empty user message.", 422);
        if (request.PreviousResponseId is not null || request.Conversation is not null)
            throw new ProviderRequestException("Continue Plori by replaying the plori_session tool result, not a Responses conversation or response ID.", 422);

        var protection = receipts ?? throw new ProviderRequestException("This gateway has not configured protected Plori session receipts.", 501);
        protection.EnsureAvailable();
        var previous = Replay(request, target, protection);
        var body = BuildBody(request, target, previous, message, headers, out var idempotencyKey);
        using var client = clients.CreateClient(Id);
        var admitted = await SendAsync(client, key, target.Collection + "/runs", ct, body, idempotencyKey);
        var session = ReadUuid(admitted, "session_id") ?? throw new JsonException("Plori did not return a session ID.");
        if ((previous is not null && session != previous.SessionId) || (target.Workspace && ReadUuid(admitted, "workspace_id") is { } ws && ws != target.Uuid))
            throw new JsonException("Plori returned a different session or workspace.");

        var receiptId = ReceiptPrefix + Guid.NewGuid().ToString("N");
        var writer = new AgentResponses(target.Model, Id);
        var knownRun = String(admitted, "status") is "queued" or "steering" ? null : String(admitted, "run_id");
        var proof = protection.Write(new(receiptId, target.Model, session, knownRun));
        var receipt = AgentWireMetadata.Activity(Id, receiptId, SessionTool, JsonSerializer.SerializeToElement(new { receipt = proof }, Json),
            new { continuation = previous is not null });
        yield return writer.Created();
        foreach (var part in writer.Tool(receipt)) yield return part;
        var admission = Safe(admitted, key);
        yield return writer.InProgress(new { admission });

        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(TimeSpan.FromMinutes(15));
        RunOutcome outcome;
        try { outcome = await FollowAsync(client, key, target, session, admitted, previous, wait.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && wait.IsCancellationRequested)
        { outcome = new(Notice: "Plori accepted the message but has not finished yet."); }
        catch (ProviderRequestException ex) { outcome = new(Error: ex.Message); }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException)
        { outcome = new(Error: "Could not read the admitted Plori run. Check its status in Plori before retrying."); }

        var status = String(outcome.Run, "status");
        var cause = String(outcome.Run, "cause");
        var statusUrl = StatusUrl(admitted, target);
        var safeRun = Safe(outcome.Run, key);
        var metadata = new { admission, run = safeRun, status_url = statusUrl, pending = outcome.Notice is not null };
        var text = String(safeRun, "final_text");
        if (!string.IsNullOrWhiteSpace(text))
            foreach (var part in writer.Text(text)) yield return part;
        if (outcome.Notice is { } notice)
            foreach (var part in writer.Text($"{notice} [Open in Plori]({statusUrl})")) yield return part;
        var usage = Usage(outcome.Run);
        var failure = outcome.Error ?? (outcome.Notice is null && (status is "failed" or "error" or "cancelled" or "canceled" or "stopped" || !string.IsNullOrEmpty(cause))
            ? $"Plori run ended: {String(safeRun, "cause") ?? status}." : null);
        var terminal = outcome.Notice is not null ? (ResponseStreamPart)writer.Incomplete(writer.Result("incomplete", metadata, usage))
            : failure is not null ? writer.Failed(metadata, failure, usage) : writer.Finished(metadata, usage);
        var response = terminal switch
        {
            ResponseCompleted completed => completed.Response,
            ResponseFailed failed => failed.Response,
            ResponseIncompleteEvent incomplete => incomplete.Response,
            _ => throw new InvalidOperationException()
        };
        if (ReportedProviderCost.Amount(Property(outcome.Run, "credits")) is { } microUsd)
            response.Metadata = new() { ["gateway"] = ReportedProviderCost.Gateway(default, microUsd / 1_000_000m) };
        yield return terminal;
    }

    private static Dictionary<string, object> BuildBody(ResponseRequest request, Target target, PloriSession? previous,
        string message, IReadOnlyDictionary<string, string> headers, out string idempotencyKey)
    {
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, NoReservedFields);
        if (options.Keys.Any(name => name.Replace("_", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal)
                .ToLowerInvariant() is "sessionid" or "threadid" or "workspaceid" or "agentid" or "runid" or "receipt"))
            throw new ProviderRequestException("Plori session and target are selected by model and protected tool receipt.", 422);
        var header = headers.FirstOrDefault(pair => pair.Key.Equals("Idempotency-Key", StringComparison.OrdinalIgnoreCase)).Value;
        var nativeKey = options.GetValueOrDefault("idempotency_key");
        if (string.IsNullOrEmpty(header) && nativeKey.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.String))
            throw new ProviderRequestException("Plori idempotency_key must be a string.", 422);
        var supplied = !string.IsNullOrEmpty(header) ? header : nativeKey.ValueKind == JsonValueKind.String ? nativeKey.GetString() : null;
        if (supplied is not null && (string.IsNullOrWhiteSpace(supplied) || Encoding.UTF8.GetByteCount(supplied) > 255 || supplied.Any(char.IsControl)))
            throw new ProviderRequestException("Plori idempotency_key must be a non-empty value of at most 255 bytes.", 422);
        idempotencyKey = supplied ?? Guid.NewGuid().ToString("N");
        var body = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var (name, value) in options)
        {
            if (CommonOptions.Contains(name) || target.Workspace && WorkspaceOptions.Contains(name)) body[name] = value;
            else if (!target.Workspace && WorkspaceOptions.Contains(name))
                throw new ProviderRequestException($"Plori option {name} requires a workspace model.", 422);
        }
        // Let the documented run endpoint admit the first turn and return its session. Never select a workspace's main thread here.
        if (previous is not null) body["session_id"] = previous.SessionId;
        var instructions = new List<string>();
        if (!string.IsNullOrWhiteSpace(request.Instructions)) instructions.Add(request.Instructions);
        foreach (var system in (request.Input?.Items ?? []).OfType<ResponseInputMessage>().Where(item => item.Role is ResponseRole.System or ResponseRole.Developer))
        {
            if (system.Content.Parts?.Any(part => part is not InputTextPart) == true)
                throw new ProviderRequestException("Plori instructions must be text.", 422);
            if (system.Content.Text is { Length: > 0 } text) instructions.Add(text);
            else instructions.AddRange((system.Content.Parts ?? []).OfType<InputTextPart>().Select(part => part.Text));
        }
        body["message"] = instructions.Count == 0 ? message : string.Join("\n\n", instructions.Append(message));
        return body;
    }

    private static PloriSession? Replay(ResponseRequest request, Target target, IPloriSessionReceipts protection)
    {
        foreach (var item in (request.Input?.Items ?? []).Reverse())
        {
            string itemId;
            JsonElement output;
            if (item is ResponseMcpCallItem { ServerLabel: Id, Name: SessionTool } mcp)
            {
                if (mcp is not { Id: { } id, Status: "completed", Output: { } value } || !id.StartsWith(ReceiptPrefix, StringComparison.Ordinal))
                    throw InvalidReceipt();
                (itemId, output) = (id, value);
            }
            else if (item is ResponseFunctionCallOutputItem { CallId: { } callId } reply && callId.StartsWith(ReceiptPrefix, StringComparison.Ordinal))
                (itemId, output) = (callId, Property(JsonSerializer.SerializeToElement<ResponseInputItem>(reply, ResponseJson.Default), "output"));
            else continue;

            if (output.ValueKind == JsonValueKind.String)
            {
                try { output = JsonSerializer.Deserialize<JsonElement>(output.GetString()!); }
                catch (JsonException) { throw InvalidReceipt(); }
            }
            if (String(output, "receipt") is not { Length: > 0 } token) throw InvalidReceipt();
            var session = protection.Read(token);
            if (session.ItemId != itemId || session.Model != target.Model || session.SessionId == Guid.Empty) throw InvalidReceipt();
            return session;
        }
        return null;
    }

    private static async Task<RunOutcome> FollowAsync(HttpClient client, string key, Target target, Guid session,
        JsonElement admitted, PloriSession? previous, CancellationToken ct)
    {
        var runId = String(admitted, "run_id");
        var state = String(admitted, "status");
        var delay = PositiveSeconds(admitted, "poll_after_seconds") ?? PollInterval;
        if (state == "steering")
            return new(Notice: "Plori delivered the message to a running conversation; it did not create a separate reply for this message.");
        if (target.Workspace && state == "queued")
        {
            if (HasPending(admitted)) return new(Notice: "The message is queued behind a pending request. Review it in Plori.");
            var steerId = ReadUuid(admitted, "steer_id") ?? throw new JsonException("Plori did not return a queued message ID.");
            while (true)
            {
                var queued = await SendAsync(client, key, $"{target.Collection}/messages/{steerId:D}", ct);
                var queuedState = String(queued, "state");
                if (queuedState == "withdrawn") return new(Error: "Plori withdrew the queued message.");
                if (queuedState == "started") { runId = String(queued, "run_id"); break; }
                if (queuedState != "queued") throw new JsonException("Plori returned an unknown queued message status.");
                await Task.Delay(delay, ct);
            }
        }
        else if (state == "answered" && Property(admitted, "continuation_pending").ValueKind == JsonValueKind.True && string.IsNullOrEmpty(runId))
        {
            // The documented receipt can omit the paused run ID. Never submit the answer again.
            var pausedId = String(admitted, "paused_run_id") ?? previous?.RunId;
            if (pausedId is null) return new(Notice: "Plori recorded the answer; the continuation has not started yet.");
            while (true)
            {
                var paused = await ReadRunAsync(pausedId);
                if (String(paused, "continuation_run_id") is { Length: > 0 } continued) { runId = continued; break; }
                if (String(paused, "status") is "failed" or "error" or "cancelled" or "canceled" or "stopped")
                    return new(Notice: "Plori recorded the answer but did not start a continuation.");
                await Task.Delay(delay, ct);
            }
        }

        if (string.IsNullOrWhiteSpace(runId)) throw new JsonException("Plori did not return a run ID.");
        while (true)
        {
            var run = await ReadRunAsync(runId);
            var status = String(run, "status");
            if (status is "awaiting_input" or "waiting_for_input" or "paused" || HasPending(run))
                return new(run, "Plori is waiting for input. Continue the conversation with an ordinary answer, or review approvals and secret requests in Plori.");
            if (status is "completed" or "finished" or "succeeded" or "done" or "failed" or "error" or "cancelled" or "canceled" or "stopped"
                || String(run, "ended_at") is { Length: > 0 }
                || status is not ("queued" or "pending" or "running" or "starting" or "dispatching") && Property(run, "final_text").ValueKind == JsonValueKind.String)
                return new(run);
            if (string.IsNullOrWhiteSpace(status)) throw new JsonException("Plori did not return a run status.");
            await Task.Delay(delay, ct);
        }

        async Task<JsonElement> ReadRunAsync(string id)
        {
            if (string.IsNullOrWhiteSpace(id) || id.Length > 256 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
                throw new JsonException("Plori returned an invalid run ID.");
            var run = await SendAsync(client, key, "runs/" + Uri.EscapeDataString(id), ct);
            if (String(run, "id") != id || (ReadUuid(run, "thread_id") is { } thread && thread != session)
                || (target.Workspace && ReadUuid(run, "workspace_id") is { } workspace && workspace != target.Uuid)
                || (!target.Workspace && ReadUuid(run, "agent_id") is { } agent && agent != target.Uuid))
                throw new JsonException("Plori returned a different run, session, or target.");
            return run;
        }
    }

    private static bool HasPending(JsonElement root) => Array(Property(root, "pending_inputs")).Any();
    private static double? Number(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number)
        && double.IsFinite(number) ? number : null;
    private static TimeSpan? PositiveSeconds(JsonElement root, string name)
        => Number(Property(root, name)) is > 0 and <= 60 and var seconds ? TimeSpan.FromSeconds(seconds) : null;

    private static ResponseUsage? Usage(JsonElement run)
    {
        var uncached = Number(Property(run, "uncached_input_tokens"));
        var cacheRead = Number(Property(run, "cache_read_input_tokens"));
        var cacheWrite = Number(Property(run, "cache_write_input_tokens"));
        double? input = uncached is null && cacheRead is null && cacheWrite is null ? null : (uncached ?? 0) + (cacheRead ?? 0) + (cacheWrite ?? 0);
        var output = Number(Property(run, "output_tokens"));
        var total = Number(Property(run, "tokens"));
        return input is null && output is null && total is null ? null : new() { InputTokens = Count(input), OutputTokens = Count(output), TotalTokens = Count(total) };

        static int? Count(double? n) => n is >= 0 and <= int.MaxValue ? (int)n.Value : null;
    }

    private static string StatusUrl(JsonElement admitted, Target target)
        => Uri.TryCreate(String(admitted, "url"), UriKind.Absolute, out var url) && url.Scheme == "https" && url.IsDefaultPort
            && url.Host.Equals("plori.ai", StringComparison.OrdinalIgnoreCase) && url.UserInfo.Length == 0
            ? url.GetComponents(UriComponents.SchemeAndServer | UriComponents.PathAndQuery, UriFormat.UriEscaped).Replace(")", "%29", StringComparison.Ordinal)
            : $"https://plori.ai/{(target.Workspace ? "workspaces" : "dashboard/agents")}/{target.Uuid:D}";

    private static async Task<JsonElement> SendAsync(HttpClient client, string key, string path, CancellationToken ct,
        object? body = null, string? idempotencyKey = null)
    {
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (idempotencyKey is not null) request.Headers.Add("Idempotency-Key", idempotencyKey);
        if (body is not null) request.Content = JsonContent.Create(body, options: Json);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.IsSuccessStatusCode) return await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var status = (int)response.StatusCode;
        var message = $"Plori API returned HTTP {status}.";
        try
        {
            var error = Safe(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
            if (String(error, "code") == "insufficient_credits") message = "Plori has insufficient credits.";
            else if (status < 500 && String(error, "error") is { Length: > 0 } detail) message = $"Plori: {detail}";
            else if (String(error, "request_id") is { Length: > 0 } trace) message += $" Request ID: {trace}.";
        }
        catch (Exception ex) when (ex is JsonException or HttpRequestException) { }
        throw new ProviderRequestException(message, status);
    }

    private static JsonElement Safe(JsonElement value, string key) => NativeMediaOptions.SafeResult(AgentWireMetadata.Safe(value), key);
    private static Guid? ReadUuid(JsonElement value, string field) => ParseUuid(String(value, field));
    private static Guid? ParseUuid(string? value) => Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty ? id : null;
    private static ProviderRequestException InvalidReceipt() => new("Invalid or unavailable Plori session receipt.", 403);
    private sealed record RunOutcome(JsonElement Run = default, string? Notice = null, string? Error = null);

    private sealed record Target(bool Workspace, Guid Uuid)
    {
        internal string Model => $"{(Workspace ? "workspace" : "agent")}/{Uuid:D}";
        internal string Collection => $"{(Workspace ? "workspaces" : "agents")}/{Uuid:D}";

        internal static Target Parse(string? model)
            => model?.Split('/', 2) is [var kind, var id] && kind is ("workspace" or "agent") && ParseUuid(id) is { } uuid
                ? new(kind == "workspace", uuid) : throw new ProviderRequestException("Use a Plori workspace/<uuid> or agent/<uuid> model.", 422);
    }
}
