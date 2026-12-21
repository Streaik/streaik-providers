using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class SciSpaceRegistration
{
    public static IServiceCollection AddSciSpace(this IServiceCollection services) => SciSpaceProvider.Register(services);
}

internal sealed partial class SciSpaceProvider(IHttpClientFactory clients, IProviderCredentials credentials, ISessionAgentReceipts? protection = null)
    : SessionAgentWire(Id, "SciSpace", SessionTool, ReceiptPrefix, clients, credentials, protection)
{
    internal const string Id = "scispace", SessionTool = "scispace_task", ReceiptPrefix = "scispace-task-";
    private const string Version = "2026-10-19", Tasks = "tasks", Files = "files";
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

    internal static IServiceCollection Register(IServiceCollection services)
    {
        PublicMediaDelivery.AddClient(services, Assets);
        return Register<SciSpaceProvider>(services, Id, "https://api.scispace.com/v1/");
    }

    public override async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in RunAsync(request, false, ct))
        {
            if (part is ResponseCompleted completed) return completed.Response;
            if (part is ResponseIncompleteEvent incomplete) return incomplete.Response;
            if (part is ResponseFailed failed) return failed.Response;
        }
        throw new JsonException("SciSpace did not return a terminal response.");
    }

    public override IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => RunAsync(request, true, ct);

    private async IAsyncEnumerable<ResponseStreamPart> RunAsync(ResponseRequest request, bool stream, [EnumeratorCancellation] CancellationToken ct)
    {
        var key = Key();
        var (previous, user, replies) = ReadTurn(request);
        if (replies.Length != 0) throw new ProviderRequestException("SciSpace does not accept client tool results.", 422);
        var (payload, attachments) = Plan(request, user, previous);
        using var client = Client();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(60));
        var token = deadline.Token;
        if (previous?.Active == true || previous?.TemporaryFiles is { Length: > 0 })
        {
            var old = await RetrieveAsync(client, key, previous.Session, token);
            if (!Terminal(String(Latest(old), "status")))
                throw new ProviderRequestException("The SciSpace task still has an active run.", 409);
            if (Array(Property(Property(old, "runs"), "data")).Any(run => Matches(run, previous.Session, RunIndex(previous)) && Terminal(String(run, "status"))))
                await CleanupAsync(client, key, previous.TemporaryFiles ?? []);
        }

        var wire = new AgentResponses(AgentModel, Id);
        if (stream) yield return wire.Created();
        List<string> temporary = [];
        bool safeToClean = true;
        try
        {
            if (attachments.Length != 0)
            {
                using var delivery = Client(Assets);
                var remaining = AttachmentLimit;
                foreach (var attachment in attachments)
                {
                    var file = await ReadAttachmentAsync(delivery, attachment, remaining, token);
                    remaining -= file.Bytes.Length;
                    temporary.Add(await UploadAsync(client, key, file, token));
                }
                MergeSources(payload, temporary);
            }

            using var create = Request(HttpMethod.Post, Tasks, key, content: JsonContent.Create(payload, options: Json));
            safeToClean = false; // A transport failure can mean SciSpace queued the run but the response was lost.
            using var response = await client.SendAsync(create, HttpCompletionOption.ResponseHeadersRead, token);
            safeToClean = (int)response.StatusCode is 400 or 401 or 402 or 403 or 404 or 409 or 413 or 429;
            await EnsureAsync(response, create, client, token);
            var created = await NativeHttp.ReadAsync<JsonElement>(response, Json, token);
            if (String(created, "id") is not { } task || !TaskId(task) || previous is not null && task != previous.Session
                || Number(created, "index") is not long index || index <= 0)
                throw new JsonException("SciSpace returned an invalid task ID or run index.");
            var requestId = response.Headers.TryGetValues("Request-Id", out var ids) ? ids.FirstOrDefault() : null;
            var active = TaskReceipt(task, index, true, [.. temporary]);
            response.Dispose();
            if (stream)
                foreach (var part in wire.Tool(active)) yield return part;

            JsonElement run = default;
            long cursor = 0;
            var progressText = new StringBuilder();
            var visibleLength = 0;
            int? progressIndex = null;
            if (stream)
            {
                for (var attempt = 0; attempt < 4; attempt++)
                {
                    if (attempt > 0) await Task.Delay(TimeSpan.FromSeconds(3), token);
                    var retrieve = false;
                    await using var frames = EventsAsync(client, key, task, cursor, token).GetAsyncEnumerator(token);
                    while (await ReadNextFrameAsync(frames, token))
                    {
                        var frame = frames.Current;
                        if (frame.ValueKind == JsonValueKind.Undefined) { retrieve = true; break; }
                        if (Number(frame, "seq") is not long seq || seq <= cursor) continue;
                        var envelope = Property(frame, "params");
                        var data = Property(envelope, "data");
                        var channel = String(frame, "method");
                        if (channel == "lifecycle" && Property(envelope, "namespace") is { ValueKind: JsonValueKind.Array } ns && ns.GetArrayLength() == 0
                            && Property(data, "run") is { ValueKind: JsonValueKind.Object } candidate)
                        {
                            // The events endpoint follows the latest run, not a run selected by ID.
                            if (!Matches(candidate, task, index)) { retrieve = true; break; }
                            if (Terminal(String(candidate, "status"))) { run = candidate; break; }
                        }
                        cursor = seq;
                        if (channel is "lifecycle" or "messages" or "tools")
                            yield return wire.InProgress(new { task_id = task, index, @event = Safe(frame, key) }, includeOutput: false);
                        // This material is work-in-progress, not part of the final answer. Tool result text uses content, not delta.
                        if (channel == "messages" && Property(envelope, "namespace") is { ValueKind: JsonValueKind.Array } scope && scope.GetArrayLength() == 0
                            && String(data, "event") == "content-block-delta" && ProgressText(Property(data, "delta")) is { Length: > 0 } snippet
                            && progressText.Length < 64 * 1024)
                        {
                            progressText.Append(snippet.AsSpan(0, Math.Min(snippet.Length, 64 * 1024 - progressText.Length)));
                            var visible = AgentWireMetadata.VisibleText(progressText.ToString(), key);
                            if (visible.Length > visibleLength)
                            {
                                if (progressIndex is null) { progressIndex = wire.NextIndex; yield return wire.StartReasoning(); }
                                yield return wire.ReasoningDelta(progressIndex.Value, visible[visibleLength..]);
                                visibleLength = visible.Length;
                            }
                        }
                    }
                    if (run.ValueKind == JsonValueKind.Object || retrieve) break;
                }
            }

            if (run.ValueKind != JsonValueKind.Object) run = await WaitAsync(client, key, task, index, token);
            if (progressIndex is int slot)
                foreach (var part in wire.EndReasoning(slot, AgentWireMetadata.VisibleText(progressText.ToString(), key))) yield return part;
            safeToClean = true;
            var pendingCleanup = await CleanupAsync(client, key, temporary);
            temporary.Clear();
            var final = TaskReceipt(task, index, false, pendingCleanup);
            foreach (var part in wire.Tool(final)) yield return part;
            await foreach (var part in CompleteAsync(wire, client, key, run, requestId, pendingCleanup, ct)) yield return part;
        }
        finally
        {
            if (safeToClean) await CleanupAsync(client, key, temporary);
        }
    }

    private ResponseMcpCallItem TaskReceipt(string task, long index, bool active, string[] temporary)
    {
        var (item, token) = Receipt(task, null, active, run: index.ToString(CultureInfo.InvariantCulture), temporaryFiles: temporary);
        item.Output = Element(new { session_id = task, task_id = task, run_index = index, receipt = token, active });
        return item;
    }

    internal async Task<bool> CancelAsync(string receipt, string model, CancellationToken ct)
    {
        var reference = ReadReference(receipt, model);
        if (!reference.Active || !TaskId(reference.Session)) return false;
        var index = RunIndex(reference);
        var key = Key();
        using var client = Client();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var current = Latest(await RetrieveAsync(client, key, reference.Session, token));
        if (!Matches(current, reference.Session, index)) return false;
        if (!Terminal(String(current, "status")))
        {
            using var stop = Request(HttpMethod.Post, TaskPath(reference.Session) + "/stop", key);
            current = Latest(await SendJsonAsync(client, stop, token));
        }
        if (!Matches(current, reference.Session, index) || !Terminal(String(current, "status"))) return false;
        await CleanupAsync(client, key, reference.TemporaryFiles ?? []);
        return String(current, "status") == "cancelled";
    }

    private static async Task<JsonElement> WaitAsync(HttpClient client, string key, string task, long index, CancellationToken ct)
    {
        while (true)
        {
            var snapshot = await RetrieveAsync(client, key, task, ct);
            var runs = Property(Property(snapshot, "runs"), "data");
            var run = Array(runs).FirstOrDefault(candidate => Matches(candidate, task, index));
            if (Terminal(String(run, "status"))) return run;
            if (Number(Latest(snapshot), "index") > index || Terminal(String(snapshot, "status")) && run.ValueKind == JsonValueKind.Undefined)
                throw new ProviderRequestException("SciSpace no longer lists the requested run.", 409);
            await Task.Delay(PollInterval, ct);
        }
    }

    private static async IAsyncEnumerable<JsonElement> EventsAsync(HttpClient client, string key, string task, long cursor,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var request = Request(HttpMethod.Get, TaskPath(task) + "/events", key, "text/event-stream");
        if (cursor > 0) request.Headers.Add("Last-Event-ID", cursor.ToString(CultureInfo.InvariantCulture));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.Gone || cursor > 0 && response.StatusCode == HttpStatusCode.BadRequest)
        { yield return default; yield break; }
        await EnsureAsync(response, request, client, ct);
        await foreach (var (name, id, data) in NativeHttp.ReadSseFramesAsync(response, ct, dispatchTrailingFrame: false))
        {
            using var parsed = JsonDocument.Parse(data);
            var frame = parsed.RootElement;
            if (Number(frame, "seq") is { } seq && (id is null || id == seq.ToString(CultureInfo.InvariantCulture))
                && (name is null || name == String(frame, "method"))) yield return frame.Clone();
        }
    }

    private static async Task<bool> ReadNextFrameAsync(IAsyncEnumerator<JsonElement> source, CancellationToken ct)
    {
        try { return await source.MoveNextAsync(); }
        catch (Exception ex) when (!ct.IsCancellationRequested && (ex is IOException or JsonException
            || ex is HttpRequestException http && (http.StatusCode is null || (int)http.StatusCode >= 500))) { return false; }
    }

    private static bool TaskId(string? id) => Identifier(id) && id!.StartsWith("task_", StringComparison.Ordinal) && id.Length > 5;
    private static bool FileId(string? id) => Identifier(id) && id!.StartsWith("file_", StringComparison.Ordinal) && id.Length > 5;
    private static string TaskPath(string task) => $"{Tasks}/{task}";
    private static long RunIndex(SessionAgentReference reference) => long.TryParse(reference.Run, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index > 0
        ? index : throw new ProviderRequestException("Invalid SciSpace run reference.", 403);
    private static bool Matches(JsonElement run, string task, long index) => String(run, "task_id") == task && Number(run, "index") == index;
    private static bool Terminal(string? status) => status is "completed" or "incomplete" or "failed" or "cancelled";
    private static string? ProgressText(JsonElement delta) => String(delta, "type") switch
    {
        "text-delta" => String(delta, "text"),
        "reasoning-delta" => String(delta, "reasoning") ?? String(delta, "text"),
        _ => null
    };
    private static JsonElement Latest(JsonElement task) => Array(Property(Property(task, "runs"), "data")).FirstOrDefault();

    private static async Task<JsonElement> RetrieveAsync(HttpClient client, string key, string task, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Get, TaskPath(task), key);
        return await SendJsonAsync(client, request, ct);
    }

    private static async Task<JsonElement> SendJsonAsync(HttpClient client, HttpRequestMessage request, CancellationToken ct)
    {
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureAsync(response, request, client, ct);
        return await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
    }

    private static Task EnsureAsync(HttpResponseMessage response, HttpRequestMessage request, HttpClient client, CancellationToken ct) =>
        NativeHttp.EnsureSuccessAsync(response, request, client.DefaultRequestHeaders, ct, body =>
        {
            var error = Property(body, "error");
            if (String(error, "message") is not { } message) return null;
            var code = String(error, "code");
            return response.Headers.TryGetValues("Request-Id", out var ids) ? $"{code}: {message} (Request-Id: {ids.FirstOrDefault()})" : $"{code}: {message}";
        });

    private static HttpRequestMessage Request(HttpMethod method, string path, string key, string accept = "application/json", HttpContent? content = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Add("api-key", key);
        request.Headers.Add("SciSpace-Version", Version);
        request.Headers.Accept.ParseAdd(accept);
        return request;
    }
}
