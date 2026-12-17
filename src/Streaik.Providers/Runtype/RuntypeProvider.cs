using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Runtype;

public static class RuntypeProviderRegistration
{
    public static IServiceCollection AddRuntype(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, RuntypeProvider.Id, (_, client) =>
        {
            client.BaseAddress = RuntypeProvider.ApiRoot;
            client.Timeout = Timeout.InfiniteTimeSpan;
        });
        PublicMediaDelivery.AddClient(services, RuntypeProvider.Assets);
        return services.AddProvider<RuntypeProvider>(RuntypeProvider.Id, "Prefer", "Idempotency-Key", "x-runtype-concurrency", "x-runtype-coalesce");
    }
}

internal sealed partial class RuntypeProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "runtype";
    internal const string Assets = "runtype-assets";
    internal const string ReceiptPrefix = "runtype-execution-";
    internal const string ReceiptTool = "runtype_execution";
    internal static readonly Uri ApiRoot = new("https://api.runtype.com/");
    private static readonly string[] AgentFields = ["limit", "cursor", "includeCount", "search", "agentType", "managedInCode", "model", "view"];
    private static readonly string[] RunFields = ["agentId", "flowId", "conversationId", "surfaceId", "surfaceType", "recordId",
        "batchExecutionId", "parentExecutionId", "rootExecutionId", "includeChildren", "executionId", "source", "status", "traffic",
        "signal", "from", "to", "view", "overlay", "limit", "cursor", "includeCount"];
    private static readonly string[] ExecutionHeaders = ["Prefer", "Idempotency-Key", "x-runtype-concurrency", "x-runtype-coalesce"];
    private static readonly HashSet<string> BodyControls = new(StringComparer.OrdinalIgnoreCase)
        { "messages", "history", "conversationId", "stream", "streamResponse", "clientTools", "resumeFrom", "secrets", "toolOutputs",
            "model", "agentId", "authorization", "api_key", "apiKey" };

    private enum Operation { Agents, Runs, Execute, Status, Detail, Cancel, Events, ConversationEvents }
    private readonly record struct Route(Operation Operation, string? Agent = null)
    {
        public string AgentPath => "v1/agents/" + Uri.EscapeDataString(Agent!);
    }
    private readonly record struct Reply(JsonElement Raw, int Status, Dictionary<string, string> Headers);

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        yield return Model("agents", "List Runtype agents");
        yield return Model("runs", "List Runtype runs");
        yield return Model("executions/status", "Read Runtype execution status");
        var agents = new HashSet<string>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            var page = await ReadAsync(HttpMethod.Get, "v1/agents?limit=100" + QueryValue("cursor", cursor, "&"), ct);
            foreach (var row in Array(Property(page.Raw, "data")))
            {
                var id = String(row, "id");
                if (!ValidAgent(id) || !agents.Add(id!)) continue;
                var name = String(row, "name") ?? id!;
                var prefix = $"agents/{id}";
                yield return Model(prefix, name, String(row, "description"),
                    DateTimeOffset.TryParse(String(row, "createdAt"), out var created) ? created.ToUnixTimeSeconds() : null);
                yield return Model(prefix + "/runs", $"List runs for {name}");
                yield return Model(prefix + "/execution", $"Read execution for {name}");
                yield return Model(prefix + "/execution/cancel", $"Cancel execution for {name}");
                yield return Model(prefix + "/events", $"Replay execution events for {name}");
                yield return Model(prefix + "/execution/events", $"Replay execution events for {name}");
                yield return Model(prefix + "/conversations/events", $"List conversation events for {name}");
            }
            var pagination = Property(page.Raw, "pagination");
            cursor = Property(pagination, "hasMore").ValueKind == JsonValueKind.True ? String(pagination, "nextCursor") : null;
        } while (!string.IsNullOrEmpty(cursor) && cursors.Add(cursor));
    }

    private static Model Model(string id, string name, string? description = null, long? created = null) => new()
        { Id = id, Name = name, Type = "language", OwnedBy = "Runtype", Description = description ?? name, Created = created, Tags = ["agent"] };

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var route = Parse(request.Model);
        var options = AgentWireMetadata.ScopedOptions(request, Id, NoReservedOptions);
        if (route.Operation == Operation.Events) throw new ProviderRequestException("Runtype event replay requires streaming.", 422);
        return await CompleteAsync(request, route, options, headers, ct);
    }

    private async Task<ResponseResult> CompleteAsync(ResponseRequest request, Route route, Dictionary<string, JsonElement> options,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        Reply reply;
        string tool;
        string? execution = null;
        switch (route.Operation)
        {
            case Operation.Execute:
                using (var http = ExecuteRequest(request, route, options, headers, false))
                using (var client = clients.CreateClient(Id))
                using (var upstream = await NativeHttp.SendAsync(client, http, ct))
                    reply = await ReadAsync(upstream, ct);
                return Result(request.Model!, route, reply, ReceiptTool);
            case Operation.Agents:
                tool = "list_runtype_agents";
                reply = await ReadAsync(HttpMethod.Get, "v1/agents" + Query(options, AgentFields), ct);
                break;
            case Operation.Runs:
                tool = "list_runtype_runs";
                if (route.Agent is { } agent) options["agentId"] = JsonSerializer.SerializeToElement(agent);
                reply = await ReadAsync(HttpMethod.Get, "v1/runs" + Query(options, RunFields, repeatArrays: true), ct);
                break;
            case Operation.ConversationEvents:
                tool = "list_runtype_conversation_events";
                var conversation = RequireReference(request, route, options, "conversationId");
                reply = await ReadAsync(HttpMethod.Get, route.AgentPath + $"/conversations/{Uri.EscapeDataString(conversation)}/events"
                    + Query(options, ["limit", "after"]), ct);
                break;
            default:
                execution = RequireReference(request, route, options, "executionId");
                var segment = Uri.EscapeDataString(execution);
                var path = route.Operation == Operation.Status ? StatusPath(request, route, options, segment)
                    : route.AgentPath + "/executions/" + segment;
                if (route.Operation == Operation.Cancel)
                    path += "/cancel" + QueryValue("conversationId", Reference(request, route, options, "conversationId"));
                tool = route.Operation switch
                {
                    Operation.Status => "get_runtype_execution_status", Operation.Cancel => "cancel_runtype_execution",
                    _ => "get_runtype_execution"
                };
                reply = await ReadAsync(route.Operation == Operation.Cancel ? HttpMethod.Post : HttpMethod.Get, path, ct);
                break;
        }
        return Result(request.Model!, route, reply, tool, execution);
    }

    private static Route Parse(string? model) => (model ?? "").Split('/') switch
    {
        ["agents"] => new(Operation.Agents), ["runs"] => new(Operation.Runs), ["executions", "status"] => new(Operation.Status),
        ["agents", var id] when ValidAgent(id) => new(Operation.Execute, id),
        ["agents", var id, "runs"] when ValidAgent(id) => new(Operation.Runs, id),
        ["agents", var id, "execution"] when ValidAgent(id) => new(Operation.Detail, id),
        ["agents", var id, "execution", "cancel"] when ValidAgent(id) => new(Operation.Cancel, id),
        ["agents", var id, "events"] when ValidAgent(id) => new(Operation.Events, id),
        ["agents", var id, "execution", "events"] when ValidAgent(id) => new(Operation.Events, id),
        ["agents", var id, "conversations", "events"] when ValidAgent(id) => new(Operation.ConversationEvents, id),
        _ => throw new ProviderRequestException("Select a supported Runtype model or operation.", 422)
    };

    private static bool ValidAgent(string? value) => ValidSegment(value) && value is not ("execution" or "events") && !value!.Contains('/');
    private static bool ValidSegment(string? value) => !string.IsNullOrWhiteSpace(value) && value is not ("." or "..") && !value.Any(char.IsControl);

    private static string RequireReference(ResponseRequest request, Route route, Dictionary<string, JsonElement> options, string name)
        => Reference(request, route, options, name) is { } value && ValidSegment(value) ? value
            : throw new ProviderRequestException($"Runtype requires {name} in its provider options or a previous execution receipt.", 422);

    private static string? Reference(ResponseRequest request, Route route, Dictionary<string, JsonElement> options, string name)
    {
        if (Option(options, name) is { } value) return value;
        var receipt = AgentWireMetadata.Receipt(request, Id, ReceiptTool, ReceiptPrefix, name);
        return route.Agent is null || String(receipt, "agentId") == route.Agent ? String(receipt, name) : null;
    }

    private static string StatusPath(ResponseRequest request, Route route, Dictionary<string, JsonElement> options, string segment)
    {
        var statusUrl = Reference(request, route, options, "statusUrl");
        if (string.IsNullOrWhiteSpace(statusUrl)) return $"v1/executions/{segment}/status";
        if (!Uri.TryCreate(ApiRoot, statusUrl, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.Host != ApiRoot.Host
            || uri.Port != ApiRoot.Port || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            throw new ProviderRequestException("Runtype statusUrl must use its HTTPS API origin.", 422);
        return uri.AbsoluteUri;
    }

    private static string? Option(Dictionary<string, JsonElement> options, string key)
        => options.GetValueOrDefault(key) is { ValueKind: JsonValueKind.String } element ? element.GetString() : null;

    private static string QueryValue(string name, string? value, string separator = "?")
        => value is null ? "" : separator + name + "=" + Uri.EscapeDataString(value);

    private static string Query(Dictionary<string, JsonElement> options, IEnumerable<string> keys, bool repeatArrays = false)
    {
        var query = new List<string>();
        foreach (var key in keys)
        {
            var value = options.GetValueOrDefault(key);
            if (repeatArrays && value.ValueKind == JsonValueKind.Array)
                foreach (var item in value.EnumerateArray()) Add(item);
            else Add(value);

            void Add(JsonElement item)
            {
                if (item.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                    query.Add(key + "=" + Uri.EscapeDataString(item.ValueKind == JsonValueKind.String ? item.GetString()! : item.GetRawText()));
            }
        }
        return query.Count > 0 ? "?" + string.Join('&', query) : "";
    }

    private HttpRequestMessage Request(HttpMethod method, string path, bool stream = false)
    {
        var key = RequiredKey(credentials, Id);
        var request = new HttpRequestMessage(method, path);
        NativeHttp.Bearer(key)(request.Headers);
        request.Headers.Accept.ParseAdd(stream ? "text/event-stream" : "application/json");
        return request;
    }

    private async Task<Reply> ReadAsync(HttpMethod method, string path, CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        using var request = Request(method, path);
        using var upstream = await NativeHttp.SendAsync(client, request, ct);
        return await ReadAsync(upstream, ct);
    }

    private static async Task<Reply> ReadAsync(HttpResponseMessage upstream, CancellationToken ct)
        => new(await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct), (int)upstream.StatusCode, NativeHttp.SafeResponseMetadataHeaders(upstream));

    private JsonElement Safe(JsonElement raw) => NativeMediaOptions.SafeResult(AgentWireMetadata.Safe(raw), RequiredKey(credentials, Id));

    private ResponseResult Result(string model, Route route, Reply reply, string tool, string? requestedExecution = null)
    {
        var raw = Safe(reply.Raw);
        var wire = new AgentResponses(model, Id);
        var status = String(raw, "status");
        if (route.Operation == Operation.Execute)
            wire.Add(Identity(route.Agent!, raw));
        else
            wire.Add(AgentWireMetadata.Activity(Id, $"runtype-operation-{Guid.NewGuid():N}", tool, raw,
                requestedExecution is null ? null : new { executionId = requestedExecution }));
        if (ResultText(raw, route.Operation == Operation.Execute) is { Length: > 0 } text) wire.Add(wire.Message(text));
        var metadata = new { raw, httpStatus = reply.Status, reply.Headers };
        var failed = route.Operation == Operation.Execute && (Failed(status) || Property(raw, "success").ValueKind == JsonValueKind.False);
        var result = wire.Result(failed ? "failed" : route.Operation == Operation.Execute && (reply.Status == (int)HttpStatusCode.Accepted || status == "queued")
            ? "queued" : status == "running" && route.Operation == Operation.Execute ? "in_progress" : "completed", metadata, Usage(raw));
        if (failed) result.Error = new() { Code = "runtype_execution_failed", Message = String(raw, "error") ?? "Runtype execution failed." };
        return result;
    }

    private static string? ResultText(JsonElement raw, bool execute = true)
    {
        foreach (var name in execute ? new[] { "result", "finalOutput", "output" } : new[] { "finalOutput", "result" })
        {
            var item = Property(raw, name);
            if (item.ValueKind == JsonValueKind.String) return item.GetString();
            if (execute && (String(item, "finalOutput") ?? String(item, "text")) is { } text) return text;
        }
        return null;
    }

    private static bool Failed(string? status) => status is "failed" or "error" or "cancelled" or "canceled";

    private static ResponseMcpCallItem Identity(string agent, JsonElement raw, string? fallback = null)
    {
        var executionId = String(raw, "executionId") ?? String(raw, "agentExecutionId") ?? fallback;
        var output = JsonSerializer.SerializeToElement(new { agentId = agent, executionId, conversationId = String(raw, "conversationId"),
            status = String(raw, "status"), statusUrl = String(raw, "statusUrl"), raw }, Json);
        return AgentWireMetadata.Activity(Id, ReceiptPrefix + (executionId ?? Guid.NewGuid().ToString("N")), ReceiptTool, output);
    }

    private static ResponseUsage? Usage(JsonElement raw)
    {
        var tokens = Property(raw, "totalTokens");
        if (tokens.ValueKind != JsonValueKind.Object) tokens = Property(raw, "tokens");
        if (tokens.ValueKind != JsonValueKind.Object) tokens = Property(raw, "usage");
        if (tokens.ValueKind != JsonValueKind.Object) tokens = Property(Property(raw, "result"), "totalTokens");
        var input = Int(tokens, "input") ?? Int(tokens, "inputTokens");
        var output = Int(tokens, "output") ?? Int(tokens, "outputTokens");
        var total = Int(raw, "totalTokensUsed") ?? Int(tokens, "totalTokens");
        if (total is null && (input.HasValue || output.HasValue) && (long)input.GetValueOrDefault() + output.GetValueOrDefault() <= int.MaxValue)
            total = input.GetValueOrDefault() + output.GetValueOrDefault();
        return input.HasValue || output.HasValue || total.HasValue ? new() { InputTokens = input, OutputTokens = output,
            TotalTokens = total, Raw = tokens.ValueKind == JsonValueKind.Object ? tokens : null } : null;

        static int? Int(JsonElement obj, string name) => Property(obj, name) is { ValueKind: JsonValueKind.Number } token
            && token.TryGetInt32(out var count) && count >= 0 ? count : null;
    }
}
