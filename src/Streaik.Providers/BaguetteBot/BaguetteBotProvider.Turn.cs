using System.Text.Json;
using Streaik.Responses;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.BaguetteBot;

internal sealed partial class BaguetteBotProvider
{
    private sealed record Turn(JsonElement Raw, string? Text, string Status, object Metadata);

    private static async Task<Turn> ExecuteAsync(HttpClient client, string key, Plan plan, CancellationToken ct)
    {
        if (plan.Operation != "messages") return await ExecuteOperationAsync(client, key, plan, ct);
        await PrepareAsync(client, key, plan, ct);
        var run = await DispatchAsync(client, key, plan, ct);
        if (plan.Wait && String(run, "status") == "working")
        {
            while (true)
            {
                if (await TryCompleteAsync(client, key, plan, run, ct) is { } completed) { run = completed; break; }
                await Task.Delay(plan.Poll, ct);
            }
        }
        return await CompleteAsync(client, key, plan, run, null, ct);
    }

    private static async Task PrepareAsync(HttpClient client, string key, Plan plan, CancellationToken ct)
    {
        await GetAgentAsync(client, key, plan, ct);
        if (String(plan.AgentState, "status") == "working")
            throw new ProviderRequestException("BaguetteBot agent is already working. No task was submitted.", 409);
        foreach (var file in plan.Files)
        {
            var response = await SendJsonAsync(client, key, HttpMethod.Post, plan.Path + "/files", new { path = file.Path, content_base64 = file.Base64 }, ct);
            plan.Uploads.Add(JsonSerializer.SerializeToElement(new { path = file.Path, response }, Json));
        }
    }

    private static async Task GetAgentAsync(HttpClient client, string key, Plan plan, CancellationToken ct)
    {
        var agent = await SendJsonAsync(client, key, HttpMethod.Get, plan.Path, null, ct);
        if (Required(agent, "id") != plan.Agent) throw new JsonException("BaguetteBot returned a different agent ID.");
        if (plan.Model is not null && String(agent, "model") != plan.Model)
            throw new ProviderRequestException("The selected BaguetteBot model does not match the existing agent's model.", 422);
        plan.AgentState = agent;
    }

    private static async Task<JsonElement> DispatchAsync(HttpClient client, string key, Plan plan, CancellationToken ct)
    {
        var run = await SendJsonAsync(client, key, HttpMethod.Post, plan.Path + "/messages", plan.Body, ct);
        if (String(run, "status") is not ("working" or "done" or "blocked") || String(run, "agent_id") is { } id && id != plan.Agent)
            throw new JsonException("BaguetteBot returned an unexpected run.");
        _ = Required(run, "message_id");
        return run;
    }

    private static async Task<JsonElement?> TryCompleteAsync(HttpClient client, string key, Plan plan, JsonElement run, CancellationToken ct)
    {
        await GetAgentAsync(client, key, plan, ct);
        var status = Required(plan.AgentState, "status");
        if (status == "working") return null;
        if (status is not ("idle" or "blocked")) throw new JsonException("BaguetteBot returned an unexpected agent status.");
        var messageId = Required(run, "message_id");
        var messages = await HistoryAsync(client, key, plan, messageId, ct);
        return JsonSerializer.SerializeToElement(new
        {
            @object = "run", agent_id = plan.Agent, message_id = messageId, status = status == "idle" ? "done" : "blocked",
            messages, agent = plan.AgentState, accepted = run
        }, Json);
    }

    private static async Task<List<JsonElement>> HistoryAsync(HttpClient client, string key, Plan plan, string? after, CancellationToken ct)
    {
        var messages = new List<JsonElement>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var root = await SendJsonAsync(client, key, HttpMethod.Get, plan.Path + "/messages?limit=200"
                + (after is null ? "" : "&after=" + Uri.EscapeDataString(after)), null, ct);
            var page = Rows(root, "messages").ToArray();
            foreach (var message in page)
            {
                if (!seen.Add(Required(message, "id"))) throw new JsonException("BaguetteBot history pagination did not advance.");
                messages.Add(message);
            }
            if (page.Length < 200) return messages;
            after = Required(page[^1], "id");
        }
        throw new JsonException("BaguetteBot history exceeded the page limit.");
    }

    private static async Task<Turn> CompleteAsync(HttpClient client, string key, Plan plan, JsonElement raw, object? events, CancellationToken ct)
    {
        var status = String(raw, "status") switch { "working" => "in_progress", "blocked" => "failed", _ => "completed" };
        var files = status == "in_progress" ? [] : await DownloadsAsync(client, key, plan, ct);
        var live = plan.Options.TryGetValue("live_view", out var options)
            ? await SendJsonAsync(client, key, HttpMethod.Post, plan.Path + "/computer/live", options, ct) : (JsonElement?)null;
        var last = Messages(raw).LastOrDefault(item => String(item, "role") == "assistant" && String(item, "content") is not null);
        return new(raw, String(raw, "output") ?? String(last, "content"), status, NativeMetadata(plan, raw, files, live, events));
    }

    private static async Task<Turn> ExecuteOperationAsync(HttpClient client, string key, Plan plan, CancellationToken ct)
    {
        if (plan.Model is not null) await GetAgentAsync(client, key, plan, ct);
        JsonElement raw;
        List<FilePayload> files = [];
        switch (plan.Operation)
        {
            case "stop": raw = await Call(HttpMethod.Post, "/stop"); break;
            case "history":
                raw = JsonSerializer.SerializeToElement(new { @object = "list", data = await HistoryAsync(client, key, plan,
                    plan.Options.TryGetValue("after", out var after) ? after.GetString() : null, ct) }, Json);
                break;
            case "computer": raw = await Call(HttpMethod.Get, "/computer"); break;
            case "live": raw = await Call(HttpMethod.Post, "/computer/live", plan.Options.TryGetValue("live_view", out var live) ? live : new { }); break;
            case "download":
                files = await DownloadsAsync(client, key, plan, ct);
                raw = JsonSerializer.SerializeToElement(new { agent_id = plan.Agent, paths = plan.Downloads }, Json);
                break;
            case "screenshot":
                files.Add(await FileAsync(client, key, plan.Path + "/computer/screenshot", "screen.jpg", FileLimit, ct));
                raw = JsonSerializer.SerializeToElement(new { agent_id = plan.Agent, media_type = files[0].MediaType }, Json);
                break;
            default: throw new InvalidOperationException("Unexpected BaguetteBot operation.");
        }
        return new(raw, null, "completed", NativeMetadata(plan, raw, files));

        Task<JsonElement> Call(HttpMethod method, string path, object? payload = null) => SendJsonAsync(client, key, method, plan.Path + path, payload, ct);
    }

    private static async Task<List<FilePayload>> DownloadsAsync(HttpClient client, string key, Plan plan, CancellationToken ct)
    {
        var files = new List<FilePayload>();
        var remaining = FileLimit;
        foreach (var path in plan.Downloads)
        {
            var file = await FileAsync(client, key, plan.Path + "/files?path=" + Uri.EscapeDataString(path), path, remaining, ct);
            System.Buffers.Text.Base64.IsValid(file.Url.AsSpan(file.Url.IndexOf(',') + 1), out var size);
            remaining -= size;
            files.Add(file);
        }
        return files;
    }

    private static async Task<FilePayload> FileAsync(HttpClient client, string key, string path, string name, int limit, CancellationToken ct)
    {
        using var request = Request(key, HttpMethod.Get, path);
        using var response = await NativeHttp.SendAsync(client, request, ct);
        await response.Content.LoadIntoBufferAsync(limit, ct);
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        if (bytes.Length == 0) throw new IOException("BaguetteBot returned an empty file.");
        var type = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
        return new(name, type, $"data:{type};base64,{Convert.ToBase64String(bytes)}");
    }

    private static object NativeMetadata(Plan plan, JsonElement raw, List<FilePayload> files, JsonElement? live = null, object? events = null) => new
    {
        agent_id = plan.Agent, model_id = plan.Model ?? String(plan.AgentState, "model"), message_id = String(raw, "message_id"), raw,
        agent = plan.AgentState.ValueKind == JsonValueKind.Undefined ? (JsonElement?)null : plan.AgentState, uploads = plan.Uploads,
        files = files.Select(file => new { file.Name, media_type = file.MediaType, file.Url }), live_view = live, events
    };

    private static IEnumerable<JsonElement> Messages(JsonElement raw) => Property(raw, "messages") is { ValueKind: JsonValueKind.Array } array
        ? array.EnumerateArray() : [];

    private static IEnumerable<ResponseMcpCallItem> Activities(Plan plan, JsonElement raw)
    {
        if (plan.Operation != "messages")
            yield return AgentWireMetadata.Activity(Id, $"baguettebot-{Guid.NewGuid():N}", "baguettebot_" + plan.Operation, raw, new { agent_id = plan.Agent });
        foreach (var item in Messages(raw))
            if (String(item, "role") == "tool" && String(item, "id") is { Length: > 0 } id)
            {
                var tool = Property(item, "tool");
                yield return AgentWireMetadata.Activity(Id, id, String(tool, "name") ?? "baguettebot_tool", item,
                    failed: Property(tool, "ok").ValueKind == JsonValueKind.False);
            }
    }

    private static string Blocked(Turn turn) => String(Property(turn.Raw, "agent"), "status_text") ?? "The BaguetteBot agent is blocked.";

    private static ResponseResult Result(AgentResponses writer, Turn turn)
    {
        var result = writer.Result(turn.Status, turn.Metadata);
        if (turn.Status == "failed") result.Error = new() { Code = "baguettebot_blocked", Message = Blocked(turn) };
        return result;
    }
}
