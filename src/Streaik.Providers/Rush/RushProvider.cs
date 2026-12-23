using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class RushRegistration
{
    public static IServiceCollection AddRush(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, RushProvider.Id, "https://api.phoenix.so/");
        PublicMediaDelivery.AddClient(services, RushProvider.UploadClient);
        return services.AddProvider<RushProvider>(RushProvider.Id);
    }
}

internal sealed partial class RushProvider(IHttpClientFactory clients, IProviderCredentials credentials,
    ISessionAgentReceipts? protection = null, IProviderRequestSettings? settings = null, IConfiguration? configuration = null)
    : SessionAgentWire(Id, "Rush", SessionTool, ReceiptPrefix, clients, credentials, protection)
{
    internal const string Id = "rush", SessionTool = "rush_session", ReceiptPrefix = "rush-session-", UploadClient = "rush-uploads";
    private static readonly IReadOnlyDictionary<string, string> EmptyHeaders = new Dictionary<string, string>();
    private static readonly (string Id, string Name)[] Harnesses = [("claude", "Claude Code"), ("codex", "Codex"), ("opencode", "OpenCode")];

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        if (string.IsNullOrWhiteSpace(ConfiguredKey())) yield break;
        _ = Org();
        foreach (var (id, name) in Harnesses)
        {
            ct.ThrowIfCancellationRequested();
            yield return new() { Id = id, Name = $"Rush {name}", OwnedBy = "Rush", Type = "language", Tags = ["agent"] };
        }
    }

    protected override bool IsSessionModel(string model) => Harnesses.Any(item => item.Id == model);
    protected override bool IsValidReference(SessionAgentReference reference) => Identifier(reference.Session)
        && (reference.Run is null || Identifier(reference.Run));

    public override async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var key = Key();
        var org = Org();
        var (previous, user, replies) = ReadTurn(request);
        if (replies.Length != 0) throw new ProviderRequestException("Rush does not accept client tool results.", 422);
        if (previous is not null) RequireOrg(previous, org);
        var model = request.Model!;
        var options = Options(request);
        if (options.Keys.Any(name => name is not ("model" or "request_id")))
            throw new ProviderRequestException("Rush accepts model and request_id as session creation options.", 422);
        var nativeModel = Option("model");
        var requestId = Option("request_id");
        if (requestId is not null && !Guid.TryParseExact(requestId, "D", out _))
            throw new ProviderRequestException("Rush request_id must be a UUID.", 422);
        if (previous is not null && (requestId is not null || nativeModel is not null && nativeModel != String(previous.State!.Value, "model")))
            throw new ProviderRequestException("Rush model and request_id can only be set when starting a session.", 422);

        var hasInput = user is not null || !string.IsNullOrWhiteSpace(request.Input?.Text);
        if (!hasInput && previous?.Active != true)
            throw new ProviderRequestException("Send a new Rush message or replay an active session receipt.", 422);

        using var client = Client();
        var orgPath = OrgPath(org);
        var scope = previous?.State ?? Element(new { org, model = nativeModel });
        var session = previous?.Session;
        var turn = previous?.Run;
        var cursor = hasInput ? null : previous?.Cursor;
        var snapshot = default(JsonElement);
        var status = "queued";
        if (hasInput)
        {
            var input = await InputAsync(client, orgPath, key, user, request.Input?.Text, ct);
            var path = session is null ? orgPath + "/sessions" : SessionPath(orgPath, session) + "/messages";
            object payload;
            if (session is null)
            {
                var create = new Dictionary<string, object> { ["agent"] = model, ["input"] = input };
                if (nativeModel is not null) create["model"] = nativeModel;
                if (requestId is not null) create["request_id"] = requestId;
                payload = create;
            }
            else payload = new { input };
            using var submit = NativeHttp.Post(path, payload, NativeHttp.Bearer(key), EmptyHeaders, Json, "application/json");
            snapshot = await ReadAsync(client, submit, ct);
            ValidateSession(snapshot, org, model, session);
            if (session is not null)
            {
                var admitted = Property(snapshot, "turn");
                turn = RequiredId(admitted, "id");
                status = Status(admitted);
            }
            else status = Status(snapshot);
            session = RequiredId(snapshot, "execution_id");
        }

        var sessionPath = SessionPath(orgPath, session!);
        var wire = new AgentResponses(model, Id);
        var live = new LiveTurn(cursor, status);
        ResponseMcpCallItem MakeReceipt(bool active) => Receipt(session!, live.Cursor, active, run: turn, model: model, state: scope).Item;
        yield return wire.Created();
        if (turn is not null || !Finished(status) || previous?.Active == true)
        {
            foreach (var part in wire.Tool(MakeReceipt(true))) yield return part;
            yield return wire.InProgress(new { session_id = session, turn_id = turn, status });
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var final = default(JsonElement);
        if (turn is not null)
        {
            // Rush documents the stream at session scope, without a turn identifier on its frames.
            // The session may still show the previous answer while this turn is queued.
            var turnPath = $"{orgPath}/p/_/sessions/{Escape(session!)}/turns/{Escape(turn)}";
            while (true)
            {
                var read = await ReadBeforeDeadlineAsync(turnPath);
                if (read.ValueKind == JsonValueKind.Undefined) break;
                if (RequiredId(read, "id") != turn) throw new JsonException("Rush returned a different turn.");
                final = read;
                live.Status = Status(final);
                if (Finished(live.Status)) break;
                if (!await WaitAsync(TimeSpan.FromSeconds(1), ct, deadline.Token)) break;
            }
            if (Finished(live.Status))
            {
                snapshot = await ReadBeforeDeadlineAsync(sessionPath);
                if (snapshot.ValueKind != JsonValueKind.Undefined) ValidateSession(snapshot, org, model, session);
            }
        }
        else
        {
            // An initial receipt may be replayed after another caller has already continued the session.
            if (previous is not null)
            {
                snapshot = await ReadBeforeDeadlineAsync(sessionPath);
                if (snapshot.ValueKind != JsonValueKind.Undefined)
                {
                    ValidateSession(snapshot, org, model, session);
                    live.Status = Status(snapshot);
                }
            }
            if (!Finished(live.Status) && live.Status != "input_required" && !(Number(snapshot, "turns_count") > 1))
                await foreach (var part in StreamInitialAsync(client, sessionPath, key, live, wire, ct, deadline.Token)) yield return part;
            if (live.ReadStream || snapshot.ValueKind == JsonValueKind.Undefined)
            {
                var read = await ReadBeforeDeadlineAsync(sessionPath);
                if (read.ValueKind != JsonValueKind.Undefined)
                {
                    ValidateSession(read, org, model, session);
                    snapshot = read;
                    if (live.Done.ValueKind == JsonValueKind.Undefined) live.Status = Status(read);
                }
            }
            if (Number(snapshot, "turns_count") > 1)
            {
                var turns = await ReadBeforeDeadlineAsync($"{orgPath}/p/_/sessions/{Escape(session!)}/turns");
                final = Array(Property(turns, "turns")).FirstOrDefault(row => Number(row, "ordinal") == 1);
                if (final.ValueKind == JsonValueKind.Undefined) throw new JsonException("Rush did not return the initial turn.");
                live.Status = Status(final);
                turn = RequiredId(final, "id");
                live.Done = default;
                live.Answer = null;
            }
            else final = snapshot;
        }

        var pending = !Finished(live.Status);
        var result = Property(final, "result");
        var doneResult = Property(live.Done, "result");
        var answer = ResultText(doneResult) ?? live.Answer ?? ResultText(result);
        // Never fill an unfinished response with the previous turn's answer from the session read.
        if (!pending && answer is { Length: > 0 })
        {
            var visible = Redact(answer, key);
            if (live.LastMessage is { Length: > 0 } last && visible.StartsWith(last, StringComparison.Ordinal)) visible = visible[last.Length..];
            if (visible.Length > 0 && !live.Messages.Contains(Redact(answer, key)))
                foreach (var part in wire.Text(visible)) yield return part;
        }

        foreach (var part in live.FinishTools(wire, key)) yield return part;
        if (!pending)
            foreach (var part in Artifacts(snapshot, wire, key)) yield return part;
        foreach (var part in wire.Tool(MakeReceipt(pending))) yield return part;

        var metadata = new
        {
            session_id = session, turn_id = turn, status = live.Status, cursor = live.Cursor is null ? null : Redact(live.Cursor, key),
            model = Safe(Property(snapshot, "model"), key),
            result = Safe(pending ? default : doneResult.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) ? doneResult : result, key),
            artifacts = Safe(Property(snapshot, "artifacts"), key), attachments = Safe(Property(snapshot, "attachments"), key),
            pr_url = Safe(Property(snapshot, "pr_url"), key), usage = NativeUsage(final),
            error = Safe(Property(final, "error"), key), error_code = Safe(Property(final, "error_code"), key),
            stream_error = Safe(live.Error, key)
        };
        var usage = pending ? null : Usage(final);
        if (live.Status is "completed" or "paused") yield return wire.Finished(WithCost(wire.Complete(metadata, usage)));
        else if (live.Status is "failed" or "expired")
        {
            var failure = wire.Failed(metadata, ProviderErrorText.Sanitize(String(Property(final, "error"), "message")
                ?? String(final, "error_code") ?? String(live.Error, "message"), [key]) ?? "Rush did not complete the turn.", usage);
            WithCost(failure.Response);
            yield return failure;
        }
        else
        {
            var incomplete = wire.Result("incomplete", metadata, usage);
            incomplete.IncompleteDetails = Element(new { reason = live.Status switch
            {
                "input_required" => "requires_action", "cancelled" => "cancelled", "interrupted" => "interrupted",
                _ => deadline.IsCancellationRequested ? "poll_timeout" : "stream_disconnected"
            } });
            yield return wire.Incomplete(WithCost(incomplete));
        }

        ResponseResult WithCost(ResponseResult response)
        {
            if (!pending && ReportedProviderCost.Amount(Property(final, "total_cost_usd")) is { } cost)
                (response.Metadata ??= new())["gateway"] = ReportedProviderCost.Gateway(default, cost);
            return response;
        }

        string? Option(string name)
        {
            if (!options.TryGetValue(name, out var value)) return null;
            if (value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and <= 256 } text
                && !string.IsNullOrWhiteSpace(text)) return text;
            throw new ProviderRequestException($"Rush {name} must be a non-empty string.", 422);
        }

        async Task<JsonElement> ReadBeforeDeadlineAsync(string path)
        {
            while (!deadline.IsCancellationRequested)
            {
                using var get = JsonRequest(HttpMethod.Get, path, key);
                try
                {
                    using var response = await client.SendAsync(get, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                    if (response.StatusCode != HttpStatusCode.TooManyRequests)
                        return await ReadAsync(client, get, response, deadline.Token);
                    var retry = response.Headers.RetryAfter?.Delta ?? response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow ?? TimeSpan.FromSeconds(2);
                    if (!await WaitAsync(retry < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : retry, ct, deadline.Token)) break;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested) { break; }
            }
            ct.ThrowIfCancellationRequested();
            return default;
        }
    }

    internal async Task<bool> CancelAsync(string token, string model, CancellationToken ct)
    {
        var key = Key();
        var org = Org();
        var reference = ReadReference(token, model);
        RequireOrg(reference, org);
        // Even a completed turn can have a parked sandbox that Rush can release.
        using var client = Client();
        using var request = JsonRequest(HttpMethod.Post, SessionPath(OrgPath(org), reference.Session) + "/cancel", key);
        using var reply = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (reply.StatusCode == HttpStatusCode.Conflict) return false;
        var snapshot = await ReadAsync(client, request, reply, ct);
        ValidateSession(snapshot, org, model, reference.Session);
        return reply.StatusCode == HttpStatusCode.Accepted;
    }

    private string Org()
    {
        var org = settings?.Require(Id, "Org") ?? configuration?["Providers:rush:Org"]?.Trim();
        return Identifier(org) ? org! : throw new ProviderRequestException("Provide a valid Rush organization slug or ID.");
    }

    private static void RequireOrg(SessionAgentReference reference, string org)
    {
        if (reference.State is not { } state || String(state, "org") != org)
            throw new ProviderRequestException("This Rush receipt is not valid for the configured organization.", 403);
    }

    private static string OrgPath(string org) => "o/" + Escape(org);
    private static string SessionPath(string orgPath, string session) => orgPath + "/sessions/" + Escape(session);
    private static string Escape(string value) => Uri.EscapeDataString(value);
    private static string RequiredId(JsonElement root, string field) => String(root, field) is { } id && Identifier(id)
        ? id : throw new JsonException($"Rush did not return a valid {field}.");
    private static string Status(JsonElement root) => String(root, "status") ?? throw new JsonException("Rush did not return a status.");
    private static bool Finished(string status) => status is "completed" or "paused" or "failed" or "cancelled" or "expired" or "interrupted";
    private static string? ResultText(JsonElement result) => result.ValueKind == JsonValueKind.String ? result.GetString() : String(result, "text");

    private static void ValidateSession(JsonElement data, string org, string harness, string? session)
    {
        if (session is not null && RequiredId(data, "execution_id") != session || String(data, "org_id") != org
            || String(data, "harness") is { } returned && returned != harness)
            throw new JsonException("Rush returned a different session, organization or harness.");
    }

    private static HttpRequestMessage JsonRequest(HttpMethod method, string path, string key)
    {
        var request = new HttpRequestMessage(method, path);
        NativeHttp.Bearer(key)(request.Headers);
        request.Headers.Accept.ParseAdd("application/json");
        return request;
    }

    private static async Task<JsonElement> ReadAsync(HttpClient client, HttpRequestMessage request, CancellationToken ct)
    {
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        return await ReadAsync(client, request, response, ct);
    }

    private static async Task<JsonElement> ReadAsync(HttpClient client, HttpRequestMessage request, HttpResponseMessage response, CancellationToken ct)
    {
        await NativeHttp.EnsureSuccessAsync(response, request, client.DefaultRequestHeaders, ct);
        return await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
    }

    private static async Task<bool> WaitAsync(TimeSpan delay, CancellationToken ct, CancellationToken deadline)
    {
        try { await Task.Delay(delay, deadline); return true; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested) { return false; }
    }
}
