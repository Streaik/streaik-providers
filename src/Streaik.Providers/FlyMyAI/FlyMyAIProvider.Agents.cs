using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.FlyMyAI;

internal sealed partial class FlyMyAIProvider
{
    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in RunAsync(request, headers, false, ct))
        {
            if (part is ResponseCompleted completed) return completed.Response;
            if (part is ResponseFailed failed) return failed.Response;
        }
        throw new IOException("FlyMyAI did not return an execution result.");
    }

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => RunAsync(request, headers, true, ct);

    private async IAsyncEnumerable<ResponseStreamPart> RunAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        bool stream, [EnumeratorCancellation] CancellationToken ct)
    {
        var model = request.Model ?? "";
        var target = Target(model);
        var options = AgentResponses.Options(request, Id);
        var resume = StringOption(options, "execution_id");
        if (options.ContainsKey("execution_id") && !ExecutionId(resume))
            throw new ProviderRequestException("Provide one valid FlyMyAI execution ID to resume.");
        var key = ApiKey();
        using var client = CreateClient(Backend);
        JsonElement run;
        if (resume is not null)
        {
            if (!ExecutionId(resume) || options.ContainsKey("variables"))
                throw new ProviderRequestException("Resume a FlyMyAI execution by ID without submitting variables.");
            run = await ReadExecutionAsync(client, key, resume, ct);
        }
        else
        {
            var idempotency = headers.FirstOrDefault(pair => pair.Key.Equals("Idempotency-Key", StringComparison.OrdinalIgnoreCase)).Value;
            if (idempotency is not { Length: > 0 and <= 255 } || idempotency[0] == ' ' || idempotency[^1] == ' '
                || idempotency.Any(c => c is < ' ' or > '~'))
                throw new ProviderRequestException("FlyMyAI starts require a caller-owned Idempotency-Key (1–255 printable ASCII characters without edge spaces).");
            var variables = options.GetValueOrDefault("variables");
            if (variables.ValueKind == JsonValueKind.Undefined) variables = JsonSerializer.SerializeToElement(new { });
            if (variables.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("FlyMyAI variables must be a JSON object.");

            var message = AgentResponses.LatestText(request);
            var body = new Dictionary<string, object> { ["variables"] = variables };
            if (!string.IsNullOrEmpty(message))
            {
                if (!target.Live) throw new ProviderRequestException("Supply FlyMyAI compilation input as variables.");
                body["message"] = message;
            }
            // The upstream owns idempotency. Never generate a key, retry a start, or change the target on replay.
            run = await NativeHttp.PostAsync<object, JsonElement>(client, target.Path, body, AgentAuth(key),
                new Dictionary<string, string> { ["Idempotency-Key"] = idempotency }, Json, ct);
        }

        var id = RunId(run);
        if (!ExecutionId(id) || id!.Contains(key, StringComparison.Ordinal) || resume is not null && id != resume)
            throw new JsonException("FlyMyAI returned an invalid execution ID.");
        run = SafeResult(run, key);
        var status = Status(run);
        var wire = new AgentResponses(model, Id, id);
        if (stream) yield return wire.Created();
        var receipt = AgentWireMetadata.Activity(Id, $"flymyai_execution_{Guid.NewGuid():N}", "flymyai_execution",
            JsonSerializer.SerializeToElement(new { execution_id = id, status }, Json));
        if (stream) foreach (var part in wire.Tool(receipt)) yield return part;
        else wire.Add(receipt);

        if (stream && Active(status))
        {
            yield return wire.InProgress(new { execution_id = id, status });
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            while (Active(status))
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), timeout.Token);
                    var snapshot = await ReadExecutionAsync(client, key, id, timeout.Token);
                    if (RunId(snapshot) != id) throw new JsonException("FlyMyAI returned a mismatched execution ID.");
                    run = SafeResult(snapshot, key);
                    status = Status(run);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested) { break; }
            }
        }

        var metadata = new { execution_id = id, status, execution = run };
        if (Active(status))
        {
            if (stream)
            {
                var incomplete = wire.Result("incomplete", metadata);
                incomplete.IncompleteDetails = JsonSerializer.SerializeToElement(new { reason = "wait_timeout" }, Json);
                yield return wire.Incomplete(incomplete);
            }
            else yield return wire.Finished(wire.Result(status == "pending" ? "queued" : "in_progress", metadata));
            yield break;
        }

        var structured = Property(run, "agent_result");
        var hasResult = structured.ValueKind == JsonValueKind.Object && structured.EnumerateObject().Any();
        var output = hasResult ? structured : JsonSerializer.SerializeToElement(new
        {
            reply = Present(run, "reply"), deliverable = Present(run, "deliverable"), error = String(run, "error")
        }, Json);
        var result = AgentWireMetadata.Activity(Id, $"flymyai_result_{Guid.NewGuid():N}", "flymyai_result", output,
            new { execution_id = id });
        if (stream) foreach (var part in wire.Tool(result)) yield return part;
        else wire.Add(result);
        if (!hasResult && (String(run, "reply") ?? String(run, "deliverable")) is { Length: > 0 } text)
        {
            if (stream) foreach (var part in wire.Text(text)) yield return part;
            else wire.Add(wire.Message(text));
        }
        if (status is "failed" or "cancelled")
            yield return wire.Failed(metadata, String(run, "error") ?? $"FlyMyAI execution {status}.");
        else yield return wire.Finished(metadata);
    }

    private static (string Path, bool Live) Target(string model)
    {
        if (model.StartsWith(AgentPrefix, StringComparison.Ordinal) && Guid.TryParseExact(model.AsSpan(AgentPrefix.Length), "D", out var agent))
            return (AgentsPath + $"tasks/{agent:D}/run-loop/", true);
        if (model.StartsWith(CompilationPrefix, StringComparison.Ordinal) && long.TryParse(model.AsSpan(CompilationPrefix.Length),
            System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var compilation) && compilation > 0)
            return (AgentsPath + $"compilations/{compilation}/run-instruction/", false);
        throw new ProviderRequestException("Select a FlyMyAI hosted agent or an existing compilation.", 422);
    }

    private static Task<JsonElement> ReadExecutionAsync(HttpClient client, string key, string id, CancellationToken ct)
        => NativeHttp.GetAsync<JsonElement>(client, AgentsPath + $"executions/{Uri.EscapeDataString(id)}/", AgentAuth(key), ct);

    private static JsonElement? Present(JsonElement value, string name)
        => Property(value, name) is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } p ? p : null;

    private static string? RunId(JsonElement run) => Property(run, "id") is { ValueKind: JsonValueKind.Number } number
        ? number.GetRawText() : String(run, "id");

    private static bool ExecutionId(string? id) => id is { Length: > 0 and <= 256 } && id is not ("." or "..")
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '~');

    private static bool Active(string status) => status is "pending" or "running";

    private static string Status(JsonElement run) => String(run, "status") switch
    {
        "pending" or "running" or "completed" or "failed" or "cancelled" => String(run, "status")!,
        _ => throw new JsonException("FlyMyAI returned an invalid execution status.")
    };
}
