using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class NimblesiteRegistration
{
    public static IServiceCollection AddNimblesite(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, NimblesiteProvider.Id, "https://api.nimblesite.ai/");
        return services.AddProvider<NimblesiteProvider>(NimblesiteProvider.Id);
    }
}

internal sealed partial class NimblesiteProvider(IHttpClientFactory clients, IProviderCredentials credentials, ISessionAgentReceipts? protection = null)
    : SessionAgentWire(Id, "Nimblesite", SessionTool, ReceiptPrefix, clients, credentials, protection)
{
    internal const string Id = "nimblesite";
    internal const string SessionTool = "nimblesite_session";
    internal const string ReceiptPrefix = "nimblesite-session-";
    private const string Configs = "api/v1/configs";
    private const int PromptId = 3;

    protected override bool SupportsClientTools => true;
    protected override bool IsSessionModel(string model) => Identifier(model);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredKey() is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = Client();
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, Configs, NimblesiteAcp.Authenticate(key), ct);
        if (Property(catalog, "configs") is not { ValueKind: JsonValueKind.Array } configs)
            throw new JsonException("Missing Nimblesite configurations.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var config in configs.EnumerateArray())
        {
            if (String(config, "id") is not { } configId || !Identifier(configId) || !seen.Add(configId)) continue;
            var model = Property(config, "model_config");
            yield return new() { Id = configId, Name = Redact(String(config, "name") ?? configId, key), OwnedBy = Id, Type = "language", Tags = ["agent"],
                MaxTokens = Count(model, "max_tokens"), ContextWindow = Count(model, "num_ctx") };
        }
    }

    public override async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var model = request.Model!;
        var key = Key();
        var (previous, user, approvals) = ReadTurn(request);
        if (approvals.Length != 0) throw new ProviderRequestException("Nimblesite ACP does not accept MCP approvals.", 422);
        var allowed = DeclaredTools(request);
        var opts = Options(request);
        using var client = Client();
        var transport = new NimblesiteAcp(client, "api/v1/acp/" + Uri.EscapeDataString(model), key);
        string session;
        object message;
        if (previous is { Active: true, State: { } state })
        {
            if (user is not null || request.Input?.Text is not null)
                throw new ProviderRequestException("Return the pending Nimblesite tool results before sending a new prompt.", 409);
            var pending = state.Deserialize<Pending>(Json) ?? throw new JsonException("Missing Nimblesite client tool state.");
            var results = ReadToolResults(request, previous.Item, pending.Calls);
            session = previous.Session;
            allowed = pending.Allowed;
            transport.Reattach(pending.Connection, pending.Cookies);
            message = new { jsonrpc = "2.0", id = pending.Request, result = new { results } };
        }
        else
        {
            var prompt = Prompt(user, request.Input?.Text);
            if (prompt.Length == 0) throw new ProviderRequestException("Nimblesite requires a new text prompt.", 422);
            var config = await NativeHttp.GetAsync<JsonElement>(client, Configs + "/" + Uri.EscapeDataString(model), NimblesiteAcp.Authenticate(key), ct);
            if (String(config, "id") != model) throw new JsonException("Nimblesite returned a different configuration.");
            var init = await transport.CallAsync(1, "initialize", new { protocolVersion = 1,
                clientCapabilities = new { _meta = new { nap = new { clientTools = allowed.Length > 0 } } },
                clientInfo = new { name = "streaik", version = "1" } }, ct);
            if (Count(init, "protocolVersion") != 1) throw new ProviderRequestException("Unsupported Nimblesite ACP protocol version.", 502);
            if (previous is null)
            {
                var created = await transport.CallAsync(2, "session/new", new { cwd = "/", mcpServers = System.Array.Empty<object>() }, ct);
                session = String(created, "sessionId") is { } id && Identifier(id) ? id : throw new JsonException("Missing Nimblesite session ID.");
            }
            else
            {
                session = previous.Session;
                var caps = Property(init, "agentCapabilities");
                var method = Property(Property(caps, "sessionCapabilities"), "resume").ValueKind is JsonValueKind.Object or JsonValueKind.True
                    ? "session/resume" : Property(caps, "loadSession").ValueKind == JsonValueKind.True ? "session/load" : null;
                if (method is not null)
                    _ = await transport.CallAsync(2, method, new { sessionId = session, cwd = "/", mcpServers = System.Array.Empty<object>() }, ct);
            }
            opts.Remove("sessionId");
            opts.Remove("prompt");
            opts["sessionId"] = Element(session);
            opts["prompt"] = Element(prompt);
            ApplyManifest(opts, String(config, "tool_contract_sha256"));
            message = NimblesiteAcp.Request(PromptId, "session/prompt", opts);
        }

        var output = new TurnOutput(model, key);
        await foreach (var rpc in transport.ExchangeAsync(message, session, ct))
        {
            if (NimblesiteAcp.IsReply(rpc, PromptId))
            {
                JsonElement result = default;
                ProviderRequestException? failure = null;
                try { result = NimblesiteAcp.Result(rpc, key); }
                catch (ProviderRequestException ex) when (output.Started) { failure = ex; }
                foreach (var part in output.Begin()) yield return part;
                foreach (var part in output.End()) yield return part;
                if (failure is not null)
                {
                    yield return output.Wire.Failed(output.Metadata(session, Safe(rpc, key), "error"), failure.Message);
                    yield break;
                }
                var stop = String(result, "stopReason") ?? throw new JsonException("Missing Nimblesite ACP stop reason.");
                var receipt = Receipt(session, null, false, model: model).Item;
                foreach (var part in output.Wire.Tool(receipt)) yield return part;
                yield return output.Finish(session, Safe(result, key), stop);
                yield break;
            }

            var method = String(rpc, "method");
            var parameters = Property(rpc, "params");
            if (method == "session/update" && String(parameters, "sessionId") == session)
            {
                foreach (var part in output.Update(Property(parameters, "update"))) yield return part;
            }
            else if (method == "_nap/client_tools" && String(parameters, "sessionId") == session)
            {
                var callback = Property(rpc, "id");
                if (transport.Connection is not { } connection || callback.ValueKind is not (JsonValueKind.String or JsonValueKind.Number))
                    throw new ProviderRequestException("Nimblesite did not provide a resumable ACP connection for client tools.", 502);
                var calls = ClientCalls(parameters, allowed, key);
                var pending = Element(new Pending(connection, transport.Cookies, callback, calls.Select(call => call.CallId!).ToArray(), allowed));
                if (Encoding.UTF8.GetByteCount(pending.GetRawText()) > 4400)
                    throw new ProviderRequestException("Nimblesite client tool batch exceeds the continuation size limit.", 502);
                var receipt = Receipt(session, null, true, model: model, state: pending).Item;
                foreach (var part in output.Begin()) yield return part;
                foreach (var part in output.End()) yield return part;
                foreach (var part in output.Wire.Tool(receipt)) yield return part;
                foreach (var call in calls)
                    foreach (var part in output.Wire.Function(call)) yield return part;
                yield return output.Wire.Finished(output.Metadata(session, Safe(parameters, key), "client_tools"));
                yield break;
            }
            else if (method is not null && Property(rpc, "id").ValueKind is JsonValueKind.Number or JsonValueKind.String)
                throw new ProviderRequestException("Nimblesite requested an unsupported ACP client operation.", 422);
        }
        throw new IOException("Nimblesite closed the ACP stream before completing the prompt.");
    }

    private static string[] DeclaredTools(ResponseRequest request)
    {
        var choice = request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } element ? element.GetString() : request.ToolChoice as string;
        if (request.ToolChoice is not null && choice is not ("auto" or "none"))
            throw new ProviderRequestException("Nimblesite uses the selected configuration's tool choice.", 422);
        if (choice == "none") return [];
        return (request.Tools ?? []).Select(tool => tool.Type == "function" && tool.Extra?.GetValueOrDefault("name") is { ValueKind: JsonValueKind.String } name
                && name.GetString() is { Length: > 0 and <= 128 } value ? value
                : throw new ProviderRequestException("Nimblesite client tools must be named function tools already defined on the configuration.", 422))
            .Distinct(StringComparer.Ordinal).ToArray();
    }

    private static object[] Prompt(ResponseInputMessage? user, string? plain)
        => user?.Content.Text is { } text ? Text(text) : user?.Content.Parts is { } parts
            ? parts.Select(part => part is InputTextPart t ? (object)new { type = "text", text = t.Text }
                : throw new ProviderRequestException("Nimblesite ACP accepts text prompts only.", 422)).ToArray() : Text(plain);

    private static object[] Text(string? text) => string.IsNullOrWhiteSpace(text) ? [] : [new { type = "text", text }];

    private static void ApplyManifest(Dictionary<string, JsonElement> opts, string? hash)
    {
        if (opts.TryGetValue("_meta", out var supplied) && supplied.ValueKind != JsonValueKind.Object)
            throw new ProviderRequestException("Nimblesite _meta must be an object.", 422);
        var metadata = JsonObject.Create(supplied.ValueKind == JsonValueKind.Object ? supplied : Element(new { }))!;
        if (metadata["nap"] is { } nap && nap is not JsonObject) throw new ProviderRequestException("Nimblesite _meta.nap must be an object.", 422);
        if (hash is not null)
        {
            var native = (JsonObject?)metadata["nap"];
            if (native is null) { native = new(); metadata["nap"] = native; }
            if (!native.ContainsKey("toolManifestSha256")) native["toolManifestSha256"] = hash;
        }
        if (metadata.Count != 0) opts["_meta"] = Element(metadata);
    }

    private static ResponseFunctionCallItem[] ClientCalls(JsonElement parameters, string[] allowed, string key)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var calls = Array(Property(parameters, "toolCalls")).Select(call =>
        {
            var name = String(Nap(call), "toolName");
            var id = String(call, "toolCallId");
            if (name is null || !allowed.Contains(name, StringComparer.Ordinal) || name.Contains(key, StringComparison.Ordinal))
                throw new ProviderRequestException("Nimblesite requested an undeclared client tool.", 422);
            if (id is not { Length: > 0 and <= 200 } || !seen.Add(id) || id.Contains(key, StringComparison.Ordinal))
                throw new JsonException("Invalid Nimblesite client tool call ID.");
            var input = Property(call, "rawInput");
            return new ResponseFunctionCallItem { Id = "fc_" + Guid.NewGuid().ToString("N"), CallId = id, Name = name, Status = "completed",
                Arguments = input.ValueKind == JsonValueKind.Undefined ? "{}" : Safe(input, key).GetRawText() };
        }).ToArray();
        return calls.Length == 0 ? throw new JsonException("Nimblesite returned an empty client tool batch.") : calls;
    }

    private static object[] ReadToolResults(ResponseRequest request, string receipt, string[] calls)
    {
        var outputs = (request.Input?.Items ?? []).SkipWhile(item => item is not ResponseMcpCallItem call || call.Id != receipt).Skip(1)
            .OfType<ResponseFunctionCallOutputItem>().ToArray();
        if (outputs.Length != calls.Length || outputs.Select(output => output.CallId).Distinct(StringComparer.Ordinal).Count() != calls.Length
            || outputs.Any(output => output.CallId is null || !calls.Contains(output.CallId, StringComparer.Ordinal)
                || output.Status is not (null or "completed" or "failed")))
            throw new ProviderRequestException("Return exactly one result per pending Nimblesite client tool call.", 422);
        return calls.Select(id =>
        {
            var item = outputs.Single(output => output.CallId == id);
            return (object)new { toolCallId = id, status = item.Status == "failed" ? "failed" : "completed",
                rawOutput = item.StructuredOutput ?? Element(item.Output) };
        }).ToArray();
    }

    private static JsonElement Nap(JsonElement item) => Property(Property(item, "_meta"), "nap");
    private static int? Count(JsonElement item, string field) => Property(item, field) is { ValueKind: JsonValueKind.Number } number
        && number.TryGetInt32(out var count) && count >= 0 ? count : null;

    private sealed record Pending(string Connection, string[] Cookies, JsonElement Request, string[] Calls, string[] Allowed);
}
