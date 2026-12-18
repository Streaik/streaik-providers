using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.Exa;

internal sealed partial class ExaProvider
{
    private const string Runs = "agent/runs", RunTool = "exa_agent_run";

    private static async IAsyncEnumerable<ResponseStreamPart> RunAgentAsync(HttpClient client, string key, string? beta,
        Dictionary<string, JsonElement> payload, bool streaming, AgentResponses writer, [EnumeratorCancellation] CancellationToken ct)
    {
        var itemId = $"exa_agent_run_{Guid.NewGuid():N}";
        var arguments = SafeResult(JsonSerializer.SerializeToElement(payload, Json), key);
        var index = writer.NextIndex;
        if (streaming)
            yield return writer.StartTool(new() { Id = itemId, Name = RunTool, ServerLabel = Id, Arguments = arguments.GetRawText(), Status = "in_progress" });

        string? runId = null, status = null;
        JsonElement run = default;
        try
        {
            using (var outbound = Request(HttpMethod.Post, Runs, key, beta, streaming, payload))
            using (var response = await NativeHttp.SendAsync(client, outbound, ct))
            {
                if (streaming && response.Content.Headers.ContentType?.MediaType == "text/event-stream")
                {
                    await foreach (var (name, data) in NativeHttp.ReadNamedSseAsync(response, ct))
                    {
                        if (data == "[DONE]") break;
                        var frame = ReadFrame(data, key);
                        SetRunId(frame);
                        run = frame;
                        status = String(frame, "status") ?? (name?.StartsWith("agent_run.", StringComparison.Ordinal) == true ? name[10..] : null);
                        if (Terminal(status)) break;
                        if (name == "error" || Property(frame, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                            throw new IOException(Error(frame, "Exa Agent stream failed."));
                        yield return writer.InProgress(new { run_id = runId, status, @event = name, raw = frame });
                    }
                }
                else
                {
                    run = await ReadResultAsync(response, key, ct);
                    SetRunId(run);
                    status = String(run, "status");
                    if (streaming && !Terminal(status)) yield return writer.InProgress(new { run_id = runId, status, raw = run });
                }
            }

            if (runId is null) throw new JsonException("Exa Agent did not return a run ID.");
            var path = $"{Runs}/{Uri.EscapeDataString(runId)}";
            if (Terminal(status) && status == "completed" && Property(run, "output").ValueKind != JsonValueKind.Object)
                run = await GetRunAsync(path);

            while (!Terminal(status))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
                run = await GetRunAsync(path);
                status = String(run, "status");
                if (streaming && !Terminal(status)) yield return writer.InProgress(new { run_id = runId, status, raw = run });
            }

            var output = Property(run, "output");
            var structured = Property(output, "structured");
            var text = String(output, "text") ?? TextValue(structured) ?? "";
            var annotations = Annotations(Array(Property(output, "grounding")).SelectMany(ground => Array(Property(ground, "citations"))), text.Length);
            var usage = Usage(Property(run, "usage"));
            var cost = Property(run, "costDollars");
            var metadata = new { run_id = runId, status, raw = run, structured_output = Optional(structured) };
            var receipt = AgentWireMetadata.Activity(Id, itemId, RunTool, run, arguments, status != "completed");
            if (streaming) yield return writer.EndTool(index, receipt);
            else writer.Add(receipt);
            if (status == "completed")
            {
                if (streaming && (text.Length > 0 || annotations.Length > 0))
                    foreach (var part in writer.Text(text, annotations)) yield return part;
                else if (text.Length > 0 || annotations.Length > 0) writer.Add(writer.Message(text, annotations));
                var completed = writer.Finished(metadata, usage);
                AttachCost(completed.Response!, cost);
                yield return completed;
            }
            else if (status is "cancelled" or "canceled") yield return writer.Incomplete(AttachCost(writer.Result("incomplete", metadata, usage), cost));
            else
            {
                var failed = writer.Failed(metadata, Error(run, "Exa Agent run failed."), usage);
                AttachCost(failed.Response!, cost);
                yield return failed;
            }
        }
        finally
        {
            if (runId is not null)
            {
                var path = $"{Runs}/{Uri.EscapeDataString(runId)}";
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                if (!Terminal(status)) await CleanupAsync(HttpMethod.Post, path + "/cancel");
                await CleanupAsync(HttpMethod.Delete, path);

                async Task CleanupAsync(HttpMethod method, string target)
                {
                    try
                    {
                        using var outbound = Request(method, target, key, beta);
                        using var response = await client.SendAsync(outbound, HttpCompletionOption.ResponseHeadersRead, cleanup.Token);
                    }
                    catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException) { }
                }
            }
        }

        async Task<JsonElement> GetRunAsync(string path)
        {
            using var outbound = Request(HttpMethod.Get, path, key, beta);
            using var response = await NativeHttp.SendAsync(client, outbound, ct);
            var raw = await ReadResultAsync(response, key, ct);
            SetRunId(raw);
            return raw;
        }

        void SetRunId(JsonElement raw)
        {
            if (String(raw, "id") is not { } id) return;
            if (id.Length is < 1 or > 256 || id is "." or ".." || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.'))
                || runId is not null && runId != id) throw new JsonException("Exa returned an invalid run ID.");
            runId = id;
        }
    }

    private static bool Terminal(string? status) => status is "completed" or "failed" or "cancelled" or "canceled";

    private static HttpRequestMessage Request(HttpMethod method, string path, string key, string? beta,
        bool streaming = false, Dictionary<string, JsonElement>? payload = null)
    {
        var request = new HttpRequestMessage(method, path);
        try
        {
            request.Headers.Add("x-api-key", key);
            if (!string.IsNullOrWhiteSpace(beta)) request.Headers.Add("Exa-Beta", beta);
            request.Headers.Accept.ParseAdd(streaming ? "text/event-stream" : "application/json");
            if (payload is not null) request.Content = JsonContent.Create(payload, options: Json);
            return request;
        }
        catch { request.Dispose(); throw; }
    }
}
