using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

// Host utility, not another set of callable models (or a Gateway route).
public interface ISimularOperations
{
    Task<JsonElement> ListSaiModelsAsync(CancellationToken ct);
}

public static class SimularRegistration
{
    public static IServiceCollection AddSimular(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SimularProvider.Id, (_, client) =>
        {
            client.BaseAddress = new("https://api.simular.ai/v1/agents/");
            client.Timeout = TimeSpan.FromMinutes(15);
        });
        services.AddScoped<ISimularOperations>(sp => sp.GetRequiredService<SimularProvider>());
        return services.AddProvider<SimularProvider>(SimularProvider.Id);
    }
}

internal sealed partial class SimularProvider(IHttpClientFactory clients, IProviderCredentials credentials,
    ISessionAgentReceipts? protection = null, TimeProvider? clock = null)
    : SessionAgentWire(Id, "Simular", SessionTool, ReceiptPrefix, clients, credentials, protection), ISimularOperations
{
    internal const string Id = "simular", SessionTool = "simular_session", ReceiptPrefix = "simular-session-",
        ApprovalPrefix = "simular-approval-";
    private static readonly Dictionary<string, string> EmptyHeaders = [];
    protected override bool IsSessionModel(string model) => Identifier(model);
    protected override bool IsValidReference(SessionAgentReference reference) => Identifier(reference.Session) && Identifier(reference.Run);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredKey())) yield break;
        using var client = Client();
        var key = Key();
        var result = await NativeHttp.GetAsync<JsonElement>(client, "machines", NativeHttp.Bearer(key), ct);
        if (Property(result, "machines") is not { ValueKind: JsonValueKind.Array } machines)
            throw new JsonException("Missing Simular machines.");
        foreach (var machine in machines.EnumerateArray())
            if (String(machine, "machineId") is { } id && Identifier(id))
                yield return new() { Id = id, Name = String(machine, "name") is { Length: > 0 } name ? Redact(name, key) : id,
                    OwnedBy = "Simular", Type = "language", Tags = ["agent"] };
    }

    public async Task<JsonElement> ListSaiModelsAsync(CancellationToken ct)
    {
        using var client = Client();
        var key = Key();
        return Safe(await NativeHttp.GetAsync<JsonElement>(client, "models", NativeHttp.Bearer(key), ct), key);
    }

    public override async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var (previous, text, replies) = ReadInput(request);
        var machine = request.Model!;
        var fields = Options(request);
        if (request.PreviousResponseId != null || request.Background == true || request.Store == true
            || fields.Keys.Any(k => k is not ("model" or "options" or "attachments" or "autonomous" or "selections" or "session_action")))
            throw new ProviderRequestException("Unsupported Simular option. Machine and session are bound to the conversation.", 422);
        // A replay can include decisions for earlier cards since the last user message.
        var decided = previous?.State is { } mark ? Array(Property(mark, "decided")).Select(v => v.GetString()!).ToList() : [];
        replies = replies.Where(reply => reply.ApprovalRequestId is not { } id || !decided.Contains(id)).ToArray();
        var action = NativeMediaOptions.StringOption(fields, "session_action") ?? (previous?.Active == true ? "resume" : "message");
        if (action is not ("resume" or "abort" or "message") || (action != "message") != (previous?.Active == true)
            || (action == "message") != (text is not null) || action != "resume" && replies.Length != 0
            || fields.ContainsKey("selections") && replies.Length != 1)
            throw new ProviderRequestException("Send a message or resume a single pending Simular turn.", 422);

        var key = Key();
        using var client = Client();
        var auth = NativeHttp.Bearer(key);
        Task<JsonElement> Post(string path, object payload) => NativeHttp.PostAsync<object, JsonElement>(client, path, payload, auth, EmptyHeaders, Json, ct);
        var session = previous?.Session;
        var turn = action == "message" ? null : previous!.Run;
        var wire = new AgentResponses(machine, Id);
        var result = default(JsonElement);
        var pending = default(JsonElement);
        var cursor = action == "message" ? null : previous!.Cursor;
        yield return wire.Created();

        if (action == "message")
        {
            var payload = Message(fields, request, text!, machine);
            // Omitting sessionId would silently join the last conversation on this API key.
            session ??= String(await Post("new-session", new { machineId = machine, channel = "api" }), "sessionId");
            if (!Identifier(session)) throw new JsonException("Missing Simular session.");
            payload["sessionId"] = Element(session);
            using var outbound = NativeHttp.Post("message", payload, auth, EmptyHeaders, Json, "text/event-stream");
            using var response = await NativeHttp.SendAsync(client, outbound, ct);
            if (response.Content.Headers.ContentType?.MediaType == "application/json")
            {
                result = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
                if (String(result, "error") is { } refusal)
                {
                    yield return wire.Failed(Safe(result, key), Redact(refusal, key));
                    yield break;
                }
                if (Property(result, "idempotent_replay").ValueKind != JsonValueKind.True || String(result, "machineId") != machine
                    || String(result, "sessionId") != session) throw Mismatch();
                turn = String(result, "turnId");
            }
            else
            {
                await foreach (var (_, data) in NativeHttp.ReadNamedSseAsync(response, ct))
                {
                    if (data == "[DONE]") break;
                    var frame = JsonSerializer.Deserialize<JsonElement>(data);
                    var body = Property(frame, "data");
                    var type = String(frame, "type");
                    if (type == "data-session" && String(body, "sessionId") != session) throw Mismatch();
                    if (type is "data-turn" or "data-turn-result")
                    {
                        if (!Identifier(String(body, "turnId"))) throw Mismatch();
                        turn ??= String(body, "turnId");
                        Verify(body, machine, session!, turn!);
                    }
                    foreach (var part in Event(wire, frame, key)) yield return part;
                    if (type == "data-turn-result") result = body;
                    else if (type == "data-approval-request") { pending = body; break; }
                    else if (type == "finish") break;
                    else if (type == "error" && turn is null)
                    {
                        yield return wire.Failed(Safe(frame, key), Redact(String(frame, "errorText") ?? "Simular failed.", key));
                        yield break;
                    }
                }
            }
        }
        else
        {
            result = await ReadTurnAsync(ct);
            if (replies.Length != 0)
            {
                var answer = Decision(previous!, result, replies, fields);
                if (Property(await Post("approve", answer), "ok").ValueKind != JsonValueKind.True) throw new JsonException("Simular approval failed.");
                decided.Add(replies[0].ApprovalRequestId!);
                result = default;
            }
            else if (action == "abort" && String(result, "status") is "running" or "needs_input")
            {
                if (Property(await Post("abort", new { sessionId = session }), "ok").ValueKind != JsonValueKind.True)
                    throw new JsonException("Simular abort failed.");
                result = default;
            }
        }

        if (!Identifier(turn) || !Identifier(session)) throw new JsonException("Missing Simular turn reference.");
        if (pending.ValueKind == JsonValueKind.Undefined)
        {
            if (result.ValueKind == JsonValueKind.Undefined) result = await ReadTurnAsync(ct);
            result = await MediaJobs.PollAsync(result, record => String(record, "status") switch
            {
                "running" or "finalizing" => 3,
                "succeeded" or "failed" or "needs_input" => null,
                _ => throw new JsonException("Unknown Simular turn status.")
            }, (_, token) => ReadTurnAsync(token), clock ?? TimeProvider.System, ct);
            if (String(result, "status") == "needs_input")
            {
                var path = $"events?sessionId={session}" + (cursor is null ? "" : "&since=" + Uri.EscapeDataString(cursor));
                var page = await NativeHttp.GetAsync<JsonElement>(client, path, auth, ct);
                if (String(page, "sessionId") != session) throw Mismatch();
                cursor = String(page, "cursor");
                pending = Property(page, "approval");
                if (String(page, "status") != "needs_approval" || pending.ValueKind != JsonValueKind.Object)
                    throw new JsonException("Missing Simular approval.");
            }
        }

        if (pending.ValueKind != JsonValueKind.Undefined)
        {
            if (String(pending, "approvalId") is not { } native || !Identifier(native)) throw new JsonException("Invalid Simular approval.");
            var id = ApprovalPrefix + Guid.NewGuid().ToString("N");
            var interactive = IsFalse(pending, "isLinkOnly");
            var receipt = Receipt(session!, cursor, true, interactive ? new() { [id] = native } : null, turn, machine,
                state: Element(new { approvalType = String(pending, "approvalType"), decided }));
            foreach (var part in wire.Tool(receipt.Item)) yield return part;
            var safe = Safe(pending, key);
            if (interactive)
            {
                foreach (var part in wire.Approval(new() { Id = id, ServerLabel = Id, Name = "simular_approve", Arguments = safe.GetRawText() })) yield return part;
            }
            else foreach (var part in wire.Tool(AgentWireMetadata.Activity(Id, id, "simular_browser_approval", safe))) yield return part;
            var paused = new { machineId = machine, sessionId = session, turnId = turn, approval = safe };
            if (interactive) yield return wire.Finished(paused);
            else yield return wire.Incomplete(wire.Result("incomplete", paused));
            yield break;
        }

        foreach (var part in wire.Tool(Receipt(session!, null, false, run: turn, model: machine).Item)) yield return part;
        var final = Safe(result, key);
        var usage = Usage(Property(final, "usage"));
        var metadata = new { machineId = machine, sessionId = session, turnId = turn, result = final };
        if (String(final, "status") == "failed")
            yield return wire.Failed(metadata, String(final, "raw_answer") ?? String(final, "reason_code") ?? "Simular turn failed.", usage);
        else
        {
            var output = Property(final, "output");
            if (output.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) throw new JsonException("Missing Simular output.");
            foreach (var part in wire.Text(output.ValueKind == JsonValueKind.String ? output.GetString()! : output.GetRawText())) yield return part;
            yield return wire.Finished(metadata, usage);
        }

        async Task<JsonElement> ReadTurnAsync(CancellationToken token)
        {
            var record = await NativeHttp.GetAsync<JsonElement>(client, $"turns/{turn}", auth, token);
            if (String(record, "machineId") != machine || String(record, "sessionId") != session || String(record, "turnId") != turn)
                throw Mismatch();
            return record;
        }
    }
}
