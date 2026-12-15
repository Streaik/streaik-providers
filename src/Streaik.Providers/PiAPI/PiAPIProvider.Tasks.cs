using System.Buffers.Text;
using System.Net.Http.Headers;
using System.Text.Json;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class PiAPIProvider
{
    private const string TaskPath = "api/v1/task";
    private const int ImageLimit = 24 * 1024 * 1024;
    private const int AudioLimit = 24 * 1024 * 1024;
    private static readonly string[] ImageOutputs = ["image_url", "image_urls", "images"];
    private static readonly string[] AudioOutputs = ["audio_url", "audio", "audio_urls"];
    private static readonly string[] VideoOutputs = ["video", "video_url", "video_urls", "videos"];
    private static readonly HashSet<string> TaskControls = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "stream", "stream_format", "store", "background", "partial_images", "response_format",
        "prompt", "n", "size", "images", "mask", "image", "frameImages", "inputReferences"
    };
    private static readonly HashSet<string> InputControls = new(StringComparer.OrdinalIgnoreCase) { "model", "stream", "task_type" };

    private sealed record MediaTask(string? Id, string? Status, JsonElement Raw)
    {
        internal bool Completed => Status is "completed" or "success" or "succeeded";
        internal bool Failed => Status is "failed" or "error" or "cancelled" or "canceled" or "expired";
    }

    private static Dictionary<string, JsonElement> TaskPayload(string model, string defaultTaskType,
        Dictionary<string, JsonElement> input, IReadOnlyDictionary<string, JsonElement>? extensions, bool scoped = false)
    {
        if (string.IsNullOrWhiteSpace(model)) throw new ProviderRequestException("PiAPI requires a model.");
        var fields = scoped ? NativeMediaOptions.ReadScoped(Id, extensions, TaskControls) : NativeMediaOptions.Read(Id, extensions, TaskControls);
        if (Take(fields, "input", out var nested))
        {
            if (nested.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("PiAPI input must be an object.");
            // An explicit PiAPI input may override derived convenience defaults, as in the native API.
            foreach (var (name, value) in NativeMediaOptions.ReadFlat(Id,
                nested.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal), InputControls))
                NativeMediaOptions.Set(input, name, value);
        }
        if (Take(fields, "config", out var config))
        {
            if (config.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null)) throw new ProviderRequestException("PiAPI config must be an object or null.");
            fields["config"] = config;
        }
        if (Take(fields, "task_type", out var kind))
        {
            if (kind.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(kind.GetString()))
                throw new ProviderRequestException("PiAPI task_type must be a nonempty string.");
            defaultTaskType = kind.GetString()!;
        }
        NativeMediaOptions.Set(fields, "model", model);
        NativeMediaOptions.Set(fields, "task_type", defaultTaskType);
        NativeMediaOptions.Set(fields, "input", input);
        return fields;
    }

    private static bool Take(Dictionary<string, JsonElement> body, string field, out JsonElement value)
    {
        value = default;
        foreach (var name in body.Keys.Where(name => name.Equals(field, StringComparison.OrdinalIgnoreCase)).ToArray())
            body.Remove(name, out value);
        return value.ValueKind != JsonValueKind.Undefined;
    }

    private static void SetIf<T>(Dictionary<string, JsonElement> body, string name, T? value)
    {
        if (value is not null) NativeMediaOptions.Set(body, name, value);
    }

    private static JsonElement TaskData(JsonElement raw) => Property(raw, "data") is { ValueKind: JsonValueKind.Object } data ? data : raw;

    private static MediaTask ParseTask(JsonElement raw)
    {
        if (raw.ValueKind != JsonValueKind.Object) throw new JsonException("Expected a PiAPI task object.");
        var data = TaskData(raw);
        var status = String(data, "status") ?? String(raw, "status");
        if (string.IsNullOrWhiteSpace(status)) throw new JsonException("PiAPI returned no task status.");
        return new(String(data, "task_id") ?? String(data, "id"), status.Trim().ToLowerInvariant(), raw);
    }

    private static string TaskId(MediaTask task) => NativeVideoMedia.ValidId(task.Id) ? task.Id! : throw new JsonException("PiAPI returned no valid task ID.");

    private async Task<MediaTask> SubmitAsync(HttpClient client, Dictionary<string, JsonElement> payload, string key,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ParseTask(await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, TaskPath, payload, Authenticate(key), headers, Json, ct));

    private static async Task<MediaTask> ReadTaskAsync(HttpClient client, string id, string key, CancellationToken ct)
    {
        var raw = await NativeHttp.GetAsync<JsonElement>(client, $"{TaskPath}/{Uri.EscapeDataString(id)}", Authenticate(key), ct);
        var task = ParseTask(raw);
        if (task.Id is not null && !string.Equals(id, task.Id, StringComparison.Ordinal)) throw new JsonException("PiAPI returned a different task.");
        return task;
    }

    private async Task<(MediaTask Create, MediaTask Final)> WaitAsync(Dictionary<string, JsonElement> payload,
        string key, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        var token = deadline.Token;
        using var client = CreateClient();
        try
        {
            var create = await SubmitAsync(client, payload, key, headers, token);
            var task = create;
            if (!task.Completed && !task.Failed)
            {
                var id = TaskId(task);
                do
                {
                    task = await ReadTaskAsync(client, id, key, token);
                    if (!task.Completed && !task.Failed) await Task.Delay(TimeSpan.FromSeconds(2), token);
                } while (!task.Completed && !task.Failed);
            }
            if (task.Failed) throw new ProviderRequestException(TaskError(task, key), 422);
            return (create, task);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        { throw new ProviderRequestException("PiAPI task timed out.", 504); }
    }

    private static string TaskError(MediaTask task, string key)
        => ProviderErrorText.Sanitize(ProviderErrorText.Message(TaskData(task.Raw)), [key]) ?? "PiAPI media task failed.";

    private static IEnumerable<string> Outputs(JsonElement raw, params string[] names)
    {
        var data = TaskData(raw);
        var output = Property(data, "output");
        if (output.ValueKind != JsonValueKind.Object) output = Property(Property(data, "task_result"), "task_output");
        foreach (var name in names)
        {
            var value = Property(output, name);
            if (value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text) yield return text;
            else foreach (var item in Array(value))
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } entry) yield return entry;
        }
    }

    private static JsonElement SafeTask(MediaTask task, string key) => NativeMediaOptions.SafeMediaResult(task.Raw, key,
        Outputs(task.Raw, [.. ImageOutputs, .. AudioOutputs, .. VideoOutputs]));

    private static Dictionary<string, JsonElement> Metadata(MediaTask create, MediaTask final, string key)
        => NativeMediaOptions.Metadata(Id, new { create = SafeTask(create, key), result = SafeTask(final, key) });

    private static async Task<(string Data, string Mime, int Length)> ReadAssetAsync(HttpClient delivery, string value,
        string fallback, int limit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var mime = fallback;
        var data = value;
        if (value.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = value.IndexOf(',');
            if (comma is < 13 or > 128 || !value.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                throw new JsonException("PiAPI returned an invalid media data URL.");
            mime = value[5..(comma - 7)];
            data = value[(comma + 1)..];
        }
        else if (Uri.TryCreate(value, UriKind.Absolute, out _))
            (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, value, fallback, limit, ct);

        var family = fallback[..(fallback.IndexOf('/') + 1)];
        if (!MediaTypeHeaderValue.TryParse(mime, out var mediaType) || !mediaType.MediaType!.StartsWith(family, StringComparison.OrdinalIgnoreCase)
            || !Base64.IsValid(data, out var length) || length == 0 || length > limit)
            throw new JsonException("PiAPI returned invalid, empty, or oversized media.");
        return (data, mediaType.MediaType, length);
    }
}
