using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class M8tesProviderRegistration
{
    public static IServiceCollection AddM8tes(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, M8tesProvider.Id, "https://api.m8tes.ai/api/v2/");
        return services.AddProvider<M8tesProvider>(M8tesProvider.Id);
    }
}

internal interface IM8tesCaller
{
    string? EndUserId { get; }
    bool OwnsProviderKey { get; }
}

internal sealed partial class M8tesProvider(IHttpClientFactory clients, IProviderCredentials credentials,
    ISessionAgentReceipts? protection = null, IM8tesCaller? caller = null)
    : SessionAgentWire(Id, "M8tes", SessionTool, ReceiptPrefix, clients, credentials, protection)
{
    internal const string Id = "m8tes", SessionTool = "create_m8tes_run", ReceiptPrefix = "m8tes-run-", ApprovalPrefix = "m8tes-approval-", ApprovalTool = "m8tes_permission";
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "teammate_id", "message", "stream", "run_id", "task_id", "user_id", "approve", "answers", "request_id", "idempotency_key", "files" };
    private static readonly string[] ControlFields = ["run_id", "task_id", "user_id", "approve", "answers", "request_id", "idempotency_key"];
    protected override bool RevealSessionId => false;
    protected override bool IsSessionModel(string model) => AgentNumber(model) > 0;
    protected override bool CanResumeModel(SessionAgentReference reference, string model) => AgentNumber(reference.Model) == AgentNumber(model);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = Client();
        var scope = caller?.EndUserId;
        var ids = new HashSet<long>();
        var cursors = new HashSet<long>();
        long? cursor = null;
        while (true)
        {
            var path = "agents/?limit=100" + (cursor is { } after ? $"&starting_after={Index(after)}" : "")
                + (scope is null ? "" : "&user_id=" + Uri.EscapeDataString(scope));
            var page = await NativeHttp.GetAsync<JsonElement>(client, path, NativeHttp.Bearer(key), ct);
            if (Property(page, "data") is not { ValueKind: JsonValueKind.Array } agents
                || Property(page, "has_more").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new JsonException("Invalid M8tes agent page.");
            long? last = null;
            foreach (var item in agents.EnumerateArray())
            {
                if (Integer(item, "id") is not long agent || agent <= 0) throw new JsonException("Invalid M8tes agent ID.");
                last = agent;
                if (!ids.Add(agent)) continue;
                var id = Index(agent);
                var name = String(item, "name") ?? id;
                yield return new() { Id = id, Name = name, Type = "language", OwnedBy = "M8tes", Tags = ["agent"],
                    Description = $"M8tes agent '{name}' using its configured model and tools.",
                    Created = Property(item, "created_at") is { ValueKind: JsonValueKind.String } created && created.TryGetDateTimeOffset(out var stamp)
                        ? stamp.ToUnixTimeSeconds() : null };
            }
            if (!Property(page, "has_more").GetBoolean()) yield break;
            if (last is null || !cursors.Add(last.Value)) throw new JsonException("M8tes agent pagination did not advance.");
            cursor = last;
        }
    }

    public override async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = Client();
        var turn = await BeginAsync(request, client, headers, ct);
        var wire = new AgentResponses(request.Model!, Id, "resp_" + Guid.NewGuid().ToString("N"));
        yield return wire.Created();
        var (receipt, _) = Receipt(turn.RunId, null, !Settled(turn.Status), model: Index(turn.Agent), state: Element(new { user_id = turn.Scope }));
        receipt.Output = Element(new { receipt = String(receipt.Output!.Value, "receipt"), run_id = turn.RunId, teammate_id = turn.Agent,
            user_id = turn.Scope, status = turn.Queued ? "queued" : turn.Status, delivery = String(turn.Run, "delivery"), queued_message_id = String(turn.Run, "queued_message_id") });
        foreach (var part in wire.Tool(receipt)) yield return part;

        var live = new LiveOutput(wire, turn);
        if (!turn.Queued && turn.Status == "running" && request.Stream == true)
            await foreach (var part in ReadLiveAsync(live, ct)) yield return part;

        foreach (var part in live.Close()) yield return part;
        var timedOut = false;
        if (!turn.Queued)
        {
            for (var poll = 0; !Settled(turn.Status) && poll < 150; poll++)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
                turn.Run = await FetchRunAsync(turn, ct);
            }
            timedOut = !Settled(turn.Status);
            if (!timedOut) await foreach (var part in ReadResultAsync(turn, live, ct)) yield return part;
        }
        var metadata = Safe(Element(new { status = turn.Queued ? "queued" : turn.Status, run = turn.Run, outcome = turn.Outcome, permissions = turn.Permissions, messages = turn.Messages,
            files = turn.Files, stream_events = live.Frames }), turn.Key);
        var usage = Usage(turn.Run, turn.Outcome);
        if (timedOut) yield return wire.Failed(metadata, "M8tes did not settle within the gateway's polling limit.", usage);
        else if (!turn.Queued && turn.Status is "failed" or "cancelled" or "archived")
            yield return wire.Failed(metadata, Visible(String(turn.Run, "error") ?? $"M8tes run {turn.Status}.", turn), usage);
        else if (!turn.Queued && turn.Status is "paused" or "awaiting_approval")
        {
            var result = wire.Result("incomplete", metadata, usage);
            result.IncompleteDetails = Element(new { reason = "requires_action" });
            yield return wire.Incomplete(result);
        }
        else yield return wire.Finished(metadata, usage);
    }

    private async Task<Turn> BeginAsync(ResponseRequest request, HttpClient client, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (previous, user, replies) = ReadTurn(request);
        var key = Key();
        var agent = AgentNumber(request.Model);
        if (request.TopP is not null || request.MaxOutputTokens is not null)
            throw new ProviderRequestException("M8tes does not support top_p or max_output_tokens. Use native run options instead.", 422);
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties?.Where(pair => pair.Key is Id or "providerOptions" or "providerMetadata")
            .ToDictionary(), new HashSet<string>(), legacyMetadata: true);
        var controls = ControlFields.ToDictionary(name => name, name => Control(options, name), StringComparer.Ordinal);
        var scope = TextControl("user_id");
        if (caller?.EndUserId is { } trusted && scope is not null && scope != trusted)
            throw new ProviderRequestException("M8tes user_id conflicts with the caller scope.", 403);
        if (scope is not null && caller is { OwnsProviderKey: false, EndUserId: null })
            throw new ProviderRequestException("M8tes user_id requires caller-owned credentials or a resolved identity.", 403);
        scope ??= caller?.EndUserId ?? (previous?.State is { } state ? String(state, "user_id") : null);
        if (previous is not null && scope != (previous.State is { } saved ? String(saved, "user_id") : null))
            throw new ProviderRequestException("The M8tes receipt belongs to a different user scope.", 403);
        var turn = new Turn(client, key, agent, scope, headers);
        var explicitRun = TextControl("run_id");
        if (explicitRun is not null && previous is not null && explicitRun != previous.Session)
            throw new ProviderRequestException("M8tes run_id conflicts with the receipt.", 403);
        if (explicitRun is not null && previous is null && caller?.OwnsProviderKey != true)
            throw new ProviderRequestException("M8tes requires a protected receipt to continue without caller-owned credentials.", 403);
        turn.RunId = previous?.Session ?? explicitRun ?? "";
        if (turn.RunId.Length > 0 && !Identifier(turn.RunId)) throw new ProviderRequestException("Invalid M8tes run ID.");
        var task = TextControl("task_id");
        if (task is not null && (!Identifier(task) || turn.RunId.Length > 0)) throw new ProviderRequestException("Invalid M8tes task selection.");
        var answer = controls["answers"];
        var approval = controls["approve"];
        var requestId = TextControl("request_id");
        var idempotency = TextControl("idempotency_key");
        var resuming = replies.Length != 0 || approval.ValueKind != JsonValueKind.Undefined || answer.ValueKind != JsonValueKind.Undefined;
        if (resuming && turn.RunId.Length == 0) throw new ProviderRequestException("M8tes approvals and answers require an existing run.");
        if (requestId is not null && answer.ValueKind == JsonValueKind.Undefined) throw new ProviderRequestException("M8tes request_id requires answers.");

        var (text, files) = ReadMessage(user, request.Input?.Text);
        if (resuming && files.Count != 0) throw new ProviderRequestException("M8tes approvals and answers do not accept attachments.", 422);
        var payload = options.Where(pair => !Reserved.Contains(pair.Key)).ToDictionary(StringComparer.Ordinal);
        payload["stream"] = Element(false); // Obtain a run ID before attaching to the provider's SSE feed.
        if (scope is not null) payload["user_id"] = Element(scope);
        turn.Structured = ConfigureOutput(request, payload);

        if (turn.RunId.Length > 0)
        {
            turn.Followup = true;
            turn.Run = await FetchRunAsync(turn, ct, requireBinding: previous is null);
            turn.PreviousOutput = String(turn.Run, "output");
            var history = await GetAsync(turn, $"{turn.Path}/messages?tail=true&limit=1", ct);
            turn.Baseline = Rows(history).Select(item => Integer(item, "sequence") ?? 0).DefaultIfEmpty().Max();
            if (resuming)
            {
                await ResumeAsync(turn, replies, approval, answer, requestId, ct);
                turn.Run = await FetchRunAsync(turn, ct);
                return turn;
            }
            if (string.IsNullOrWhiteSpace(text)) throw new ProviderRequestException("M8tes requires a user message to reply to a run.");
            payload.Remove("user_id");
            payload["message"] = Element(text);
            turn.Run = await SubmitAsync(turn, turn.Path + "/reply", payload, files, idempotency, ct);
        }
        else if (task is not null)
        {
            if (files.Count > 0 || !string.IsNullOrWhiteSpace(text))
                throw new ProviderRequestException("M8tes saved tasks use their own instructions; omit input and attachments.", 422);
            var savedTask = await GetAsync(turn, "tasks/" + task + ScopeQuery(scope), ct);
            if (Integer(savedTask, "teammate_id") != agent || HasWrongScope(savedTask, scope))
                throw new ProviderRequestException("The M8tes task belongs to a different agent or user scope.", 403);
            turn.Run = await SubmitAsync(turn, $"tasks/{task}/runs", payload, files, idempotency, ct);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(text)) throw new ProviderRequestException("M8tes requires a user message.");
            var instructions = request.Instructions ?? string.Join('\n', (request.Input?.Items ?? []).OfType<ResponseInputMessage>()
                .Where(message => message.Role is ResponseRole.System or ResponseRole.Developer)
                .Select(message => message.Content.Text ?? string.Join('\n', (message.Content.Parts ?? []).OfType<InputTextPart>().Select(part => part.Text))));
            payload["message"] = Element(string.IsNullOrWhiteSpace(instructions) ? text : instructions + "\n\n" + text);
            payload["teammate_id"] = Element(agent);
            turn.Run = await SubmitAsync(turn, "runs", payload, files, idempotency, ct);
        }
        var run = Scalar(turn.Run, "id") ?? throw new JsonException("M8tes did not return a run ID.");
        if (!Identifier(run) || turn.RunId.Length > 0 && turn.RunId != run) throw new JsonException("M8tes returned an invalid run ID.");
        ValidateRun(turn, turn.Run, requireBinding: false);
        turn.RunId = run;
        return turn;

        string? TextControl(string name) => controls[name].ValueKind switch
        {
            JsonValueKind.Undefined or JsonValueKind.Null => null,
            JsonValueKind.String when controls[name].GetString() is { Length: > 0 and <= 256 } value && !value.Any(char.IsControl) => value,
            _ => throw new ProviderRequestException($"M8tes {name} must be a nonempty string.")
        };
    }

    private static JsonElement Control(Dictionary<string, JsonElement> options, string name)
    {
        if (options.Keys.Any(key => key != name && key.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new ProviderRequestException($"Use the native M8tes option name '{name}'.");
        return options.GetValueOrDefault(name);
    }

    private static bool ConfigureOutput(ResponseRequest request, Dictionary<string, JsonElement> payload)
    {
        var format = request.Text is { } text ? Property(JsonSerializer.SerializeToElement(text, ResponseJson.Default), "format") : default;
        var structured = String(format, "type") is "json_schema" or "json_object";
        var schema = payload.GetValueOrDefault("output_schema");
        if (schema.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null && structured)
        {
            schema = String(format, "type") == "json_object" ? Element(new { type = "object" })
                : Optional(format, "schema") ?? Property(Property(format, "json_schema"), "schema");
            if (schema.ValueKind != JsonValueKind.Undefined) payload["output_schema"] = schema;
        }
        if (structured || schema.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
        {
            if (String(schema, "type") != "object" || HasReference(schema))
                throw new ProviderRequestException("M8tes output_schema must be an object schema with inline definitions.", 422);
        }
        return structured;

        static bool HasReference(JsonElement node) => node.ValueKind switch
        {
            JsonValueKind.Object => node.EnumerateObject().Any(pair => pair.Name is "$ref" or "$defs" || HasReference(pair.Value)),
            JsonValueKind.Array => node.EnumerateArray().Any(HasReference),
            _ => false
        };
    }

    private static async Task ResumeAsync(Turn turn, ResponseMcpApprovalResponseItem[] replies, JsonElement approval, JsonElement answer, string? requestId, CancellationToken ct)
    {
        if (replies.Length > 1 || replies.Length != 0 && approval.ValueKind != JsonValueKind.Undefined)
            throw new ProviderRequestException("Supply one M8tes approval decision at a time.");
        JsonElement? pending = null;
        if (replies.SingleOrDefault() is { } reply)
        {
            if (reply is not { ApprovalRequestId: { } approvalId, Approve: { } allow } || !approvalId.StartsWith(ApprovalPrefix, StringComparison.Ordinal))
                throw new ProviderRequestException("Invalid M8tes permission decision.", 403);
            pending = await GetAsync(turn, turn.Path + "/permissions", ct);
            var nativeId = PendingPermissions(pending.Value).SingleOrDefault(id => ApprovalId(turn.RunId, id) == approvalId)
                ?? throw new ProviderRequestException("The M8tes permission is not pending on this run.", 403);
            approval = Element(new { request_id = nativeId, decision = allow ? "allow" : "deny", reason = reply.Reason });
        }
        if (approval.ValueKind != JsonValueKind.Undefined)
        {
            var id = String(approval, "request_id");
            if (!Identifier(id) || String(approval, "decision") is not ("allow" or "deny"))
                throw new ProviderRequestException("M8tes approve requires request_id and an allow or deny decision.");
            pending ??= await GetAsync(turn, turn.Path + "/permissions", ct);
            if (!PendingPermissions(pending.Value).Contains(id, StringComparer.Ordinal))
                throw new ProviderRequestException("The M8tes permission is not pending on this run.", 403);
        }
        if (answer.ValueKind != JsonValueKind.Undefined && (answer.ValueKind != JsonValueKind.Object || requestId is not null && !Identifier(requestId)))
            throw new ProviderRequestException("M8tes answers require an object and a valid request_id when supplied.");
        if (approval.ValueKind != JsonValueKind.Undefined) await PostAsync(turn, turn.Path + "/approve", approval, ct);
        if (answer.ValueKind != JsonValueKind.Undefined) await PostAsync(turn, turn.Path + "/answer", Element(new { answers = answer, request_id = requestId }), ct);
    }

    private static IEnumerable<string> PendingPermissions(JsonElement permissions) => Rows(permissions)
        .Where(item => String(item, "status") == "pending").Select(item => Scalar(item, "request_id")).OfType<string>()
        .Where(Identifier).Distinct(StringComparer.Ordinal);

    private static string ApprovalId(string run, string permission)
        => ApprovalPrefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(run + ":" + permission)));

    private static async Task<JsonElement> FetchRunAsync(Turn turn, CancellationToken ct, bool requireBinding = false)
    {
        var run = await GetAsync(turn, turn.Path + ScopeQuery(turn.Scope), ct);
        if (Scalar(run, "id") != turn.RunId) throw new JsonException("M8tes returned a different run.");
        ValidateRun(turn, run, requireBinding);
        return run;
    }

    private static void ValidateRun(Turn turn, JsonElement run, bool requireBinding)
    {
        var agent = Integer(run, "teammate_id");
        if ((requireBinding || Property(run, "teammate_id").ValueKind != JsonValueKind.Undefined) && agent != turn.Agent || HasWrongScope(run, turn.Scope)
            || requireBinding && turn.Scope is not null && Property(run, "user_id").ValueKind == JsonValueKind.Undefined)
            throw new ProviderRequestException("The M8tes run belongs to a different agent or user scope.", 403);
    }

    private static bool HasWrongScope(JsonElement run, string? scope) => Property(run, "user_id").ValueKind != JsonValueKind.Undefined && Scalar(run, "user_id") != scope;
    private static long AgentNumber(string? model) => long.TryParse(model?.StartsWith("agent/", StringComparison.Ordinal) == true ? model[6..] : model,
        NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0;
    private static long? Integer(JsonElement value, string name) => long.TryParse(Scalar(value, name), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
    private static string? Scalar(JsonElement value, string name) => Property(value, name) switch
    {
        { ValueKind: JsonValueKind.String } text => text.GetString(),
        { ValueKind: JsonValueKind.Number } number => number.GetRawText(),
        _ => null
    };
    private static string Index(long value) => value.ToString(CultureInfo.InvariantCulture);
    private static string ScopeQuery(string? user) => user is null ? "" : "?user_id=" + Uri.EscapeDataString(user);
    private static IEnumerable<JsonElement> Rows(JsonElement value) => Array(value.ValueKind == JsonValueKind.Array ? value : Property(value, "data"));
    private static bool Settled(string? status) => status is "completed" or "failed" or "cancelled" or "paused" or "awaiting_approval" or "closed" or "archived";
    private static string Visible(string text, Turn turn) => AgentWireMetadata.VisibleText(text, turn.Key, final: true);
    private static Task<JsonElement> GetAsync(Turn turn, string path, CancellationToken ct)
        => NativeHttp.GetAsync<JsonElement>(turn.Client, path, NativeHttp.Bearer(turn.Key), ct);
    private static async Task PostAsync(Turn turn, string path, JsonElement payload, CancellationToken ct)
    {
        using var message = NativeHttp.Post(path, payload, NativeHttp.Bearer(turn.Key), turn.Headers, Json, "application/json");
        using var response = await NativeHttp.SendAsync(turn.Client, message, ct);
    }

    private sealed class Turn(HttpClient client, string key, long agent, string? scope, IReadOnlyDictionary<string, string> headers)
    {
        internal HttpClient Client { get; } = client;
        internal string Key { get; } = key;
        internal long Agent { get; } = agent;
        internal string? Scope { get; } = scope;
        internal IReadOnlyDictionary<string, string> Headers { get; } = headers;
        internal string RunId { get; set; } = "";
        internal string Path => "runs/" + RunId;
        internal JsonElement Run { get; set; }
        internal JsonElement? Outcome { get; set; }
        internal JsonElement? Permissions { get; set; }
        internal List<JsonElement> Messages { get; } = [];
        internal JsonElement? Files { get; set; }
        internal bool Followup { get; set; }
        internal bool Structured { get; set; }
        internal long Baseline { get; set; }
        internal string? PreviousOutput { get; set; }
        internal string? Status => String(Run, "status");
        internal bool Queued => String(Run, "delivery") == "queued";
    }
}
