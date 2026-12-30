using System.Globalization;
using System.Net;
using System.Text.Json;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class LinkeAIProvider
{
    private const int FileLimit = 10 * 1024 * 1024;
    private sealed record Output(string[] Files, JsonElement Details, JsonElement Usage);

    private async Task<long[]> SubmitAsync(Offering entry, string prompt, Dictionary<string, JsonElement> options,
        IReadOnlyList<string> uploads, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("LinkeAI requires a prompt.");
        var definitions = Array(Property(entry.Native, "params")).Where(p => String(p, "name") is { Length: > 0 })
            .ToDictionary(p => String(p, "name")!, StringComparer.Ordinal);
        if (options.Remove("params", out var nested))
        {
            if (nested.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("LinkeAI params must be an object.");
            foreach (var field in nested.EnumerateObject()) options[field.Name] = field.Value;
        }
        if (uploads.Count > 0)
        {
            var slots = definitions.Where(x => String(x.Value, "type") == "upload" && !options.ContainsKey(x.Key)).ToArray();
            if (slots.Length != uploads.Count)
                throw new ProviderRequestException("Provide named LinkeAI upload parameters for this model.", 422);
            for (var i = 0; i < slots.Length; i++) Set(options, slots[i].Key, uploads[i]);
        }
        foreach (var (name, definition) in definitions)
            if (Property(definition, "required").ValueKind == JsonValueKind.True &&
                (!options.TryGetValue(name, out var value) || value.ValueKind == JsonValueKind.Null || string.IsNullOrWhiteSpace(value.ToString())))
                throw new ProviderRequestException($"Missing required LinkeAI parameter: {name}.");

        var remaining = 3 * FileLimit;
        foreach (var (name, value) in options.ToArray())
        {
            if (name is "channel" or "channel_group" or "group_id" or "notify_url" or "callback_url"
                || !definitions.ContainsKey(name) && !(entry.Type == "image" && name == "n"))
                throw new ProviderRequestException($"Unsupported LinkeAI parameter: {name}.", 422);
            if (name == "n" && (!int.TryParse(value.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n is < 1 or > 100))
                throw new ProviderRequestException("LinkeAI image count must be between 1 and 100.");
            var definition = definitions.GetValueOrDefault(name);
            if (String(definition, "type") == "upload")
                foreach (var file in value.ValueKind == JsonValueKind.Array ? Array(value) : [value])
                    remaining -= ValidateUpload(file, remaining);
            var choices = Array(Property(definition, "options")).Select(p => Property(p, "value")).ToArray();
            if (choices.Length == 0) continue;
            var match = choices.FirstOrDefault(c => JsonElement.DeepEquals(c, value));
            // Typed Gateway values (e.g. duration) may be strings in the live option set.
            if (match.ValueKind == JsonValueKind.Undefined && value.ValueKind is JsonValueKind.Number or JsonValueKind.False or JsonValueKind.True)
                match = choices.FirstOrDefault(c => c.ValueKind == JsonValueKind.String && c.GetString() == value.GetRawText());
            if (match.ValueKind == JsonValueKind.Undefined) throw new ProviderRequestException($"Invalid LinkeAI option for {name}.");
            options[name] = match;
        }
        // Channel selection and conditional rules belong to LinkeAI, not to the client.
        var payload = new { model = String(entry.Native, "name"), prompt, @params = options.Count > 0 ? options : null };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, Json);
        if (bytes.Length > 5 * FileLimit) throw new ProviderRequestException("LinkeAI request exceeds 50 MB.", 413);
        using var client = CreateClient();
        var key = ApiKey();
        using var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new("application/json");
        var result = await JsonAsync<JsonElement>(client, HttpMethod.Post, "media/generate", content, "Bearer", key, MediaJob.EmptyHeaders, ct);
        var code = Property(result, "code");
        if (code.ValueKind != JsonValueKind.Number || !code.TryGetInt32(out var status) || status != 200)
            throw new UpstreamHttpException(HttpStatusCode.BadGateway, ProviderErrorText.Sanitize(String(result, "msg"), [key]) ?? "LinkeAI submission failed.")
                { NativeCode = code.ToString() };
        var data = Property(result, "data");
        var ids = Array(Property(data, "task_ids")).Prepend(Property(data, "task_id")).Where(x => x.ValueKind != JsonValueKind.Undefined)
            .Select(TaskId).Distinct().ToArray();
        if (ids.Length is 0 or > 100) throw new JsonException("Invalid LinkeAI task count.");
        return ids;
    }

    private static long TaskId(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var id) && id > 0
        ? id : throw new JsonException("Invalid LinkeAI task ID.");

    private static int ValidateUpload(JsonElement value, int remaining)
    {
        if (value.ValueKind != JsonValueKind.String) throw new ProviderRequestException("Expected a LinkeAI upload URL or data URI.");
        var file = value.GetString()!;
        if (!file.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            PublicMediaDelivery.RequirePublicHttpsUri(file);
            return 0;
        }
        var marker = file.IndexOf(";base64,", StringComparison.Ordinal);
        if (marker < 6 || !(file.StartsWith("data:image/", StringComparison.Ordinal) || file.StartsWith("data:audio/", StringComparison.Ordinal))
            || !System.Buffers.Text.Base64.IsValid(file.AsSpan(marker + 8), out var length) || length == 0)
            throw new ProviderRequestException("LinkeAI inline uploads must be base64 images or audio. Video requires a public URL.");
        if (length > Math.Min(FileLimit, remaining)) throw new ProviderRequestException("LinkeAI inline file limit exceeded.", 413);
        return length;
    }

    private async Task<Output> PollAsync(long[] ids, JsonElement model, CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromHours(2), time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var token = linked.Token;
        using var client = CreateClient();
        var key = ApiKey();
        Dictionary<long, JsonElement> completed = [];
        try
        {
            while (completed.Count != ids.Length)
            {
                token.ThrowIfCancellationRequested();
                foreach (var id in ids.Where(id => !completed.ContainsKey(id)))
                {
                    var result = await NativeHttp.GetAsync<JsonElement>(client, $"skills/task-status?task_id={id}", Bearer(key), token);
                    if (TaskId(Property(result, "task_id")) != id) throw new JsonException("LinkeAI task ID mismatch.");
                    var final = Property(result, "is_final");
                    if (final.ValueKind == JsonValueKind.False) continue;
                    if (final.ValueKind != JsonValueKind.True) throw new JsonException("Missing LinkeAI task status.");
                    if (String(result, "state") != "success" || Property(result, "error").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                        throw new UpstreamHttpException(HttpStatusCode.BadGateway, NativeVideoMedia.Failure(result, key,
                            ProviderErrorText.Sanitize(String(result, "status"), [key]) ?? "LinkeAI task failed."));
                    completed.Add(id, result);
                }
                if (completed.Count != ids.Length) await Task.Delay(TimeSpan.FromSeconds(5), time, token);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new ProviderRequestException("LinkeAI task timed out.", 504);
        }
        var tasks = ids.Select(id => completed[id]).ToArray();
        var files = tasks.SelectMany(Files).ToArray();
        var counts = Usage(tasks);
        var info = JsonSerializer.SerializeToElement(new { tasks, usage = counts.ValueKind == JsonValueKind.Object ? (JsonElement?)counts : null,
            channel_constraints = Property(model, "channel_constraints") is
            { ValueKind: JsonValueKind.Array } constraints ? (JsonElement?)constraints : null }, Json);
        return new(files, SafeMediaResult(info, key, files), counts);
    }

    private static string[] Files(JsonElement task)
    {
        var urls = Array(Property(task, "result_urls")).Select(x => x.GetString()).OfType<string>().Where(x => x.Length > 0).ToArray();
        if (urls.Length == 0 && String(task, "result_url") is { Length: > 0 } fallback) urls = [fallback];
        if (urls.Length == 0) throw new JsonException("LinkeAI completed without media.");
        foreach (var url in urls) PublicMediaDelivery.RequirePublicHttpsUri(url);
        return urls;
    }

    private static JsonElement Usage(JsonElement[] tasks)
    {
        Dictionary<string, JsonElement> counts = [];
        foreach (var name in new[] { "input_tokens", "output_tokens" })
        {
            var values = tasks.Select(t => Property(t, name)).ToArray();
            if (values.All(v => v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var count) && count >= 0))
                Set(counts, name, values.Sum(v => v.GetInt32()));
            if (tasks.Length == 1 && Property(tasks[0], name + "_details") is { ValueKind: JsonValueKind.Object } details)
                counts[name + "_details"] = details;
        }
        return counts.Count == 0 ? default : JsonSerializer.SerializeToElement(counts);
    }
}
