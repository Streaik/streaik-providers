using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class AgenticWorkforceMERegistration
{
    public const string Id = "agenticworkforceme";
    public const string ReceiptPrefix = Id + "-run-";
    public const string ReceiptTool = Id + "_run";

    public static IServiceCollection AddAgenticWorkforceME(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, Id, "https://console.agenticworkforce.me/v1/");
        return services.AddProvider<AgenticWorkforceMEProvider>(Id, "X-Tenant-Id");
    }
}

internal sealed class AgenticWorkforceMEProvider(IHttpClientFactory clients, IProviderCredentials credentials, IConfiguration configuration,
    IProviderRequestSettings? requestSettings = null)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider
{
    private const string Id = AgenticWorkforceMERegistration.Id;
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase) { "model", "stream", "agent_id", "x-tenant-id" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 0 } key || ConfiguredTenant() is not { Length: > 0 } configured) yield break;
        var tenant = Tenant(configured);
        using var client = clients.CreateClient(Id);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            var page = await SendAsync(client, HttpMethod.Get, "agents?limit=100" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)), key, tenant, null, ct);
            if (Property(page, "items") is not { ValueKind: JsonValueKind.Array } agents) throw new JsonException("Missing AgenticWorkforceME items.");
            foreach (var agent in agents.EnumerateArray())
            {
                var id = Required(agent, "id");
                if (!ValidSegment(id)) continue;
                foreach (var oneOff in new[] { false, true })
                    yield return new() { Id = id + (oneOff ? "/run" : ""), Name = (String(agent, "name") ?? id) + (oneOff ? " (one-off run)" : ""),
                        Type = "language", OwnedBy = Id, Description = String(agent, "description"), Tags = ["agent"] };
            }
            cursor = String(page, "next_cursor");
            if (cursor is not null && (string.IsNullOrWhiteSpace(cursor) || cursors.Count >= 100 || !cursors.Add(cursor)))
                throw new JsonException("Invalid or repeated AgenticWorkforceME page cursor.");
        } while (cursor is not null);
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        ResponseResult? result = null;
        await foreach (var _ in RunAsync(request, headers, response => result = response, ct)) { }
        return result!;
    }

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => RunAsync(request, headers, _ => { }, ct);

    private async IAsyncEnumerable<ResponseStreamPart> RunAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        Action<ResponseResult> done, [EnumeratorCancellation] CancellationToken ct)
    {
        var route = request.Model?.Split('/') ?? [];
        if (route is not ([_] or [_, "run"]) || !ValidSegment(route[0])) throw new ProviderRequestException("Select an AgenticWorkforceME agent or its /run model.");
        var agent = route[0];
        var oneOff = route.Length == 2;
        if (request.Instructions is not (null or "") || request.Temperature is not (null or 1) || request.TopP is not null
            || request.Input?.Items?.OfType<ResponseInputMessage>().Any(m => m.Role is ResponseRole.System or ResponseRole.Developer) == true)
            throw new ProviderRequestException("AgenticWorkforceME uses the published agent's instructions and generation settings.", 422);
        var body = NativeMediaOptions.Read(Id, request.AdditionalProperties, Reserved);
        if (body.Remove("body", out var nested))
        {
            if (nested.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("AgenticWorkforceME body must be an object.");
            var fields = nested.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
            foreach (var (name, value) in NativeMediaOptions.Read(Id, fields, Reserved)) body[name] = value;
        }
        var tenant = Tenant(Take(body, "tenant_id") ?? headers.FirstOrDefault(h => h.Key.Equals("X-Tenant-Id", StringComparison.OrdinalIgnoreCase)).Value ?? ConfiguredTenant());
        var thread = Take(body, "thread_id");
        var runId = Take(body, "run_id");
        var idempotency = Take(body, "idempotency_key") ?? Guid.NewGuid().ToString("N");
        if (!ValidHeader(idempotency)) throw new ProviderRequestException("Invalid AgenticWorkforceME idempotency key.");
        var createsThread = body.Remove("thread", out var threadOptions);
        if (oneOff && (thread is not null || createsThread)) throw new ProviderRequestException("A one-off run cannot use threads.");
        if (!oneOff && thread is null && runId is null && FindReceipt(request) is { } receipt)
        {
            receipt = Property(receipt, "structuredContent") is { ValueKind: JsonValueKind.Object } content ? content : receipt;
            if (String(receipt, "agent_id") != agent || String(receipt, "tenant_id") != tenant)
                throw new ProviderRequestException("AgenticWorkforceME history belongs to a different agent or tenant.");
            thread = String(receipt, "thread_id");
        }
        if (thread is not null && createsThread) throw new ProviderRequestException("Cannot create a thread while continuing an existing thread.");
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var token = timeout.Token;
        var turn = new AgentResponses(string.Join('/', route), Id);
        var metadata = new Dictionary<string, object?> { ["agent_id"] = agent, ["tenant_id"] = tenant };
        if (runId is null)
        {
            var prompt = AgentResponses.LatestText(request);
            if (oneOff)
            {
                if (!body.ContainsKey("input"))
                {
                    if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("AgenticWorkforceME requires input or a user prompt.");
                    NativeMediaOptions.Set(body, "input", new { text = prompt });
                }
                var submission = await SendAsync(client, HttpMethod.Post, $"agents/{PathSegment(agent)}/runs", key, tenant, body, token, idempotency);
                metadata["submit"] = submission;
                runId = Required(submission, "run_id");
            }
            else
            {
                if (!body.ContainsKey("content") && !string.IsNullOrWhiteSpace(prompt)) NativeMediaOptions.Set(body, "content", prompt);
                if (!body.ContainsKey("content") && !body.ContainsKey("attachment_ids"))
                    throw new ProviderRequestException("AgenticWorkforceME requires content or attachment_ids.");
                if (thread is null)
                {
                    if (request.Input?.Items?.OfType<ResponseInputMessage>().Any(m => m.Role == ResponseRole.Assistant) == true)
                        throw new ProviderRequestException("AgenticWorkforceME history requires a thread receipt or thread_id.");
                    if (createsThread && threadOptions.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("AgenticWorkforceME thread must be an object.");
                    var fields = createsThread ? threadOptions.EnumerateObject().ToDictionary(p => p.Name, p => p.Value) : null;
                    var threadBody = NativeMediaOptions.Read(Id, fields, Reserved);
                    NativeMediaOptions.Set(threadBody, "agent_id", agent);
                    var created = await SendAsync(client, HttpMethod.Post, "threads", key, tenant, threadBody, token);
                    metadata["thread"] = created;
                    thread = Required(created, "id");
                }
                var submission = await SendAsync(client, HttpMethod.Post, $"threads/{PathSegment(thread)}/messages", key, tenant, body, token, idempotency);
                metadata["submit"] = submission;
                runId = Required(submission, "run_id");
            }
        }
        var endpoint = $"runs/{PathSegment(runId)}";
        var detail = await SendAsync(client, HttpMethod.Get, endpoint, key, tenant, null, token);
        var status = Status(detail);
        metadata["run_id"] = runId;
        metadata["thread_id"] = thread;
        yield return turn.Created();
        yield return turn.InProgress(metadata);
        var events = new List<JsonElement>();
        var eventBytes = 0;
        var text = new StringBuilder();
        var reasoning = new StringBuilder();
        int? textIndex = null;
        if (status is "queued" or "running")
        {
            using var upstream = Message(HttpMethod.Get, endpoint + "/events?since=-1", key, tenant, null);
            upstream.Headers.Accept.ParseAdd("text/event-stream");
            using var response = await NativeHttp.SendAsync(client, upstream, token);
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            await foreach (var frame in SseParser.Create(stream).EnumerateAsync(token))
            {
                if (string.IsNullOrWhiteSpace(frame.Data)) continue;
                var raw = JsonSerializer.Deserialize<JsonElement>(frame.Data);
                if (raw.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid AgenticWorkforceME event.");
                var type = String(raw, "type") ?? frame.EventType;
                if (type == "heartbeat") continue;
                if ((eventBytes += frame.Data.Length) > 4_000_000) throw new IOException("AgenticWorkforceME event limit exceeded.");
                events.Add(NativeMediaOptions.SafeResult(raw, key));
                if (type == "llm.delta" && String(events[^1], "text") is { Length: > 0 } delta)
                {
                    if (textIndex is null)
                    {
                        textIndex = turn.NextIndex;
                        foreach (var part in turn.StartText()) yield return part;
                    }
                    text.Append(delta);
                    yield return turn.TextDelta(textIndex.Value, delta);
                }
                if (type == "llm.thinking" && String(events[^1], "text") is { } thinking)
                {
                    if (Property(raw, "replace").ValueKind == JsonValueKind.True) reasoning.Clear();
                    reasoning.Append(thinking);
                }
                if (type is "run.completed" or "run.failed" or "run.waiting") break;
            }
            detail = await SendAsync(client, HttpMethod.Get, endpoint, key, tenant, null, token);
            status = Status(detail);
        }
        if (status is "queued" or "running") throw new IOException("AgenticWorkforceME events ended before the run stopped.");
        var run = Property(detail, "run");
        var output = Property(run, "output");
        var final = output.ValueKind == JsonValueKind.String ? output.GetString() : String(output, "text");
        if (textIndex is { } index)
        {
            if (final?.StartsWith(text.ToString(), StringComparison.Ordinal) == true && final.Length > text.Length)
                yield return turn.TextDelta(index, final[text.Length..]);
            foreach (var part in turn.EndText(index, final ?? text.ToString())) yield return part;
        }
        else if (final is { Length: > 0 }) foreach (var part in turn.Text(final)) yield return part;
        if (reasoning.Length > 0)
        {
            var reasoningIndex = turn.NextIndex;
            yield return turn.StartReasoning();
            yield return turn.ReasoningDelta(reasoningIndex, reasoning.ToString());
            foreach (var part in turn.EndReasoning(reasoningIndex, reasoning.ToString())) yield return part;
        }
        metadata["thread_id"] = thread;
        metadata["result"] = detail;
        metadata["events"] = events;
        var receiptId = AgenticWorkforceMERegistration.ReceiptPrefix + runId;
        var finalReceipt = new { agent_id = agent, tenant_id = tenant, thread_id = thread, run_id = runId };
        foreach (var part in turn.Tool(new ResponseMcpCallItem { Id = receiptId, Name = AgenticWorkforceMERegistration.ReceiptTool,
            ServerLabel = Id, Arguments = "{}", Status = "completed", Output = JsonSerializer.SerializeToElement(new { structuredContent = finalReceipt }, Json) })) yield return part;
        var input = Count(run, "tokens_in");
        var completion = Count(run, "tokens_out");
        var usage = input is null && completion is null ? null : new ResponseUsage { InputTokens = input, OutputTokens = completion, TotalTokens = input + completion };
        var result = turn.Result(status switch { "succeeded" => "completed", "waiting_approval" => "incomplete", _ => "failed" }, metadata, usage);
        if (result.Status == "failed") result.Error = new() { Code = "agenticworkforceme_run_failed", Message = String(run, "error") ?? $"AgenticWorkforceME run {status}." };
        done(result);
        yield return result.Status switch { "completed" => turn.Finished(metadata, usage), "incomplete" => turn.Incomplete(result), _ => turn.Failed(result) };

        string Status(JsonElement response)
        {
            var record = Property(response, "run");
            if (String(record, "agent_id") is { } remoteAgent && remoteAgent != agent)
                throw new ProviderRequestException("AgenticWorkforceME run belongs to a different agent.");
            if (String(record, "thread_id") is { } remoteThread)
            {
                if (oneOff || thread is not null && thread != remoteThread)
                    throw new ProviderRequestException("AgenticWorkforceME run belongs to a different thread.");
                thread = remoteThread;
            }
            var value = String(record, "status");
            return value is "queued" or "running" or "waiting_approval" or "succeeded" or "failed" or "cancelled" or "expired"
                ? value : throw new JsonException("Unknown AgenticWorkforceME run status.");
        }
    }

    private string? ConfiguredTenant() => requestSettings?.Require(Id, "TenantId")
        ?? configuration[$"Providers:{Id}:TenantId"] ?? configuration["AGENTICWORKFORCEME_TENANT_ID"];

    private static JsonElement? FindReceipt(ResponseRequest request)
    {
        const string prefix = AgenticWorkforceMERegistration.ReceiptPrefix;
        foreach (var item in (request.Input?.Items ?? []).Reverse())
        {
            if (item is ResponseMcpCallItem { Id: { } id, Name: AgenticWorkforceMERegistration.ReceiptTool, ServerLabel: Id, Output: { } raw }
                && id.StartsWith(prefix, StringComparison.Ordinal)) return raw;
            if (item is ResponseFunctionCallOutputItem { CallId: { } callId, Output: { } output } && callId.StartsWith(prefix, StringComparison.Ordinal))
                return JsonSerializer.Deserialize<JsonElement>(output);
        }
        return null;
    }
    private static string Tenant(string? tenant) => tenant is not null && ValidHeader(tenant) ? tenant
        : throw new ProviderRequestException("AgenticWorkforceME requires a configured TenantId or native tenant_id.");
    private static bool ValidHeader(string value) => value.Length is > 0 and <= 256 && value.All(c => c is >= '!' and <= '~');
    private static bool ValidSegment(string value) => value.Length is > 0 and <= 256 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
    private static string PathSegment(string value) => ValidSegment(value) ? value : throw new ProviderRequestException("Invalid AgenticWorkforceME resource ID.");
    private static string? Take(Dictionary<string, JsonElement> body, string field) => !body.Remove(field, out var value) ? null
        : value.ValueKind == JsonValueKind.String ? value.GetString() : throw new ProviderRequestException($"AgenticWorkforceME {field} must be a string.");
    private static string Required(JsonElement raw, string name) => String(raw, name) is { Length: > 0 } value ? value : throw new JsonException($"Missing AgenticWorkforceME {name}.");
    private static int? Count(JsonElement raw, string name) => Property(raw, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var count) && count >= 0 ? count : null;

    private static HttpRequestMessage Message(HttpMethod method, string path, string key, string tenant, object? body, string? idempotency = null)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new("Bearer", key);
        request.Headers.Add("X-Tenant-Id", tenant);
        if (idempotency is not null) request.Headers.Add("Idempotency-Key", idempotency);
        if (body is not null) request.Content = JsonContent.Create(body, options: Json);
        return request;
    }

    private static async Task<JsonElement> SendAsync(HttpClient client, HttpMethod method, string path, string key, string tenant, object? body,
        CancellationToken ct, string? idempotency = null)
    {
        using var request = Message(method, path, key, tenant, body, idempotency);
        using var response = await NativeHttp.SendAsync(client, request, ct);
        return NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
    }
}
