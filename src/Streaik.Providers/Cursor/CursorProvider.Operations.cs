using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Cursor;

internal sealed partial class CursorProvider
{
    private const string Workers = "v0/private-workers";

    private async IAsyncEnumerable<ResponseStreamPart> ExecuteOperationAsync(string operation, Dictionary<string, JsonElement> options,
        CursorHttp api, AgentResponses output, bool stream, [EnumeratorCancellation] CancellationToken ct)
    {
        string Agent() => Option(options, "agentId") ?? throw Required("agentId");
        string Run() => Option(options, "runId") ?? throw Required("runId");
        Dictionary<string, JsonElement> Query(bool required = false) => options.Remove("query", out var value)
            ? Fields(value, "query") : required ? throw Required("query") : [];
        Dictionary<string, JsonElement> Body() => options.Remove("body", out var value) ? Fields(value, "body") : throw Required("body");
        var method = HttpMethod.Get;
        object? body = null;
        bool retry = true;
        var issuance = false;
        string path;
        switch (operation)
        {
            case "createAgent": method = HttpMethod.Post; path = "v1/agents"; body = Body(); break;
            case "listAgents":
                var agentsQuery = Query();
                agentsQuery.TryAdd("includeArchived", Element(false));
                path = "v1/agents" + EncodeQuery(agentsQuery); break;
            case "getAgent": path = AgentPath(Agent()); break;
            case "createRun": method = HttpMethod.Post; path = AgentPath(Agent()) + "/runs"; body = Body(); break;
            case "listRuns": path = AgentPath(Agent()) + "/runs" + EncodeQuery(Query()); break;
            case "getRun": path = RunPath(Agent(), Run()); break;
            case "cancelRun": method = HttpMethod.Post; path = RunPath(Agent(), Run()) + "/cancel"; break;
            case "getUsage": path = AgentPath(Agent()) + "/usage" + EncodeQuery(Query()); break;
            case "listArtifacts": path = AgentPath(Agent()) + "/artifacts" + EncodeQuery(Query()); break;
            case "downloadArtifact": path = AgentPath(Agent()) + "/artifacts/download" + EncodeQuery(Query(true)); break;
            case "archiveAgent": method = HttpMethod.Post; path = AgentPath(Agent()) + "/archive"; break;
            case "unarchiveAgent": method = HttpMethod.Post; path = AgentPath(Agent()) + "/unarchive"; break;
            case "deleteAgent": method = HttpMethod.Delete; path = AgentPath(Agent()); break;
            case "createSubToken": method = HttpMethod.Post; path = "v1/sub-tokens"; body = Body(); issuance = true; break;
            case "getMe": path = "v1/me"; break;
            case "listModels": path = "v1/models"; break;
            case "listRepositories": api.CheckRepositoryLimit(repositoryLimit); path = "v1/repositories"; retry = false; break;
            case "listPrivateWorkers": path = Workers + EncodeQuery(Query()); break;
            case "getPrivateWorkersSummary": path = Workers + "/summary" + EncodeQuery(Query()); break;
            case "getPrivateWorker": path = Workers + "/" + RequiredSegment(Option(options, "workerId") ?? throw Required("workerId")); break;
            case "listWorkerPools": path = Workers + "/pools" + EncodeQuery(Query()); break;
            case "createWorkerPool": method = HttpMethod.Post; path = Workers + "/pools"; body = Body(); break;
            case "deleteWorkerPool": method = HttpMethod.Delete; path = Workers + "/pools" + EncodeQuery(Query(true)); break;
            case "listPendingRequests": path = Workers + "/pending-requests" + EncodeQuery(Query()); break;
            case "claimPendingRequest": method = HttpMethod.Post; path = Workers + "/claim"; body = Body(); break;
            case "createWorkerTokens": method = HttpMethod.Post; path = Workers + "/tokens"; body = Body(); issuance = true; break;
            case "releaseWorkerClaim": method = HttpMethod.Post; path = Workers + "/claims/" + RequiredSegment(Option(options, "claimId") ?? throw Required("claimId")) + "/release"; break;
            case "streamRun": path = RunPath(Agent(), Run()) + "/stream" + EncodeQuery(Query()); break;
            case "streamPendingRequests":
                var query = Query(true);
                if (query.GetValueOrDefault("cursor") is not { ValueKind: JsonValueKind.String } cursor || string.IsNullOrWhiteSpace(cursor.GetString()))
                    throw Required("query.cursor");
                path = Workers + "/pending-requests/stream" + EncodeQuery(query);
                break;
            default: throw new ProviderRequestException("Unknown Cursor operation.", 422);
        }

        var args = Element(new { operation });
        if (operation is "streamRun" or "streamPendingRequests")
        {
            var last = Option(options, "lastEventId");
            var max = Bounded(options, "maxEvents", 1000, 1, 10000);
            var limit = 2 * 1024 * 1024;
            var frames = new List<Frame>();
            await foreach (var frame in api.Stream(path, last, ct))
            {
                var safe = frame with { Data = api.Safe(frame.Data) };
                var length = safe.Data.GetRawText().Length;
                if (length > limit) break;
                limit -= length;
                frames.Add(safe);
                last = frame.Id ?? last;
                if (stream)
                    foreach (var part in output.Tool(Tool($"cursor-event-{output.NextIndex}", "cursor_event", args, Element(safe)))) yield return part;
                if (frame.Event == "done" || frame.Event == "error" && String(frame.Data, "code") == "cursor_expired" || frames.Count >= max) break;
            }
            var summary = new { operation, events = frames, lastEventId = last };
            if (!stream) foreach (var part in output.Tool(Tool("cursor-operation", "cursor_operation", args, Element(summary)))) yield return part;
            yield return output.Finished(summary);
        }
        else
        {
            var raw = await api.Send(method, path, body, ct, retry);
            var safe = api.Safe(raw);
            // An explicitly requested artifact URL is the output of downloadArtifact, not engine metadata.
            if (operation == "downloadArtifact" && String(raw, "url") is { } url)
            {
                _ = PublicMediaDelivery.RequirePublicHttpsUri(url);
                safe = api.Safe(raw, url);
            }
            foreach (var part in output.Tool(Tool("cursor-operation", "cursor_operation", args, issuance ? api.IssuedCredentials(raw)
                : operation == "downloadArtifact" ? api.Safe(raw) : safe))) yield return part;
            yield return output.Finished(issuance ? new { operation } : new { operation, result = safe });
        }
    }

    private static ProviderRequestException Required(string field) => new($"Cursor operation requires {field}.");

    private static string EncodeQuery(Dictionary<string, JsonElement> fields)
    {
        var pairs = fields.SelectMany(field => (field.Value.ValueKind == JsonValueKind.Array ? field.Value.EnumerateArray().ToArray() : [field.Value])
            .Where(value => value.ValueKind != JsonValueKind.Null)
            .Select(value => Escape(field.Key) + "=" + Escape(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()))).ToArray();
        return pairs.Length == 0 ? "" : "?" + string.Join('&', pairs);
    }
}
