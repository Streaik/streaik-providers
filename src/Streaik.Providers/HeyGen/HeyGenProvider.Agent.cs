using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class HeyGenProvider
{
    internal const string SessionTool = "create_video_agent_session";
    internal const string ReceiptPrefix = "heygen-create-session-";
    private static readonly HashSet<string> AgentControls = new(StringComparer.OrdinalIgnoreCase)
    {
        "input", "prompt", "message", "mode", "store", "background", "conversation", "previous_response_id",
        "session_id", "sessionId", "poll_interval_ms", "poll_timeout_ms", "raw", "files", "run_id", "status"
    };

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in StreamResponseAsync(request, headers, ct))
        {
            if (part is ResponseCompleted { Response: { } response }) return response;
            if (part is ResponseFailed { Response: { } failed }) return failed;
        }
        throw new IOException("HeyGen did not finish the Video Agent turn.");
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (request.Model != AgentModel) throw new ProviderRequestException("Select heygen/video_agent/chat for conversational sessions.", 422);
        if (request.Input?.Items?.Any(item => item is ResponseFunctionCallItem
            || item is ResponseFunctionCallOutputItem output && output.CallId?.StartsWith(ReceiptPrefix, StringComparison.Ordinal) != true) == true)
            throw new ProviderRequestException("HeyGen Video Agent does not accept client tool calls.", 422);
        var prompt = AgentResponses.LatestText(request)?.Trim();
        if (string.IsNullOrEmpty(prompt)) throw new ProviderRequestException("HeyGen Video Agent requires a user message.");
        var options = AgentWireMetadata.ScopedOptions(request, Id, Controls);
        var session = ReadString(options.GetValueOrDefault("session_id")) ?? ReadString(options.GetValueOrDefault("sessionId"));
        var prior = AgentWireMetadata.Continuation(request, Id, SessionTool, ReceiptPrefix, "session_id");
        if (session is not null && prior is not null && session != prior) throw new ProviderRequestException("HeyGen session_id conflicts with the session receipt.");
        session ??= prior;
        var created = session is null;
        var interval = Timing(options, "poll_interval_ms", 2000, 100, 10000);
        var timeoutMs = Timing(options, "poll_timeout_ms", 600000, 100, 600000);
        var body = options.Where(pair => !AgentControls.Contains(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        if (created) NativeMediaOptions.Set(body, "mode", "chat");
        NativeMediaOptions.Set(body, created ? "prompt" : "message", prompt);
        var key = RequiredKey(credentials, Id);
        var path = created ? VideoAgents : $"{VideoAgents}/{Segment(session!)}";
        var writer = new AgentResponses(request.Model, Id);
        var submittedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var (submitted, _) = await SendAsync(HttpMethod.Post, path, body, key, headers, ct);
        session ??= FirstString(Data(submitted), "session_id", "sessionId") ?? throw new JsonException("HeyGen returned no Video Agent session ID.");
        var runId = FirstString(Data(submitted), "run_id", "runId");
        path = $"{VideoAgents}/{Segment(session)}";
        yield return writer.Created();
        if (created)
        {
            var receipt = JsonSerializer.SerializeToElement(new { session_id = session, raw = NativeMediaOptions.SafeResult(AgentWireMetadata.Safe(submitted), key) }, Json);
            var activity = AgentWireMetadata.Activity(Id, ReceiptPrefix + session, SessionTool, receipt, new { prompt, mode = "chat" });
            foreach (var frame in writer.Tool(activity)) yield return frame;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs));
        JsonElement snapshot;
        string? status;
        while (true)
        {
            (snapshot, _) = await SendAsync(HttpMethod.Get, path, null, key, headers, timeout.Token);
            var data = Data(snapshot);
            status = String(data, "status")?.Trim().ToLowerInvariant();
            var snapshotRun = FirstString(data, "run_id", "runId");
            if (status is "waiting_for_input" or "completed" or "failed" or "cancelled"
                && (runId is null || snapshotRun is null || runId == snapshotRun)) break;
            await Task.Delay(interval, timeout.Token);
        }

        var files = new List<object>();
        var assetUrls = new List<string>();
        var messages = CurrentMessages(Data(snapshot), submittedAt, prompt, runId);
        foreach (var message in messages)
        {
            if (String(message, "content") is { Length: > 0 } text)
                foreach (var frame in writer.Text(NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(text), key).GetString()!)) yield return frame;
        }
        foreach (var resourceId in messages.SelectMany(message => Array(Property(message, "resource_ids")))
            .Select(ReadString).OfType<string>().Where(id => id.Length > 0).Distinct(StringComparer.Ordinal))
        {
            var (resource, _) = await SendAsync(HttpMethod.Get, $"{path}/resources/{Segment(resourceId)}", null, key, headers, timeout.Token);
            var details = Data(resource);
            if (FirstString(details, "url", "preview_url", "thumbnail_url") is not { } url) continue;
            assetUrls.Add(url);
            var fallback = String(details, "resource_type") switch { "video" => "video/mp4", "image" => "image/png", "audio" => "audio/mpeg", _ => "application/octet-stream" };
            var (base64, mime) = await DownloadAsync(url, GuessMime(url, fallback), timeout.Token);
            var filename = Path.GetFileName(PublicMediaDelivery.RequirePublicHttpsUri(url).AbsolutePath);
            files.Add(new { resource_id = resourceId, name = string.IsNullOrWhiteSpace(filename) ? resourceId : filename,
                media_type = mime, url = $"data:{mime};base64,{base64}", raw = NativeMediaOptions.SafeMediaResult(AgentWireMetadata.Safe(resource), key, [url]) });
        }
        var metadata = new { session_id = session, run_id = runId, status, files,
            raw = NativeMediaOptions.SafeMediaResult(AgentWireMetadata.Safe(snapshot), key, assetUrls) };
        if (status is "failed" or "cancelled") yield return writer.Failed(metadata, $"HeyGen Video Agent turn {status}.");
        else yield return writer.Finished(metadata);
    }

    private static int Timing(IReadOnlyDictionary<string, JsonElement> options, string name, int fallback, int min, int max)
        => options.TryGetValue(name, out var raw) && raw.ValueKind == JsonValueKind.Number && raw.TryGetInt32(out var value)
            ? Math.Clamp(value, min, max) : fallback;

    private static JsonElement[] CurrentMessages(JsonElement snapshot, long submittedAt, string prompt, string? runId)
    {
        var rows = Array(Property(snapshot, "messages")).ToArray();
        var chronological = rows.Any(row => CreatedAt(row) is not null)
            ? rows.OrderBy(row => CreatedAt(row) ?? long.MaxValue).ToArray() : rows;
        var marker = System.Array.FindLastIndex(chronological, item => String(item, "role") == "user" && String(item, "content")?.Trim() == prompt);
        if (marker >= 0)
        {
            var before = chronological.Take(marker).TakeLast(1).Any(IsModel);
            var after = chronological.Skip(marker + 1).TakeWhile(item => String(item, "role") != "user").Where(IsModel).ToArray();
            if (after.Length > 0) return after;
            // Some session responses are newest-first and omit timestamps.
            if (before && !rows.Any(row => CreatedAt(row) is not null))
                return chronological.Take(marker).Reverse().TakeWhile(IsModel).ToArray();
        }
        return chronological.Where(item => IsModel(item) && (runId is not null && FirstString(item, "run_id", "runId") == runId
            || CreatedAt(item) is not { } at || at >= submittedAt - 1)).ToArray();

        static bool IsModel(JsonElement item) => String(item, "role") is "model" or "assistant";
        static long? CreatedAt(JsonElement item) => Property(item, "created_at") is { ValueKind: JsonValueKind.Number } number
            && number.TryGetInt64(out var at) ? at : null;
    }
}
