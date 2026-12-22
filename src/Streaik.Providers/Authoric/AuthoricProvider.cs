using System.Globalization;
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

public static class AuthoricRegistration
{
    public static IServiceCollection AddAuthoric(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AuthoricProvider.Id, "https://api.authoric.ai/");
        return services.AddProvider<AuthoricProvider>(AuthoricProvider.Id, "Idempotency-Key");
    }
}

internal sealed class AuthoricProvider(IHttpClientFactory clients, IProviderCredentials credentials,
    ISessionAgentReceipts? protection = null, IProviderRequestSettings? settings = null, IConfiguration? configuration = null)
    : SessionAgentWire(Id, "Authoric", SessionTool, ReceiptPrefix, clients, credentials, protection)
{
    internal const string Id = "authoric", SessionTool = "authoric_session", ReceiptPrefix = "authoric-session-";
    private static readonly IReadOnlyDictionary<string, string> EmptyHeaders = new Dictionary<string, string>();

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredKey())) yield break;
        _ = AppUid();
        // The API key selects the agent; the runtime does not list agents.
        await foreach (var model in base.ListModelsAsync(ct)) yield return model;
    }

    protected override bool IsValidReference(SessionAgentReference reference)
        => Identifier(reference.Run) && (reference.Session.Length == 0 || Identifier(reference.Session));

    public override async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var key = Key();
        var app = AppUid();
        var (previous, text, replies) = ReadInput(request);
        if (replies.Length != 0) throw new ProviderRequestException("Authoric approvals must be handled in Authoric.", 422);
        if (previous is not null) RequireApp(previous, app);
        var options = Options(request);
        if (options.Keys.Any(name => name is not ("sessionUid" or "wait")))
            throw new ProviderRequestException("Authoric accepts only sessionUid and wait options.", 422);
        var wait = options.GetValueOrDefault("wait").ValueKind switch
        {
            JsonValueKind.True => "?wait=true",
            JsonValueKind.False or JsonValueKind.Undefined => "",
            _ => throw new ProviderRequestException("Authoric wait must be a boolean.", 422)
        };
        var session = previous?.Session is { Length: > 0 } saved ? saved : null;
        if (options.TryGetValue("sessionUid", out var requested))
        {
            var value = requested.ValueKind == JsonValueKind.String ? requested.GetString() : null;
            if (!Identifier(value) || previous is not null && value != session)
                throw new ProviderRequestException("Invalid or conflicting Authoric sessionUid.", 422);
            session = value;
        }
        if (text is null && previous?.Active != true)
            throw new ProviderRequestException("Provide a new Authoric message or replay an active run receipt.", 422);

        using var client = Client();
        var path = AgentPath(app);
        var run = previous?.Active == true ? previous.Run : null;
        JsonElement snapshot;
        if (run is not null)
        {
            snapshot = await Poll(run, ct);
            Validate(snapshot);
            if (text is not null && IsRunning(Status(snapshot)))
            {
                var payload = new Dictionary<string, object> { ["message"] = text };
                if (long.TryParse(previous?.Cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var seenSeq)) payload["seenSeq"] = seenSeq;
                using var steer = NativeHttp.Post(RunPath(app, run) + "/messages", payload, NativeHttp.Bearer(key), EmptyHeaders, Json, "application/json");
                using var accepted = await NativeHttp.SendAsync(client, steer, ct);
                snapshot = await NativeHttp.ReadAsync<JsonElement>(accepted, Json, ct);
            }
            else if (text is not null && IsTerminal(Status(snapshot)))
                snapshot = await Invoke(ct);
        }
        else snapshot = await Invoke(ct);

        Validate(snapshot);
        if (run is null) throw new JsonException("Authoric did not return a run UID.");
        var wire = new AgentResponses(AgentModel, Id);
        var status = Status(snapshot);
        var admitted = snapshot;
        yield return wire.Created();
        if (IsRunning(status))
        {
            foreach (var part in wire.Tool(Receipt(session ?? "", Cursor(snapshot), true, run: run, state: Element(app)).Item)) yield return part;
            yield return wire.InProgress(Metadata(snapshot, status));
        }

        // A bounded poll can end without canceling the run; clients can poll again with the receipt.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        while (IsRunning(status))
        {
            JsonElement next;
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), deadline.Token);
                next = await Poll(run, deadline.Token, retryRateLimit: true);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested) { break; }
            Validate(next);
            snapshot = next;
            status = Status(snapshot);
        }

        var pending = IsHalted(status) || IsRunning(status);
        foreach (var part in wire.Tool(Receipt(session ?? "", Cursor(snapshot), pending, run: run, state: Element(app)).Item)) yield return part;
        var data = Run(snapshot);
        var metadata = Metadata(snapshot, status);
        if (IsComplete(status))
        {
            var answer = String(data, "message") ?? String(Property(data, "result"), "message") ?? String(snapshot, "message");
            if (!string.IsNullOrEmpty(answer)) foreach (var part in wire.Text(Redact(answer, key))) yield return part;
            yield return wire.Finished(metadata);
        }
        else if (!pending && !IsCanceled(status))
        {
            var error = Property(data, "error");
            var detail = String(data, "detail") ?? String(error, "message") ?? String(error, "error") ?? String(data, "error") ?? String(data, "message");
            yield return wire.Failed(metadata, ProviderErrorText.Sanitize(detail, [key]) ?? "Authoric did not complete the run.");
        }
        else
        {
            var notice = status switch
            {
                "pending_approval" or "awaiting_approval" => "This run is waiting for approval in Authoric.",
                "budget_paused" or "paused" => "This run is paused and must be continued in Authoric.",
                _ => null
            };
            if (notice is not null) foreach (var part in wire.Text(notice)) yield return part;
            var incomplete = wire.Result("incomplete", metadata);
            incomplete.IncompleteDetails = Element(new { reason = IsHalted(status) ? "requires_action" : pending ? "poll_timeout" : "cancelled" });
            yield return wire.Incomplete(incomplete);
        }

        async Task<JsonElement> Poll(string id, CancellationToken token, bool retryRateLimit = false)
        {
            // Both native action shapes are preserved below. Neither is used to form an authenticated URL.
            while (true)
            {
                TimeSpan delay;
                using (var request = new HttpRequestMessage(HttpMethod.Get, RunPath(app, id)))
                {
                    NativeHttp.Bearer(key)(request.Headers);
                    request.Headers.Accept.ParseAdd("application/json");
                    using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                    if (!retryRateLimit || response.StatusCode != HttpStatusCode.TooManyRequests)
                    {
                        await NativeHttp.EnsureSuccessAsync(response, request, client.DefaultRequestHeaders, token,
                            error => String(Property(error, "error"), "error") ?? ProviderErrorText.FromJson(error));
                        return await NativeHttp.ReadAsync<JsonElement>(response, Json, token);
                    }
                    delay = response.Headers.RetryAfter?.Delta ?? response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow ?? TimeSpan.FromSeconds(2);
                }
                await Task.Delay(delay < TimeSpan.FromSeconds(2) ? TimeSpan.FromSeconds(2) : delay > TimeSpan.FromMinutes(2) ? TimeSpan.FromMinutes(2) : delay, token);
            }
        }

        async Task<JsonElement> Invoke(CancellationToken token)
        {
            if (previous is not null && session is null)
                throw new ProviderRequestException("Authoric did not provide a session UID for a new turn.", 409);
            var payload = new Dictionary<string, string?> { ["message"] = text };
            if (session is not null) payload["sessionUid"] = session;
            using var invoke = NativeHttp.Post(path + "invoke" + wait, payload, NativeHttp.Bearer(key),
                headers.TryGetValue("Idempotency-Key", out var idempotency)
                    ? new Dictionary<string, string> { ["Idempotency-Key"] = idempotency } : EmptyHeaders, Json, "application/json");
            using var response = await NativeHttp.SendAsync(client, invoke, token);
            var result = await NativeHttp.ReadAsync<JsonElement>(response, Json, token);
            run = null;
            return result;
        }

        void Validate(JsonElement raw)
        {
            var uid = String(Run(raw), "runUid") ?? String(raw, "runUid");
            if (uid is not null && (!Identifier(uid) || run is not null && uid != run))
                throw new JsonException("Authoric returned a different or invalid run UID.");
            run ??= uid;
            UpdateSession(raw);
        }

        void UpdateSession(JsonElement raw)
        {
            var uid = String(Run(raw), "sessionUid") ?? String(raw, "sessionUid");
            if (uid is null) return;
            if (!Identifier(uid) || session is not null && uid != session)
                throw new JsonException("Authoric returned a different or invalid session UID.");
            session = uid;
        }

        object Metadata(JsonElement raw, string status) => new
        {
            status, runUid = run, sessionUid = session,
            admission = Safe(admitted, key), raw = Safe(raw, key)
        };
    }

    internal async Task<bool> CancelAsync(string token, string model, CancellationToken ct)
    {
        var key = Key();
        var app = AppUid();
        var reference = ReadReference(token, model);
        RequireApp(reference, app);
        if (!reference.Active) return false;
        using var client = Client();
        using var request = new HttpRequestMessage(HttpMethod.Post, RunPath(app, reference.Run!) + "/abort");
        NativeHttp.Bearer(key)(request.Headers);
        using var response = await NativeHttp.SendAsync(client, request, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var data = Run(raw);
        if (String(data, "runUid") is { } uid && uid != reference.Run) throw new JsonException("Authoric returned a different run UID.");
        return IsCanceled(String(data, "status")) || Property(data, "canceled").ValueKind == JsonValueKind.True
            || Property(data, "cancelRequested").ValueKind == JsonValueKind.True || Property(data, "alreadyRequested").ValueKind == JsonValueKind.True;
    }

    private string AppUid()
    {
        var app = settings?.Require(Id, "AppUid") ?? configuration?["Providers:authoric:AppUid"]?.Trim();
        return Identifier(app) ? app! : throw new ProviderRequestException("Provide a valid Authoric AppUid.");
    }

    private static void RequireApp(SessionAgentReference reference, string app)
    {
        if (reference.State is not { ValueKind: JsonValueKind.String } scope || scope.GetString() != app)
            throw new ProviderRequestException("This Authoric receipt is not valid for the configured app.", 403);
    }

    private static string AgentPath(string app) => Uri.EscapeDataString(app) + "/agent/";
    private static string RunPath(string app, string id) => AgentPath(app) + "runs/" + Uri.EscapeDataString(id);
    private static JsonElement Run(JsonElement raw) => Property(raw, "run") is { ValueKind: JsonValueKind.Object } run ? run : raw;
    private static string? Cursor(JsonElement raw) => Number(Property(Run(raw), "activity"), "seq")?.ToString(CultureInfo.InvariantCulture);
    private static string Status(JsonElement raw) => String(Run(raw), "status") ?? String(raw, "status")
        ?? throw new JsonException("Authoric did not return a run status.");
    private static bool IsRunning(string status) => status is "running" or "waiting";
    private static bool IsHalted(string status) => status is "pending_approval" or "awaiting_approval" or "budget_paused" or "paused";
    private static bool IsComplete(string? status) => status is "completed" or "done";
    private static bool IsCanceled(string? status) => status is "canceled" or "cancelled" or "aborted";
    private static bool IsTerminal(string status) => IsComplete(status) || IsCanceled(status) || status == "failed";
}
