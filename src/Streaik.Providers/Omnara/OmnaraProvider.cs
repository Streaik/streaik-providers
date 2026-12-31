using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class OmnaraRegistration
{
    public static IServiceCollection AddOmnara(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, OmnaraProvider.Id, "https://api.omnara.com/v1/");
        return services.AddProvider<OmnaraProvider>(OmnaraProvider.Id);
    }
}

internal sealed partial class OmnaraProvider(IHttpClientFactory clients, IProviderCredentials credentials, ISessionAgentReceipts? protection = null)
    : SessionAgentWire(Id, "Omnara", SessionTool, ReceiptPrefix, clients, credentials, protection)
{
    internal const string Id = "omnara", SessionTool = "omnara_session", ReceiptPrefix = "omnara-session-";
    private static bool Valid(string? id, string prefix) => id?.StartsWith(prefix, StringComparison.Ordinal) == true && Identifier(id);
    protected override bool IsSessionModel(string model) => model.Split('/') is ["agent", var org, var project, var profile]
        && Valid(org, "org_") && Valid(project, "proj_") && Valid(profile, "aprf_");
    protected override bool IsValidReference(SessionAgentReference reference) => Valid(reference.Session, "agt_") && IsSessionModel(reference.Model);
    private static string PathFor(string model) => $"orgs/{model.Split('/')[1]}/projects/{model.Split('/')[2]}/agents";

    private async Task<JsonElement> Send(string path, object? body, CancellationToken ct, string? idempotency = null)
    {
        using var client = Client();
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, path);
        if (body is not null) request.Content = JsonContent.Create(body, options: Json);
        if (idempotency is not null) request.Headers.Add("Idempotency-Key", idempotency);
        NativeHttp.Bearer(Key())(request.Headers);
        using var response = await NativeHttp.SendAsync(client, request, ct, errorCode: e => String(e, "code"));
        return Safe(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), Key());
    }

    private async IAsyncEnumerable<JsonElement> Pages(string path, [EnumeratorCancellation] CancellationToken ct)
    {
        var seen = new HashSet<string>();
        var next = path;
        while (true)
        {
            var page = await Send(next, null, ct);
            foreach (var item in Array(Property(page, "data"))) yield return item;
            if (String(page, "next_cursor") is not { Length: > 0 } cursor) yield break;
            if (!seen.Add(cursor)) throw new JsonException("Repeated Omnara page cursor.");
            next = path + (path.Contains('?') ? "&" : "?") + "cursor=" + Uri.EscapeDataString(cursor);
        }
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredKey())) yield break;
        var seen = new HashSet<string>();
        await foreach (var org in Pages("orgs", ct))
        {
            var id = String(org, "id");
            if (!Valid(id, "org_")) continue;
            await foreach (var profile in Pages($"orgs/{id}/agent-profiles", ct))
            {
                var model = $"agent/{id}/{String(profile, "project_id")}/{String(profile, "id")}";
                if (!IsSessionModel(model) || !seen.Add(model) || String(profile, "org_id") != id) continue;
                yield return new() { Id = model, Name = String(profile, "name") ?? model, Type = "language", OwnedBy = "Omnara", Tags = ["agent", "steering"] };
            }
        }
    }

    private static object[] Blocks(string text) => [new { type = "text", text }];
    internal async Task<bool> SteerAsync(string token, string model, Guid submission, string? text, CancellationToken ct)
    {
        var session = ReadReference(token, model);
        if (!session.Active || text is null || Property(session.State ?? default, "interaction").ValueKind == JsonValueKind.Object) return false;
        var value = await Send($"{PathFor(model)}/{session.Session}/inputs", new { content_blocks = Blocks(text), delivery_mode = "steering" }, ct, submission.ToString());
        var input = Property(value, "agent_input");
        if (String(input, "agent_id") != session.Session || String(input, "id") is null)
            throw new JsonException("Missing Omnara steering acknowledgment.");
        return true;
    }

    public override async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var (previous, text, replies) = ReadInput(request);
        var options = Options(request);
        var model = request.Model!;
        var root = PathFor(model);
        var wire = new AgentResponses(model, Id);
        var session = previous?.Session;
        var turn = previous?.Active == true ? previous.Run : null;
        var input = previous?.Active == true ? String(previous.State ?? default, "input_id") : null;
        long.TryParse(previous?.Cursor, out var cursor);
        var events = new List<JsonElement>();
        var usage = new Dictionary<string, JsonElement>();
        var pending = previous?.State is { } state ? Property(state, "interaction") : default;
        var answer = request.Input?.Items?.LastOrDefault() as ResponseFunctionCallOutputItem;
        if (request.PreviousResponseId is not null || request.Background == true || request.Store == true)
            throw new ProviderRequestException("Continue with the Omnara session receipt.", 422);
        if (pending.ValueKind != JsonValueKind.Object && (replies.Length != 0 || answer is not null)) throw Stale();
        var key = options.GetValueOrDefault("idempotency_key") is { ValueKind: JsonValueKind.String } k ? k.GetString() : null;
        if (session is null)
        {
            if (request.Input?.Items?.OfType<ResponseInputMessage>().Any(m => m.Role == ResponseRole.Assistant) == true)
                throw new ProviderRequestException("Omnara history is missing its session receipt.");
            var launch = options.Where(p => p.Key is "config" or "config_source" or "name" or "tools" or "budgets" or "initial_input" or "message" or "subscriptions" or "interaction_handlers").ToDictionary();
            if (options.TryGetValue("actor", out var actor) && !launch.ContainsKey("initial_input") && text is not null)
                launch["initial_input"] = Element(new { content_blocks = Blocks(text), actor });
            launch["profile"] = Element(model.Split('/')[3]);
            if (!launch.ContainsKey("initial_input") && !launch.ContainsKey("message")) launch["message"] = Element(text ?? throw new ProviderRequestException("Missing Omnara input."));
            if (launch.ContainsKey("initial_input") && launch.ContainsKey("message")) throw new ProviderRequestException("Supply one initial input.");
            var created = await Send(root, launch, ct, key);
            var agent = Property(created, "agent");
            session = String(agent, "id");
            if (!Valid(session, "agt_") || String(agent, "agent_profile_id") is { } profile && profile != model.Split('/')[3]) throw new JsonException("Unexpected Omnara agent.");
            input = String(Property(created, "agent_input"), "id");
        }
        else if (pending.ValueKind == JsonValueKind.Object)
        {
            if (text is not null) throw Stale();
            var current = await Open(root + "/" + session, ct, String(pending, "id"));
            if (current.ValueKind != JsonValueKind.Object || !JsonElement.DeepEquals(current, pending)) throw Stale();
            var resolution = Resolve(current, replies, answer);
            if (resolution is null)
            {
                yield return wire.Created();
                foreach (var part in Pause(current)) yield return part;
                yield break;
            }
            if (options.TryGetValue("actor", out var actor)) resolution["actor"] = actor;
            var resolved = await Send($"{root}/{String(current, "agent_id")}/interactions/{String(current, "id")}/resolve", resolution, ct);
            if (String(resolved, "id") != String(current, "id") || String(resolved, "state") != "resolved") throw Stale();
            events.Add(resolved);
            input = null;
        }
        else if (text is not null || options.ContainsKey("content_blocks"))
        {
            var body = options.Where(p => p.Key is "delivery_mode" or "cancel_open_interactions" or "content_blocks" or "actor").ToDictionary();
            if (!body.ContainsKey("content_blocks")) body["content_blocks"] = Element(Blocks(text!));
            var sent = Property(await Send(root + "/" + session + "/inputs", body, ct, key), "agent_input");
            if (String(sent, "agent_id") != session) throw new JsonException("Unexpected Omnara input agent.");
            input = String(sent, "id") ?? throw new JsonException("Missing Omnara input ID.");
            turn = null;
        }
        else if (!previous!.Active) throw new ProviderRequestException("Provide a new Omnara input.");

        var path = root + "/" + session;
        yield return wire.Created();
        var initial = Save(true);
        foreach (var part in wire.Tool(initial.Item)) yield return part;
        yield return wire.InProgress(new { session_reference = initial.Token, agent_id = session });
        var preview = new Dictionary<string, (int Index, string Text, string Item)>();
        var tools = new Dictionary<string, JsonElement>();
        var waiting = pending.ValueKind == JsonValueKind.Object || previous?.Active == true && text is null;
        using var client = Client();
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (attempt > 0) await Task.Delay(TimeSpan.FromMilliseconds(300 * attempt), ct);
            if (waiting && await Open(path, ct) is { ValueKind: JsonValueKind.Object } open)
            {
                foreach (var part in Pause(open)) yield return part;
                yield break;
            }
            using var get = SseGet($"{path}/events/stream?after_sequence={cursor}&stream_deltas=true", Key());
            using var response = await NativeHttp.SendAsync(client, get, ct);
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            await using var parser = SseParser.Create(stream).EnumerateAsync(ct).GetAsyncEnumerator(ct);
            while (await ReadNextAsync(parser, ct))
            {
                var frame = parser.Current;
                if (string.IsNullOrWhiteSpace(frame.Data)) continue;
                var e = Safe(JsonSerializer.Deserialize<JsonElement>(frame.Data), Key());
                var kind = String(e, "event_kind") ?? frame.EventType;
                if (kind == "error")
                {
                    if (String(e, "code") == "service_unavailable") break;
                    events.Add(e);
                    yield return wire.Failed(Metadata("error"), String(e, "error") ?? "Omnara stream failed.", Usage());
                    yield break;
                }
                if (kind == "tool_call_update")
                {
                    if (String(e, "root_agent_id") is { } rootId && rootId != session) continue;
                    events.Add(e);
                    if (String(Property(e, "interaction_update"), "state") == "open" && await Open(path, ct) is { ValueKind: JsonValueKind.Object } interaction)
                    {
                        foreach (var part in Pause(interaction)) yield return part;
                        yield break;
                    }
                    continue;
                }
                var call = String(e, "model_call_context_id");
                if (kind == "model_output_delta")
                {
                    var delta = Property(e, "event");
                    if (attempt != 0 || turn is null || String(e, "turn_id") != turn || call is null || String(delta, "kind") != "text_delta"
                        || String(delta, "delta") is not { Length: > 0 } fragment) continue;
                    if (!preview.TryGetValue(call, out var partial))
                    {
                        partial = (wire.NextIndex, "", "msg_" + Guid.NewGuid().ToString("N"));
                        foreach (var part in wire.StartText(partial.Item)) yield return part;
                    }
                    yield return wire.TextDelta(partial.Index, fragment, partial.Item);
                    preview[call] = (partial.Index, partial.Text + fragment, partial.Item);
                    continue;
                }
                if (Number(e, "sequence") is not { } sequence || sequence <= cursor || String(e, "agent_id") != session) continue;
                cursor = sequence;
                if (kind == "agent_input" && (input is null || String(e, "agent_input_id") == input))
                {
                    turn ??= String(e, "turn_id");
                    input ??= String(e, "agent_input_id");
                }
                if (turn is null || turn != String(e, "turn_id")) continue;
                events.Add(e);
                if (kind == "tool_result" && String(e, "tool_call_id") is { } toolId)
                {
                    tools.Remove(toolId, out var tool);
                    foreach (var part in wire.Tool(new() { Id = toolId, Name = String(tool, "name") ?? "omnara_tool", ServerLabel = Id,
                        Arguments = tool.ValueKind == JsonValueKind.Object ? Property(tool, "input").GetRawText() : "{}", Output = e, Status = "completed" })) yield return part;
                }
                if (kind != "model_output" || call is null) continue;
                if (Property(e, "usage") is { ValueKind: JsonValueKind.Object } counts) usage[call] = counts;
                var blocks = Array(Property(e, "content_blocks")).ToArray();
                foreach (var block in blocks)
                    if (String(block, "type") == "tool_call" && String(block, "tool_call_id") is { } id) tools[id] = block;
                var output = string.Concat(blocks.Where(b => String(b, "type") == "text").Select(b => String(b, "text")));
                if (preview.Remove(call, out var shown))
                {
                    if (output.Length > shown.Text.Length && output.StartsWith(shown.Text, StringComparison.Ordinal))
                        yield return wire.TextDelta(shown.Index, output[shown.Text.Length..], shown.Item);
                    foreach (var part in wire.EndText(shown.Index, output, itemId: shown.Item)) yield return part;
                }
                else if (output.Length > 0) foreach (var part in wire.Text(output)) yield return part;
                var stop = String(e, "stop_reason");
                if (stop == "tool_use")
                {
                    waiting = true;
                    if (await Open(path, ct) is { ValueKind: JsonValueKind.Object } action)
                    {
                        foreach (var part in Pause(action)) yield return part;
                        yield break;
                    }
                    continue;
                }
                foreach (var part in wire.Tool(Save(false).Item)) yield return part;
                yield return stop switch
                {
                    "end_turn" or "refusal" => wire.Finished(Metadata(stop), Usage()),
                    "max_tokens" or "content_filter" => wire.Incomplete(wire.Result("incomplete", Metadata(stop), Usage())),
                    _ => wire.Failed(Metadata("error"), "Omnara model call failed.", Usage())
                };
                yield break;
            }
        }
        foreach (var part in wire.Tool(Save(true).Item)) yield return part;
        yield return wire.Incomplete(wire.Result("incomplete", Metadata("disconnected"), Usage()));

        (ResponseMcpCallItem Item, string Token) Save(bool active, JsonElement? action = null)
        {
            var saved = Receipt(session!, cursor.ToString(), active, run: turn, model: model, state: Element(new { input_id = input, interaction = action }));
            saved.Item.Output = Element(new { session_id = session, receipt = saved.Token, active = active && action is null });
            return saved;
        }
        object Metadata(string status) => new { status, agent_id = session, agent_input_id = input, turn_id = turn, after_sequence = cursor, events };
        ResponseUsage? Usage()
        {
            if (usage.Count == 0) return null;
            int? Sum(string field) => SumTokens(usage.Values.Select(v => ProviderModelJson.ReadInt32(v, field)).ToArray());
            var i = Sum("input_tokens_total"); var o = Sum("output_tokens_total");
            return new() { InputTokens = i, OutputTokens = o, TotalTokens = i + o,
                InputTokensDetails = new() { CachedTokens = Sum("cache_read_input_tokens") },
                OutputTokensDetails = new() { ReasoningTokens = Sum("reasoning_output_tokens") } };
        }
        IEnumerable<ResponseStreamPart> Pause(JsonElement interaction)
        {
            foreach (var part in wire.Tool(Save(true, interaction).Item)) yield return part;
            var permission = String(interaction, "interaction_kind") == "permission";
            var id = ActionId(interaction);
            if (permission)
            {
                foreach (var part in wire.Approval(new() { Id = id, Name = String(interaction, "tool_name") ?? "permission", ServerLabel = Id,
                    Arguments = Property(interaction, "request").GetRawText() })) yield return part;
            }
            else foreach (var part in wire.Function(Form(interaction))) yield return part;
            var result = wire.Result("incomplete", Metadata(permission ? "tool_approval" : "user_input"), Usage());
            result.IncompleteDetails = Element(new { reason = "requires_action" });
            yield return wire.Incomplete(result);
        }
    }
}
