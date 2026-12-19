using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Streaik.Core.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.InferexAI;

internal sealed partial class InferexAIProvider : ITranscriptionProvider, INativeAudioTranscriptionProvider
{
    private const string Transcriptions = "audio/transcriptions";
    private static readonly HashSet<string> TranscriptionControls = new(StringComparer.OrdinalIgnoreCase) { "model", "file", "response_format", "stream" };
    private static readonly HashSet<string> UnsupportedFormFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "prompt", "temperature", "timestamp_granularities", "timestamp_granularities[]", "chunking_strategy", "include", "include[]",
        "known_speaker_names", "known_speaker_names[]", "known_speaker_references", "known_speaker_references[]"
    };

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (result, submitted, responseHeaders) = await UploadAsync(model, audio, mediaType, fileName, language, options, headers, ct);
        return new()
        {
            Text = Transcript(result), Language = String(result, "language"), DurationInSeconds = Number(result, "duration"),
            Segments = Array(Property(result, "segments")).Select(segment => new TranscriptionSegment
            {
                Text = Transcript(segment), StartSecond = Number(segment, "start") ?? throw new JsonException("Missing segment start."),
                EndSecond = Number(segment, "end") ?? throw new JsonException("Missing segment end.")
            }).ToArray(),
            ProviderMetadata = submitted is { } job ? NativeMediaOptions.Metadata(Id, new { submitted = job, result }) : NativeMediaOptions.Metadata(Id, result),
            Response = new() { ModelId = model, Timestamp = DateTime.UtcNow, Headers = responseHeaders, Body = result }
        };
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var file = request.Files.GetFile("file") ?? throw new ProviderRequestException("An audio file is required.");
        var format = request["response_format"].ToString().Trim().ToLowerInvariant();
        if (format is not ("" or "json" or "text" or "verbose_json" or "diarized_json"))
            throw new ProviderRequestException("Unsupported InferexAI transcription response format.", 422);
        if (request.Keys.Any(name => UnsupportedFormFields.Contains(name)))
            throw new ProviderRequestException("InferexAI does not support these OpenAI transcription options. Use provider-scoped native options.", 422);
        var stream = request["stream"].ToString().Equals("true", StringComparison.OrdinalIgnoreCase);
        var options = new Dictionary<string, JsonElement>();
        foreach (var (name, value) in request)
        {
            if (TranscriptionControls.Contains(name) || name.Equals("language", StringComparison.OrdinalIgnoreCase)) continue;
            if (name is Id or "providerOptions" or "providerMetadata")
            {
                try { options[name] = JsonSerializer.Deserialize<JsonElement>(value.ToString()); }
                catch (JsonException) { throw new ProviderRequestException($"'{name}' must be valid JSON."); }
            }
            else options[name] = JsonSerializer.SerializeToElement(value.Count > 1 ? (object)value.ToArray() : value.ToString(), Json);
        }
        await using var audio = file.OpenReadStream();
        var (result, _, _) = await UploadAsync(model, audio, file.ContentType, file.FileName, request["language"], options, headers, ct,
            diarized: format == "diarized_json");
        var text = Transcript(result);
        if (stream)
        {
            // Uploaded-file transcription is not SSE upstream; use the existing OpenAI event shapes after completion.
            var delta = string.IsNullOrEmpty(text) ? "" : $"data: {JsonSerializer.Serialize(new OpenAITranscriptionTextDelta { Delta = text }, Json)}\n\n";
            var done = JsonSerializer.Serialize(new OpenAITranscriptionTextDone { Text = text }, Json);
            return Reply($"{delta}data: {done}\n\n", "text/event-stream");
        }
        if (format == "text") return Reply(text, "text/plain");
        if (format != "diarized_json") return Reply(result.GetRawText(), "application/json");

        var diarized = (JsonObject)Copy(result)!;
        if (Number(result, "duration") is null || diarized["segments"] is not JsonArray segments)
            throw new JsonException("InferexAI omitted diarized duration or segments.");
        diarized["task"] = "transcribe";
        for (var index = 0; index < segments.Count; index++)
        {
            if (segments[index] is not JsonObject segment || segment["speaker"] is not JsonValue)
                throw new JsonException("InferexAI omitted a diarized segment speaker.");
            if (segment["id"] is not JsonValue id || !id.TryGetValue<string>(out _)) segment["id"] = index.ToString(CultureInfo.InvariantCulture);
            segment["type"] = "transcript.text.segment";
        }
        return Reply(diarized.ToJsonString(Json), "application/json");
    }

    private async Task<(JsonElement Result, JsonElement? Submitted, Dictionary<string, string> Headers)> UploadAsync(string model, Stream audio,
        string mediaType, string fileName, string? language, IReadOnlyDictionary<string, JsonElement>? options,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct, bool diarized = false)
    {
        var payload = NativeMediaOptions.Read(Id, options, TranscriptionControls, legacyMetadata: true);
        var job = payload.Remove("async_job", out var flag) && ReadBoolean(flag, "async_job");
        var interval = ReadSeconds(payload, "poll_interval_seconds", 3, 0.05, 60);
        var timeout = ReadSeconds(payload, "poll_timeout_seconds", 1800, 0.05, 1800);
        if (diarized) { job = true; NativeMediaOptions.Set(payload, "diarize", true); }
        if (payload.Remove("language", out var nativeLanguage)) payload.TryAdd("language_code", nativeLanguage);
        if (!string.IsNullOrWhiteSpace(language)) NativeMediaOptions.Set(payload, "language_code", language);
        using var form = new MultipartFormDataContent();
        AddFile(form, "file", audio, mediaType, fileName);
        form.Add(new StringContent(model), "model");
        foreach (var (name, value) in payload)
            if (value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);

        var key = ApiKey();
        using var client = CreateClient();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        var token = deadline.Token;
        var path = job ? Transcriptions + "/jobs" : Transcriptions;
        try
        {
            var (result, responseHeaders) = await SendAsync(HttpMethod.Post, path, form);
            if (!job) return (result, null, responseHeaders);
            var submitted = result;
            if (String(result, "id") is not { Length: > 0 } id || id is "." or "..") throw new JsonException("InferexAI omitted the job ID.");
            while (String(result, "status") != "completed")
            {
                if (String(result, "status") is not ("queued" or "processing")) throw UpstreamError(result, key);
                await Task.Delay(interval, token);
                (result, responseHeaders) = await SendAsync(HttpMethod.Get, path + "/" + Uri.EscapeDataString(id), null);
            }
            return (result, submitted, responseHeaders);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new ProviderRequestException("InferexAI transcription timed out.", 504);
        }

        async Task<(JsonElement, Dictionary<string, string>)> SendAsync(HttpMethod method, string uri, HttpContent? content)
        {
            using var request = new HttpRequestMessage(method, uri) { Content = content };
            request.Headers.Authorization = new("Bearer", key);
            NativeHttp.ApplyHeaders(request, headers);
            using var response = await NativeHttp.SendAsync(client, request, token);
            var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, token);
            CheckError(raw, key);
            return (NativeMediaOptions.SafeResult(raw, key), NativeHttp.SafeResponseMetadataHeaders(response));
        }
    }

    private static string Transcript(JsonElement result) => String(result, "text") ?? throw new JsonException("InferexAI omitted transcript text.");

    private static HttpResponseMessage Reply(string body, string contentType) => new() { Content = new StringContent(body, Encoding.UTF8, contentType) };

    private static bool ReadBoolean(JsonElement value, string name)
        => value.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(value.GetString(), out var parsed) => parsed,
            _ => throw new ProviderRequestException($"'{name}' must be a boolean.") };

    private static TimeSpan ReadSeconds(Dictionary<string, JsonElement> payload, string key, double fallback, double min, double max)
    {
        if (!payload.Remove(key, out var value)) return TimeSpan.FromSeconds(fallback);
        if (!double.TryParse(value.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) || !double.IsFinite(seconds) || seconds < min || seconds > max)
            throw new ProviderRequestException($"'{key}' is outside the supported range.");
        return TimeSpan.FromSeconds(seconds);
    }
}
