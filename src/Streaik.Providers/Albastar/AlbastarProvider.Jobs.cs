using System.Text.Json;
using System.Text.Json.Nodes;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class AlbastarProvider
{
    private const string Media = "media/jobs", Songs = "music/generations";
    private const int InlineLimit = 64 * 1024 * 1024;
    private static readonly IReadOnlyDictionary<string, string> NoHeaders = new Dictionary<string, string>();
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
        { "kind", "model", "stream", "partial_images", "response_format", "output_format", "n", "size", "mask", "image" };

    private static JsonObject Job(string kind, string model, JsonObject options, out JsonObject parameters)
    {
        var body = new JsonObject { ["kind"] = kind, ["model"] = model };
        foreach (var name in new[] { "priority", "label", "queue_timeout_s", "idempotency_key", "wait" })
            if (options.Remove(name, out var value)) body[name] = value;
        if (options.Remove("params", out var nested))
        {
            if (nested is not JsonObject fields) throw new ProviderRequestException("Albastar params must be an object.");
            foreach (var (name, value) in fields) options[name] = value?.DeepClone();
        }
        body["params"] = parameters = options;
        return body;
    }

    private static string JobId(JsonElement job, string route)
    {
        var id = String(job, "id");
        if (!NativeVideoMedia.ValidId(id) || !id!.StartsWith(route == Songs ? "j-" : "mj_", StringComparison.Ordinal))
            throw new JsonException("Invalid Albastar job ID.");
        return id;
    }

    private static bool Pending(string? state) => state is "checking" or "queued" or "waiting_device" or "running";

    private static JsonElement Result(JsonElement job)
    {
        var result = Array(Property(job, "results")).FirstOrDefault();
        return result.ValueKind == JsonValueKind.Object ? result : throw new JsonException("Missing Albastar job result.");
    }

    private async Task<InferenceJob.Snapshot> JobRequestAsync(string path, JsonObject? payload,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        using var response = await SendAsync(client, payload is null ? HttpMethod.Get : HttpMethod.Post, path,
            payload is null ? null : JsonContent.Create(payload, options: Json), "Bearer", ApiKey(), payload is null ? NoHeaders : headers, ct, ErrorCode);
        return await InferenceJob.ReadAsync(response, ct);
    }

    // A long-poll can return 202 immediately when the account's held-connection limit is reached.
    private async Task<InferenceJob.Snapshot> WaitAsync(string route, JsonObject? payload, string? queuedId,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        var wait = "30";
        if (payload is not null && payload.Remove("wait", out var requested))
        {
            if (requested?.GetValueKind() != JsonValueKind.Number) throw new ProviderRequestException("Expected a numeric Albastar wait.");
            wait = requested.ToJsonString();
        }
        try
        {
            var path = queuedId is null ? route : $"{route}/{queuedId}";
            var snapshot = await JobRequestAsync($"{path}?wait={wait}", payload, headers, deadline.Token);
            var id = queuedId ?? JobId(snapshot.Body, route);
            while (true)
            {
                if (JobId(snapshot.Body, route) != id) throw new JsonException("Mismatched Albastar job ID.");
                var state = String(snapshot.Body, "state");
                if (state == "done") return snapshot;
                if (!Pending(state)) throw new ProviderRequestException(NativeVideoMedia.Failure(snapshot.Body, ApiKey(), "Albastar generation failed."), 502);
                await Task.Delay(TimeSpan.FromSeconds(1), deadline.Token);
                snapshot = await JobRequestAsync($"{route}/{id}?wait={wait}", null, headers, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new ProviderRequestException("Albastar job timed out.", 504);
        }
    }

    private async Task<string> UploadAsync(MultipartFormDataContent form, CancellationToken ct)
    {
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Post, "media/uploads", form, "Bearer", ApiKey(), NoHeaders, ct, ErrorCode);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        return String(raw, "id") is { } id && id.StartsWith("up_", StringComparison.Ordinal) && NativeVideoMedia.ValidId(id)
            ? id : throw new JsonException("Invalid Albastar upload ID.");
    }

    private async Task<string> ImageReferenceAsync(string? value, CancellationToken ct)
    {
        if (value is null) throw new ProviderRequestException("An image reference is required.");
        if (value.StartsWith("up_", StringComparison.Ordinal) || value.StartsWith("job:", StringComparison.Ordinal)
            || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return value;
        using var form = new MultipartFormDataContent();
        AddDataImage(form, "file", value);
        return await UploadAsync(form, ct);
    }

    private Dictionary<string, JsonElement> JobMetadata(InferenceJob.Snapshot snapshot)
    {
        var urls = Array(Property(snapshot.Body, "results")).Select(item => String(item, "url")).OfType<string>();
        var safe = NativeMediaOptions.SafeMediaResult(snapshot.Body, ApiKey(), urls);
        return HttpFileTranscription.Metadata(Id, safe, snapshot.Headers);
    }
}
