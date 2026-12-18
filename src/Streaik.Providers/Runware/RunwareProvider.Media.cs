using System.Buffers.Text;
using System.Net.Http.Headers;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.Runware;

internal sealed partial class RunwareProvider : IVideoProvider, IStreamingSpeechProvider
{
    private const int ImageLimit = 32 * 1024 * 1024, AudioLimit = 32 * 1024 * 1024, VideoLimit = 64 * 1024 * 1024;
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "taskType", "taskUUID", "application", "stream", "stream_format", "response_format", "prompt", "positivePrompt", "input", "n", "size"
    };

    private static Dictionary<string, JsonElement> Inference(Dictionary<string, JsonElement> options, string type, Guid taskId, string model)
    {
        if (string.IsNullOrWhiteSpace(model)) throw new ProviderRequestException("Runware requires a model.");
        Set(options, "taskType", type);
        Set(options, "taskUUID", taskId);
        Set(options, "model", model);
        return options;
    }

    private static void Put<T>(Dictionary<string, JsonElement> options, string name, T value)
    {
        if (value is not null) Set(options, name, value);
    }

    private static void Dimensions(Dictionary<string, JsonElement> options, string? size)
    {
        if (size is null or "auto") return;
        if (size.Split(['x', 'X', ':']) is not [var w, var h] || !int.TryParse(w, out var width) || !int.TryParse(h, out var height) || width <= 0 || height <= 0)
            throw new ProviderRequestException("Runware requires a WIDTHxHEIGHT resolution.");
        Set(options, "width", width);
        Set(options, "height", height);
    }

    // Merge only the field that the adapter owns; all sibling native settings keep their JSON shape.
    private static void PutNested<T>(Dictionary<string, JsonElement> options, string scope, string field, T value)
    {
        var nested = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (options.TryGetValue(scope, out var raw))
        {
            if (raw.ValueKind != JsonValueKind.Object) throw new ProviderRequestException($"Runware {scope} must be an object.");
            nested = raw.EnumerateObject().ToDictionary(item => item.Name, item => item.Value, StringComparer.Ordinal);
        }
        Set(nested, field, value);
        Set(options, scope, nested);
    }

    private static JsonElement[] Rows(TaskResult result, string name, Guid id)
        => Array(Property(result.Body, name)).Where(row => TaskId(Property(row, "taskUUID")) == id).ToArray();

    private static string? TaskFailure(TaskResult result, Guid id, string key)
    {
        var error = Array(Property(result.Body, "errors")).FirstOrDefault(row => TaskId(Property(row, "taskUUID")) is null || TaskId(Property(row, "taskUUID")) == id);
        if (error.ValueKind == JsonValueKind.Undefined)
            error = Rows(result, "data", id).FirstOrDefault(row => String(row, "status")?.ToLowerInvariant() is "failed" or "error" or "cancelled" or "canceled");
        return error.ValueKind == JsonValueKind.Undefined ? null
            : ProviderErrorText.Sanitize(String(error, "message") ?? String(error, "error") ?? String(error, "code"), [key]) ?? "Runware inference failed.";
    }

    private static string? Asset(JsonElement row, string kind)
        => String(row, kind + "DataURI") ?? String(row, kind + "Base64Data") ?? String(row, kind + "URL");

    private static IEnumerable<string> AssetsIn(TaskResult result)
        => Array(Property(result.Body, "data")).SelectMany(row => new[] { "image", "audio", "video" }.SelectMany(kind =>
            new[] { String(row, kind + "DataURI"), String(row, kind + "Base64Data"), String(row, kind + "URL") })).OfType<string>();

    private static JsonElement Safe(TaskResult result, string key)
        => SafeMediaResult(result.Body, key, AssetsIn(result));

    private Task<TaskResult> PollAsync(Guid id, string key, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SendTasksAsync([TaskBody("getResponse", id)], key, headers, ct);

    private async Task<TaskResult> CompletedAsync(Dictionary<string, JsonElement> task, Guid id, string kind, string key,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var asynchronous = string.Equals(TextOption(task, "deliveryMethod"), "async", StringComparison.OrdinalIgnoreCase);
        try
        {
            var result = await SendTasksAsync([task], key, headers, deadline.Token);
            if (asynchronous && Rows(result, "data", id).Length == 0 && TaskFailure(result, id, key) is null)
                throw new JsonException("Runware did not acknowledge the inference task.");
            while (true)
            {
                if (TaskFailure(result, id, key) is { } error) throw new IOException(error);
                var rows = Rows(result, "data", id);
                if (rows.Any(row => Asset(row, kind) is not null)) return result;
                if (!asynchronous || rows.Any(row => String(row, "status")?.ToLowerInvariant() is "success" or "completed" or "succeeded"))
                    throw new JsonException($"Runware returned no {kind} output.");
                await Task.Delay(TimeSpan.FromSeconds(1), deadline.Token);
                result = await PollAsync(id, key, headers, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ProviderRequestException("Runware inference timed out.", 504);
        }
    }

    private static async Task<(string Data, string Mime, int Bytes)> InlineAsync(HttpClient client, string value, string mime, int limit, CancellationToken ct)
    {
        if (limit <= 0) throw new IOException("Runware output exceeds the inline size limit.");
        var kind = mime[..mime.IndexOf('/')];
        if (value.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = value.IndexOf(',');
            if (comma is < 12 or > 96 || !value[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                throw new JsonException("Runware returned an invalid data URL.");
            mime = value[5..(comma - 7)];
            value = value[(comma + 1)..];
        }
        else if (Uri.TryCreate(value, UriKind.Absolute, out _))
            (value, mime) = await PublicMediaDelivery.DownloadAsync(client, value, mime, limit, ct);
        if (!mime.StartsWith(kind + "/", StringComparison.OrdinalIgnoreCase) || !MediaTypeHeaderValue.TryParse(mime, out _)
            || !Base64.IsValid(value, out var length) || length == 0 || length > limit)
            throw new JsonException("Runware returned invalid or oversized media.");
        return (value, mime, length);
    }

    private static JsonElement Option(Dictionary<string, JsonElement> body, string field)
        => body.TryGetValue(field, out var result) ? result : default;

    private static string? TextOption(Dictionary<string, JsonElement> body, string field)
        => Option(body, field) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Runware speech requires text.");
        var id = Guid.NewGuid();
        var body = Inference(Read(Id, request.AdditionalProperties, Controls, legacyMetadata: true), "audioInference", id, request.Model);
        PutNested(body, "speech", "text", request.Input);
        // Native speech and providerSettings are model-specific. Do not invent settings for an unspecified voice.
        if (request.Voice is { Length: > 0 } voice && Property(Option(body, "speech"), "voice").ValueKind == JsonValueKind.Undefined)
            PutNested(body, "speech", "voice", voice);
        if (request.Speed is { } speed && Property(Option(body, "speech"), "speed").ValueKind == JsonValueKind.Undefined)
            PutNested(body, "speech", "speed", speed);
        if (request.ResponseFormat is { Length: > 0 } format) Set(body, "outputFormat", format.ToUpperInvariant());
        var key = ApiKey();
        var result = await CompletedAsync(body, id, "audio", key, headers, ct);
        var value = Rows(result, "data", id).Select(row => Asset(row, "audio")).OfType<string>().First();
        var extension = Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == "https" ? Path.GetExtension(uri.AbsolutePath).TrimStart('.') : null;
        var mime = (TextOption(body, "outputFormat") ?? extension)?.ToLowerInvariant() switch
        {
            "wav" => "audio/wav", "ogg" or "opus" => "audio/ogg", "flac" => "audio/flac", "aac" => "audio/aac", "pcm" => "audio/pcm", _ => "audio/mpeg"
        };
        using var assets = CreateClient(Assets);
        var audio = await InlineAsync(assets, value, mime, AudioLimit, ct);
        var content = new ByteArrayContent(Convert.FromBase64String(audio.Data));
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(audio.Mime);
        return new SpeechProviderResponse(content, Metadata(Id, Safe(result, key)));
    }

    // Runware returns completed audio; the gateway frames that audio for existing streaming clients.
    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);
}
