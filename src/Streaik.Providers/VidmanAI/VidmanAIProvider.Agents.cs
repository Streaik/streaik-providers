using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.VidmanAI;

internal sealed partial class VidmanAIProvider : IResponsesProvider
{
    private readonly AgentRuns agentRuns = new(clients, credentials, protection);

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => agentRuns.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => agentRuns.StreamResponseAsync(request, headers, ct);

    private sealed class AgentRuns(IHttpClientFactory clients, IProviderCredentials credentials, ISessionAgentReceipts? protection)
        : SessionAgentWire(Id, "Vidman", "vidman_session", "mcp_vidman_session_", clients, credentials, protection)
    {
        protected override bool IsSessionModel(string model) => IsAgent(model);
        protected override bool RevealSessionId => false;

        public override async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request,
            IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
        {
            var (previous, message, approvals) = ReadInput(request);
            if (message is null || approvals.Length != 0 || previous?.Active == true || request.PreviousResponseId is not null
                || Options(request).Count != 0)
                throw new ProviderRequestException("Vidman requires a new text turn and accepts only its protected completed-session receipt.", 422);

            var agent = request.Model!;
            var session = previous?.Session ?? $"streaik_{Guid.NewGuid():N}";
            var key = Key();
            using var client = Client();
            using var outbound = new HttpRequestMessage(HttpMethod.Post, "runs/stream")
            {
                Content = JsonContent.Create(new { agent_id = agent, message, session_id = session }, options: Json)
            };
            KeyHeader(key)(outbound.Headers);
            outbound.Headers.Accept.ParseAdd("text/event-stream");
            using var upstream = await NativeHttp.SendAsync(client, outbound, ct, ErrorText, ErrorCode);
            if (upstream.Content.Headers.ContentType?.MediaType != "text/event-stream") throw new JsonException("Expected Vidman run events.");

            var wire = new AgentResponses(agent, Id);
            var text = new StringBuilder();
            var reasoning = new StringBuilder();
            int? textIndex = null, reasoningIndex = null;
            string? run = null;
            var terminal = false;
            JsonElement? done = null;
            var pendingTools = new Dictionary<string, Queue<(int Index, ResponseMcpCallItem Item)>>(StringComparer.Ordinal);
            try
            {
                yield return wire.Created();
                await foreach (var frame in NativeHttp.ReadSseFramesAsync(upstream, ct))
                {
                    using var document = JsonDocument.Parse(frame.Data);
                    var entry = document.RootElement;
                    var data = Property(entry, "data") is { ValueKind: JsonValueKind.Object } nested ? nested : entry;
                    var type = String(entry, "type") ?? frame.Event;
                    if ((String(entry, "run_id") ?? String(data, "run_id")) is { } id)
                    {
                        if (!Identifier(id) || !id.StartsWith("run_", StringComparison.Ordinal) || id.Contains(key, StringComparison.Ordinal)
                            || run is not null && run != id) throw new JsonException("Invalid Vidman run identifier.");
                        run = id;
                    }
                    switch (type)
                    {
                        case "thinking" when String(data, "content") is { } thought:
                            thought = Redact(thought, key);
                            if (reasoningIndex is null)
                            {
                                reasoningIndex = wire.NextIndex;
                                yield return wire.StartReasoning();
                            }
                            reasoning.Append(thought);
                            yield return wire.ReasoningDelta(reasoningIndex.Value, thought);
                            break;
                        case "token" when String(data, "content") is { } token:
                            if (done is not null) throw new JsonException("Unexpected token after Vidman run completion.");
                            token = Redact(token, key);
                            if (textIndex is null)
                            {
                                textIndex = wire.NextIndex;
                                foreach (var part in wire.StartText()) yield return part;
                            }
                            text.Append(token);
                            yield return wire.TextDelta(textIndex.Value, token);
                            break;
                        case "tool_call" when String(data, "tool") is { } tool:
                            var activity = AgentWireMetadata.Activity(Id, $"mcp_vidman_tool_{Guid.NewGuid():N}", "tool_call", Safe(data, key));
                            if (!pendingTools.TryGetValue(tool, out var queue)) pendingTools[tool] = queue = new();
                            queue.Enqueue((wire.NextIndex, activity));
                            yield return wire.StartTool(activity);
                            break;
                        case "tool_result" when String(data, "tool") is { } resultTool:
                            if (pendingTools.TryGetValue(resultTool, out var activeTools) && activeTools.TryDequeue(out var pending))
                            {
                                var activityResult = AgentWireMetadata.Activity(Id, pending.Item.Id!, "tool_call",
                                    Element(new { call = pending.Item.Output, result = Safe(data, key) }));
                                yield return wire.EndTool(pending.Index, activityResult);
                            }
                            else
                                foreach (var part in wire.Tool(AgentWireMetadata.Activity(Id, $"mcp_vidman_tool_{Guid.NewGuid():N}", type, Safe(data, key)))) yield return part;
                            break;
                        case "warning":
                            foreach (var part in wire.Tool(AgentWireMetadata.Activity(Id, $"mcp_vidman_warning_{Guid.NewGuid():N}", type, Safe(data, key)))) yield return part;
                            break;
                        case "done":
                            done = Safe(data, key);
                            break;
                        case "cost":
                            terminal = true;
                            if (run is null || done is null) throw new JsonException("Missing Vidman run completion.");
                            foreach (var part in FinishOutput()) yield return part;
                            foreach (var part in wire.Tool(Receipt(session, null, false, run: run, model: agent).Item)) yield return part;
                            yield return wire.Finished(new { run_id = run, done, cost = Safe(data, key), currency = "INR" }, Usage(done.Value));
                            yield break;
                        case "cancelled":
                            terminal = true;
                            foreach (var part in FinishOutput()) yield return part;
                            yield return wire.Incomplete(wire.Result("incomplete", new { run_id = run, status = type, @event = Safe(data, key) }));
                            yield break;
                        case "error":
                            terminal = true;
                            foreach (var part in FinishOutput()) yield return part;
                            yield return wire.Failed(new { run_id = run, @event = Safe(data, key) },
                                Redact(String(data, "error") ?? "Vidman agent run failed.", key));
                            yield break;
                    }
                }
                foreach (var part in FinishOutput()) yield return part;
                yield return wire.Incomplete(wire.Result("incomplete", new { run_id = run, status = "interrupted", done }, done is { } result ? Usage(result) : null));
            }
            finally
            {
                if (!terminal && run is not null)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    using var cancel = new HttpRequestMessage(HttpMethod.Delete, $"runs/{Uri.EscapeDataString(run)}/cancel");
                    KeyHeader(key)(cancel.Headers);
                    try { using var cancelled = await client.SendAsync(cancel, HttpCompletionOption.ResponseHeadersRead, timeout.Token); }
                    catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException) { }
                }
            }

            IEnumerable<ResponseStreamPart> FinishOutput()
            {
                if (reasoningIndex is { } ri)
                    foreach (var part in wire.EndReasoning(ri, reasoning.ToString())) yield return part;
                var output = done is { } result ? Property(result, "output") : default;
                var final = output.ValueKind switch { JsonValueKind.String => output.GetString()!,
                    JsonValueKind.Undefined or JsonValueKind.Null => text.ToString(), _ => output.GetRawText() };
                if (textIndex is { } ti)
                {
                    var streamed = text.ToString();
                    if (final.Length > streamed.Length && final.StartsWith(streamed, StringComparison.Ordinal))
                        yield return wire.TextDelta(ti, final[streamed.Length..]);
                    foreach (var part in wire.EndText(ti, final)) yield return part;
                }
                else if (final.Length > 0) foreach (var part in wire.Text(final)) yield return part;
            }
        }

        private static ResponseUsage? Usage(JsonElement data)
        {
            var input = Count("input_tokens");
            var output = Count("output_tokens");
            return input is null && output is null ? null : new() { InputTokens = input, OutputTokens = output, TotalTokens = SumTokens(input, output) };

            int? Count(string name) => Number(data, name) is <= int.MaxValue and var value ? (int)value : null;
        }
    }
}
