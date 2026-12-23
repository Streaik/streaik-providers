using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class AmpRegistration
{
    public static IServiceCollection AddAmp(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AmpProvider.Id, (sp, client) =>
        {
            var address = sp.GetRequiredService<IConfiguration>()["Providers:amp:ApiBaseUrl"] ?? "https://ampcode.com/api/v2/";
            // Only the host can select the origin to which Amp credentials are sent.
            if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
                || uri.AbsolutePath.TrimEnd('/') != "/api/v2" || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
                throw new InvalidOperationException("Configure Amp with an HTTPS /api/v2 base URL.");
            client.BaseAddress = new Uri(uri.AbsoluteUri.TrimEnd('/') + "/");
            client.Timeout = TimeSpan.FromSeconds(90);
        });
        return services.AddProvider<AmpProvider>(AmpProvider.Id);
    }
}

internal sealed partial class AmpProvider(IHttpClientFactory clients, IProviderCredentials credentials,
    IConfiguration configuration, ISessionAgentReceipts? protection = null)
    : SessionAgentWire(Id, "Amp", SessionTool, ReceiptPrefix, clients, credentials, protection)
{
    internal const string Id = "amp", SessionTool = "amp_session", ReceiptPrefix = "amp-session-", ApprovalPrefix = "amp-approval-";
    internal const string ApprovalNotice = "Amp is waiting for tool approval. Continue this thread using /v1/responses or /api/chat.";
    private static readonly HashSet<string> ThreadOptions = new(StringComparer.Ordinal)
    {
        "project", "reasoningEffort", "speed", "visibility", "title", "labels", "orbProvider", "orbSize", "spaceID", "orbSandbox"
    };

    private string? DefaultProject => configuration["Providers:amp:Project"] is { Length: > 0 } project ? project : null;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredKey() is not { Length: > 0 } key) yield break;
        using var client = Client();
        var path = "threads/models" + (DefaultProject is { } project ? "?project=" + Uri.EscapeDataString(project) : "");
        var listing = Property(await SendAsync(client, key, HttpMethod.Get, path, null, ct), "models");
        if (listing.ValueKind != JsonValueKind.Array) throw new JsonException("Amp returned an invalid model list.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in listing.EnumerateArray())
            if (String(row, "id") is { } id && IsSessionModel(id) && !id.Contains(key, StringComparison.Ordinal) && seen.Add(id))
                yield return new() { Id = id, Name = Redact(String(row, "displayName") ?? id, key), OwnedBy = "Amp", Type = "language", Tags = ["agent"] };
    }

    protected override bool IsSessionModel(string model) => model.Length is > 0 and <= 256 && !model.Any(char.IsControl);
    protected override bool IsValidReference(SessionAgentReference reference) => NativeId(reference.Session, "T-")
        && (reference.Run is null || NativeId(reference.Run, "M-")) && ParseCursor(reference.Cursor) is not null;

    public override async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var key = Key();
        var (previous, user, replies) = ReadTurn(request);
        var model = request.Model!;
        var text = user is not null && user.Content.Parts is { } parts
            ? string.Join('\n', parts.Select(part => part is InputTextPart t ? t.Text : throw new ProviderRequestException("Amp attachments are not supported.", 422)))
            : user?.Content.Text ?? request.Input?.Text;
        if (request.Input?.Items?.LastOrDefault() is ResponseFunctionCallOutputItem)
            throw new ProviderRequestException("Amp executes its own tools.", 422);
        var hasMessage = !string.IsNullOrWhiteSpace(text);
        if (user is not null && !hasMessage || !hasMessage && previous?.Active != true)
            throw new ProviderRequestException("Amp requires a new text message or an active thread receipt.", 422);
        if (hasMessage && replies.Length != 0) throw Stale();
        if (replies.Length != 0 && previous?.Approvals is not { Count: > 0 }) throw Stale();

        var options = Options(request);
        if (options.Keys.Any(name => !ThreadOptions.Contains(name)))
            throw new ProviderRequestException("Amp accepts only supported thread creation options; attachments, steering, and idle briefs are not supported.", 422);

        using var client = Client();
        var origin = client.BaseAddress!.AbsoluteUri;
        var saved = previous?.State ?? default;
        if (previous is not null && String(saved, "origin") != origin)
            throw new ProviderRequestException("Invalid Amp thread origin.", 403);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        var token = deadline.Token;
        var checkpoint = ParseCursor(previous?.Cursor) ?? 0;
        var turnStart = previous?.Active == true
            ? Number(saved, "turnStart") ?? throw new ProviderRequestException("Invalid Amp turn receipt.", 403)
            : checkpoint;
        if (turnStart > checkpoint) throw new ProviderRequestException("Invalid Amp turn cursor.", 403);
        var turn = new Turn(turnStart, previous?.Run);
        var thread = previous?.Session;
        var wire = new AgentResponses(model, Id);
        var interrupt = false;
        var settled = false;
        try
        {
            if (thread is null)
            {
                if (DefaultProject is { } project) options.TryAdd("project", Element(project));
                options["model"] = Element(model);
                options["message"] = Element(text);
                var created = await SendAsync(client, key, HttpMethod.Post, "threads", options, token);
                thread = RequiredId(Property(created, "thread"), "id", "T-");
                interrupt = true;
            }
            else if (hasMessage)
            {
                var messageId = NativeId(user?.Id, "M-", 22) ? user!.Id! : FollowUpId(previous!, text!);
                if (previous!.Run == messageId) throw Stale();
                // An early receipt may survive a client disconnect. Check the original turn
                // and current live state before admitting another message to that thread.
                var probe = new Turn(turn.Cursor, previous.Active ? previous.Run : messageId);
                await using var cursor = EventsAsync(client, key, thread, probe, token).GetAsyncEnumerator(token);
                while (await cursor.MoveNextAsync() && !probe.Ready && !probe.Archived) { }
                if (probe.Archived || probe.OtherUserMessage || (previous.Active
                    ? probe.State != "idle" || probe.TerminalStatus is not ("completed" or "cancelled")
                    : !probe.Entered && probe.State != "idle")) throw Stale();
                if (!previous.Active && probe.Entered)
                {
                    // This caller-provided idempotency key already reached Amp. Reuse its snapshots.
                    turn = probe;
                }
                else
                {
                    turn = new Turn(probe.Cursor, messageId);
                    var accepted = await SendAsync(client, key, HttpMethod.Post, Path(thread, "messages"), new { message = text, messageID = messageId }, token);
                    if (RequiredId(Property(accepted, "thread"), "id", "T-") != thread || RequiredId(accepted, "messageID", "M-") != messageId)
                        throw new JsonException("Amp returned a different thread or message.");
                }
                interrupt = true;
            }

            yield return wire.Created();
            if (hasMessage)
                foreach (var part in wire.Tool(MakeReceipt(active: true))) yield return part;

            var answered = new HashSet<string>(StringComparer.Ordinal);
            await foreach (var _ in EventsAsync(client, key, thread, turn, token))
            {
                if (!turn.Ready && !turn.Archived) continue;

                if (replies.Length != 0 && answered.Count == 0)
                {
                    if (turn.State != "awaiting_approval" || turn.Archived) throw Stale();
                    var plans = Decisions(previous!, turn.Approvals, replies);
                    foreach (var (id, body) in plans)
                    {
                        await SendAsync(client, key, HttpMethod.Post, Path(thread, "approvals/" + Uri.EscapeDataString(id)), body, token);
                        answered.Add(id);
                    }
                    interrupt = true;
                    turn.ApprovalsSubmitted();
                    foreach (var part in wire.Tool(MakeReceipt(active: true))) yield return part;
                    continue;
                }

                var pending = turn.Approvals.Where(a => !answered.Contains(String(a, "toolCallID") ?? "")).ToArray();
                var paused = turn.State == "awaiting_approval" && pending.Length > 0 && (turn.Entered || previous?.Active == true);
                var status = paused ? "tool_approval" : turn.TerminalStatus;
                if (status is null) continue;

                var approvals = paused ? ApprovalItems(pending, key) : [];
                settled = true; // An approval pause or ordinary terminal state is not a disconnect.
                // Amp sends replaceable snapshots, not append-only deltas. Keep the turn's
                // text and usage until it settles; resume from its baseline across approvals.
                if (!paused)
                    foreach (var message in turn.Messages)
                        if (Text(message, key) is { Length: > 0 } visible)
                            foreach (var part in wire.Text(visible)) yield return part;
                foreach (var approval in approvals)
                    foreach (var part in wire.Approval(approval)) yield return part;
                foreach (var part in wire.Tool(MakeReceipt(active: paused, pending: paused ? pending : null))) yield return part;
                var usage = paused ? null : Usage(turn.Messages, key);
                var metadata = new { threadID = thread, status, messageID = turn.MessageId };
                if (status == "completed") yield return wire.Finished(metadata, usage);
                else if (status is "error" or "archived" or "transcript_truncated")
                    yield return wire.Failed(metadata, "Amp stopped the thread before it could finish this turn.", usage);
                else
                {
                    var result = wire.Result("incomplete", metadata, usage);
                    result.IncompleteDetails = Element(new { reason = paused ? "requires_action" : "cancelled" });
                    yield return wire.Incomplete(result);
                }
                yield break;
            }
        }
        finally
        {
            if (interrupt && !settled && deadline.IsCancellationRequested && thread is not null && turn.State != "awaiting_approval")
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await SendAsync(client, key, HttpMethod.Post, Path(thread, "interrupt"), null, cleanup.Token); }
                catch (Exception ex) when (ex is HttpRequestException or ProviderRequestException or IOException or OperationCanceledException) { }
            }
        }

        ResponseMcpCallItem MakeReceipt(bool active, JsonElement[]? pending = null)
            => Receipt(thread!, turn.Cursor.ToString(CultureInfo.InvariantCulture), active,
                pending?.ToDictionary(a => ApprovalPrefix + RequiredId(a, "toolCallID", "TU-"), ApprovalBinding, StringComparer.Ordinal),
                turn.MessageId, model, state: Element(new { origin, turnStart = turn.StartCursor })).Item;
    }

    private static ResponseMcpApprovalRequestItem[] ApprovalItems(JsonElement[] pending, string key)
    {
        if (pending.Length > 32) throw new JsonException("Amp returned too many pending approvals.");
        return pending.Select(approval =>
        {
            var id = RequiredId(approval, "toolCallID", "TU-");
            if (String(approval, "toolName") is not { Length: > 0 and <= 256 } name || Property(approval, "args") is not { ValueKind: JsonValueKind.Object } args)
                throw new JsonException("Amp returned an invalid pending approval.");
            var safe = Safe(args, key);
            if (name.Contains(key, StringComparison.Ordinal) || !JsonElement.DeepEquals(safe, args))
                throw new ProviderRequestException("Amp tool arguments cannot be displayed safely. Review the approval in Amp.", 422);
            return new ResponseMcpApprovalRequestItem { Id = ApprovalPrefix + id, ServerLabel = Id, Name = name, Arguments = safe.GetRawText() };
        }).ToArray();
    }

    private static (string Id, object Body)[] Decisions(SessionAgentReference previous, JsonElement[] pending, ResponseMcpApprovalResponseItem[] replies)
    {
        if (pending.Length != replies.Length || previous.Approvals is not { } allowed) throw Stale();
        var current = pending.ToDictionary(a => ApprovalPrefix + RequiredId(a, "toolCallID", "TU-"), StringComparer.Ordinal);
        var plans = new List<(string, object)>();
        foreach (var reply in replies)
        {
            if (reply.ApprovalRequestId is not { } approval || reply.Approve is not { } approved
                || !allowed.TryGetValue(approval, out var binding) || !current.Remove(approval, out var live)
                || binding != ApprovalBinding(live)) throw Stale();
            var id = RequiredId(live, "toolCallID", "TU-");
            plans.Add((id, approved ? new { decision = "approve" }
                : reply.Reason is { Length: > 0 } feedback ? new { decision = "deny", feedback } : new { decision = "deny" }));
        }
        return plans.ToArray();
    }

    private static string ApprovalBinding(JsonElement approval) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        Element(new { tool = String(approval, "toolName"), args = Property(approval, "args") }).GetRawText())));

    // The same protected receipt and text must not post twice after an ambiguous response.
    // A repeated prompt sent after a new turn uses a different receipt and a different ID.
    private static string FollowUpId(SessionAgentReference previous, string text)
        => "M-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(previous.Item + "\n" + text)))[..22];

    private static ProviderRequestException Stale() => new("Amp requires an idle thread for new messages and current approval decisions for a paused turn.", 409);
    private static string Path(string thread, string action) => $"threads/{Uri.EscapeDataString(thread)}/{action}";
    private static bool NativeId(string? value, string prefix, int? length = null) => Identifier(value)
        && value!.StartsWith(prefix, StringComparison.Ordinal) && value.Length > prefix.Length
        && (length is null || value.Length == prefix.Length + length && value[prefix.Length..].All(char.IsAsciiLetterOrDigit));
    private static string RequiredId(JsonElement root, string field, string prefix) => String(root, field) is { } id && NativeId(id, prefix)
        ? id : throw new JsonException("Amp returned an invalid identifier.");
    private static long? ParseCursor(string? cursor) => long.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;

    private static async Task<JsonElement> SendAsync(HttpClient client, string key, HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        NativeHttp.Bearer(key)(request.Headers);
        request.Headers.Accept.ParseAdd("application/json");
        if (body is not null) request.Content = JsonContent.Create(body, options: Json);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        await NativeHttp.EnsureSuccessAsync(response, request, client.DefaultRequestHeaders, ct);
        return response.StatusCode == HttpStatusCode.NoContent ? default : await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
    }

    private static async IAsyncEnumerable<bool> EventsAsync(HttpClient client, string key, string thread, Turn turn, [EnumeratorCancellation] CancellationToken ct)
    {
        for (var failures = 0; ;)
        {
            turn.Ready = false;
            using var request = SseGet(Path(thread, "events?cursor=" + turn.Cursor.ToString(CultureInfo.InvariantCulture)), key);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable && ++failures <= 3
                && response.Headers.RetryAfter?.Delta is { } delay && delay >= TimeSpan.Zero && delay <= TimeSpan.FromMinutes(1))
            {
                await Task.Delay(delay, ct);
                continue;
            }
            await NativeHttp.EnsureSuccessAsync(response, request, client.DefaultRequestHeaders, ct);
            if (response.Content.Headers.ContentType?.MediaType != "text/event-stream") throw new JsonException("Amp did not return an event stream.");
            await using var body = await response.Content.ReadAsStreamAsync(ct);
            await using var frames = SseParser.Create(body).EnumerateAsync(ct).GetAsyncEnumerator(ct);
            while (await ReadNextAsync(frames, ct))
            {
                var payload = JsonSerializer.Deserialize<JsonElement>(frames.Current.Data, Json);
                turn.Apply(payload);
                yield return true;
            }
            failures = turn.Ready ? 0 : failures + 1;
            if (failures > 3) throw new IOException("Amp disconnected repeatedly before the thread caught up.");
            await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
        }
    }
}
