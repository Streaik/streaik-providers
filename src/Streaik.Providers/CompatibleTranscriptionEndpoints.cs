using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.Core.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed class CompatibleTranscriptionEndpoints(IHttpClientFactory clients, IProviderCredentials credentials, string id,
    string path = "v1/audio/transcriptions", string? batchOnlyModel = null, bool includeResponseMetadata = false,
    string? batchResponseFormat = "verbose_json", string? translationPath = null, bool parseSubRip = false, bool sanitizeResponseMetadata = false,
    bool encodeNestedMultipart = false, bool translationSupportsStreaming = false, string? booleanQueryField = null, bool acceptPlainText = false,
    bool legacyMetadata = false, Func<JsonElement, string?>? detectedLanguage = null, bool? bracketBatchArrays = null,
    bool acceptSubtitles = false, Func<JsonElement, string?>? transcriptText = null,
    Action<Dictionary<string, JsonElement>>? prepareFields = null, bool allowFileUrl = false,
    Func<HttpResponseMessage, decimal?>? billedCost = null, Func<HttpResponseMessage, Dictionary<string, string>>? responseHeaders = null,
    Func<HttpResponseMessage, double?>? audioSeconds = null, Func<JsonElement, IEnumerable<JsonElement>>? transcriptSegments = null,
    bool preserveJsonMultipart = false, Func<JsonElement, string?>? errorCode = null, Func<JsonElement, decimal?>? usageCost = null,
    int? maxMultipartBytes = null, bool extendedAudioFormats = false, Func<JsonElement, double?>? transcriptDuration = null,
    bool preserveBatchStreamDetails = false, IReadOnlySet<string>? streamingFormats = null, bool requireStreamSentinel = false,
    bool omitModel = false)
{
    private const int MaxAudioBytes = 25 * 1024 * 1024;
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase) { "model", "file", "stream" };

    public async Task<HttpResponseMessage> NativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct,
        bool emulateStreaming = false, bool bracketArrays = false, string? queryValue = null)
    {
        var options = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, values) in request)
        {
            if (Controls.Contains(name)) continue;
            if (name == id || name == "providerOptions" || legacyMetadata && name == "providerMetadata")
            {
                try { options[name] = JsonSerializer.Deserialize<JsonElement>(values.ToString()); }
                catch (JsonException) { throw new ProviderRequestException($"'{name}' must be valid JSON."); }
            }
            else if (values.Count > 1) options[name] = JsonSerializer.SerializeToElement(values.ToArray());
            else options[name] = JsonSerializer.SerializeToElement(values.ToString());
        }

        var stream = request["stream"] == "true";
        var emulate = stream && (emulateStreaming || IsBatchOnly(model));
        var (endpoint, upstreamModel) = Route(model);
        var fields = NativeMediaOptions.Read(id, options, Controls, legacyMetadata);
        var file = request.Files.GetFile("file");
        var hasUrl = HasFileUrl(fields);
        if (!hasUrl && file is null) throw new ProviderRequestException("'file' is required.");
        if (allowFileUrl && (request.Files.Count > 1 || !hasUrl && file!.Length == 0))
            throw new ProviderRequestException("Expected one nonempty audio file.");
        endpoint = ApplyQuery(endpoint, fields, queryValue);
        using var form = Form(upstreamModel, fields, stream: stream && !emulate, bracketArrays: bracketArrays);
        if (!hasUrl) AddFile(form, "file", file!);
        var upstream = await SendAsync(endpoint, form, headers, ct);
        if (!emulate) return upstream;

        using (upstream)
        {
            var mime = upstream.Content.Headers.ContentType?.MediaType;
            var subtitles = parseSubRip && (request["response_format"] == "srt" || mime == "application/x-subrip");
            var text = subtitles ? ReadSubRip(await upstream.Content.ReadAsStringAsync(ct)).Text
                : mime == "text/plain" || acceptSubtitles && IsTextFormat(fields) ? await upstream.Content.ReadAsStringAsync(ct)
                : TranscriptText(await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct));
            var delta = text.Length > 0 ? Event(new OpenAITranscriptionTextDelta { Delta = text }) : "";
            return new(HttpStatusCode.OK) { Content = new StringContent(delta + Event(new OpenAITranscriptionTextDone { Text = text }), Encoding.UTF8, "text/event-stream") };
        }

        static string Event<T>(T value) => $"data: {JsonSerializer.Serialize(value, Json)}\n\n";
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = NativeMediaOptions.Read(id, options, Controls, legacyMetadata);
        if (!string.IsNullOrWhiteSpace(language)) NativeMediaOptions.Set(fields, "language", language);
        var (endpoint, upstreamModel) = Route(model);
        endpoint = ApplyQuery(endpoint, fields);
        using var form = Form(upstreamModel, fields, stream: false, defaultFormat: batchResponseFormat, bracketArrays: bracketBatchArrays ?? includeResponseMetadata);
        if (!HasFileUrl(fields)) AddFile(form, "file", audio, mediaType, fileName);
        using var response = await SendAsync(endpoint, form, headers, ct);
        if (parseSubRip && fields.TryGetValue("response_format", out var format) && format.ValueKind == JsonValueKind.String && format.GetString() == "srt")
        {
            var subtitles = await response.Content.ReadAsStringAsync(ct);
            var transcript = ReadSubRip(subtitles);
            transcript.ProviderMetadata = NativeMediaOptions.Metadata(id, new { subtitles });
            return transcript;
        }
        var wireFormat = fields.GetValueOrDefault("response_format");
        var plain = acceptPlainText && response.Content.Headers.ContentType?.MediaType == "text/plain"
            || acceptSubtitles && wireFormat.ValueKind == JsonValueKind.String && wireFormat.GetString() is "text" or "srt" or "vtt";
        var body = plain
            ? JsonSerializer.SerializeToElement(await response.Content.ReadAsStringAsync(ct))
            : await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var metadata = SafeMetadata(body);
        var result = new TranscriptionResponse { Text = plain && body.ValueKind == JsonValueKind.String ? body.GetString()! : TranscriptText(body),
            Language = String(body, "language") ?? detectedLanguage?.Invoke(body),
            DurationInSeconds = Number(body, "duration") ?? transcriptDuration?.Invoke(body) ?? audioSeconds?.Invoke(response),
            Segments = ReadSegments(body),
            ProviderMetadata = Metadata(response, metadata) };
        if (includeResponseMetadata)
            result.Response = new() { ModelId = model, Body = metadata, Timestamp = DateTime.UtcNow, Headers = Headers(response) };
        return result;
    }

    public async IAsyncEnumerable<StreamingTranscriptionPart> StreamAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct, bool emulateStreaming = false)
    {
        var (ext, mime) = request.InputAudioFormat.Type switch
        {
            "wav" or "audio/wav" => ("wav", "audio/wav"), "mp3" or "audio/mpeg" => ("mp3", "audio/mpeg"),
            "webm" or "audio/webm" => ("webm", "audio/webm"), "flac" or "audio/flac" => ("flac", "audio/flac"),
            "mp4" or "m4a" or "audio/mp4" or "audio/x-m4a" or "video/mp4" => ("m4a", "audio/mp4"), "ogg" or "audio/ogg" => ("ogg", "audio/ogg"),
            "opus" or "audio/opus" => ("opus", "audio/opus"),
            "pcm" or "pcm16" or "audio/pcm" or "audio/l16" when extendedAudioFormats => ("pcm", "audio/pcm"),
            "aac" or "audio/aac" when extendedAudioFormats => ("aac", "audio/aac"),
            "aiff" or "audio/aiff" or "audio/x-aiff" when extendedAudioFormats => ("aiff", "audio/aiff"),
            _ => throw new ProviderRequestException("Unsupported transcription audio format.", 415)
        };
        if (request.Audio.Length > ((MaxAudioBytes + 2) / 3) * 4)
            throw new ProviderRequestException("Audio exceeds the transcription size limit.", 413);
        byte[] bytes;
        try { bytes = Convert.FromBase64String(request.Audio); }
        catch (FormatException) { throw new ProviderRequestException("Invalid base64 audio."); }
        if (bytes.Length is 0 or > MaxAudioBytes) throw new ProviderRequestException("Invalid audio length.", 413);

        var emulate = emulateStreaming || IsBatchOnly(request.Model);
        var (endpoint, upstreamModel) = Route(request.Model);
        var fields = NativeMediaOptions.ReadScoped(id, request.ProviderOptions, Controls);
        using var form = Form(upstreamModel, fields, stream: !emulate,
            defaultFormat: emulate ? batchResponseFormat : null,
            bracketArrays: emulate ? bracketBatchArrays ?? includeResponseMetadata : includeResponseMetadata);
        AddFile(form, "file", new MemoryStream(bytes, writable: false), mime, $"audio.{ext}");
        using var response = await SendAsync(endpoint, form, headers, ct);
        yield return new TranscriptionStreamStartPart();
        yield return new TranscriptionResponseMetadataPart { Timestamp = DateTime.UtcNow, ModelId = request.Model,
            Headers = includeResponseMetadata ? Headers(response) : null };
        if (emulate)
        {
            var plain = acceptSubtitles && IsTextFormat(fields)
                || preserveBatchStreamDetails && acceptPlainText && response.Content.Headers.ContentType?.MediaType == "text/plain";
            var body = plain ? JsonSerializer.SerializeToElement(await response.Content.ReadAsStringAsync(ct))
                : await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
            var text = plain ? body.GetString()! : TranscriptText(body);
            var metadata = SafeMetadata(body);
            if (request.IncludeRawChunks == true) yield return new TranscriptionRawPart { RawValue = metadata };
            if (text.Length > 0) yield return new TranscriptionDeltaPart { Delta = text };
            yield return new TranscriptionFinishPart { Text = text, ProviderMetadata = preserveBatchStreamDetails
                    ? Metadata(response, metadata) : NativeMediaOptions.Metadata(id, metadata),
                Language = preserveBatchStreamDetails ? String(body, "language") ?? detectedLanguage?.Invoke(body) : null,
                DurationInSeconds = preserveBatchStreamDetails ? Number(body, "duration") ?? transcriptDuration?.Invoke(body) ?? audioSeconds?.Invoke(response) : null,
                Usage = preserveBatchStreamDetails ? TranscriptionJson.Usage(metadata) : null,
                // Preserve segments: null on the wire when segment extraction is not configured.
                Segments = preserveBatchStreamDetails ? ReadSegments(body) : prepareFields is null ? null! : Array(Property(body, "segments")).Select(part => new TranscriptionSegment
                { Text = String(part, "text") ?? "", StartSecond = Number(part, "start") ?? 0, EndSecond = Number(part, "end") ?? 0 }).ToArray() };
            yield break;
        }
        var streamedSegments = requireStreamSentinel ? new List<JsonElement>() : null;
        TranscriptionFinishPart? finish = null;
        await foreach (var part in NativeHttp.ReadSseAsync<JsonElement>(response, Json,
            part => String(part, "type") == "error" || !requireStreamSentinel && String(part, "type") == "transcript.text.done", ct))
        {
            var type = String(part, "type");
            var metadata = request.IncludeRawChunks == true || responseHeaders is not null
                || includeResponseMetadata && type == "transcript.text.done" || requireStreamSentinel && type == "transcript.text.segment" ? SafeMetadata(part) : part;
            if (request.IncludeRawChunks == true) yield return new TranscriptionRawPart { RawValue = metadata };
            switch (type)
            {
                case "transcript.text.segment": streamedSegments?.Add(metadata); break;
                case "transcript.text.delta": yield return new TranscriptionDeltaPart { Delta = String(metadata, "delta") ?? "",
                    ProviderMetadata = responseHeaders is null ? null : NativeMediaOptions.Metadata(id, metadata) }; break;
                case "transcript.text.done":
                    finish = new TranscriptionFinishPart { Text = TranscriptText(metadata),
                        Language = detectedLanguage?.Invoke(part),
                        DurationInSeconds = audioSeconds is null ? null : Number(part, "duration") ?? audioSeconds(response),
                        ProviderMetadata = includeResponseMetadata || billedCost is not null ? Metadata(response, metadata) : null,
                        Usage = includeResponseMetadata ? TranscriptionJson.Usage(metadata) : null };
                    if (!requireStreamSentinel) { yield return finish; yield break; }
                    if (Property(metadata, "segments").ValueKind == JsonValueKind.Array) finish.Segments = ReadSegments(metadata);
                    if (streamedSegments is { Count: > 0 })
                    {
                        var native = metadata.EnumerateObject().ToDictionary(field => field.Name, field => field.Value);
                        native.TryAdd("segments", JsonSerializer.SerializeToElement(streamedSegments, Json));
                        var terminalBody = JsonSerializer.SerializeToElement(native, Json);
                        finish.Segments = ReadSegments(terminalBody);
                        finish.ProviderMetadata = Metadata(response, terminalBody);
                    }
                    break;
                case "error": throw new IOException("Provider transcription stream failed.");
            }
        }
        if (finish is not null) { yield return finish; yield break; }
        throw new IOException("Provider transcription stream ended without completion.");
    }

    private JsonElement SafeMetadata(JsonElement body)
        => sanitizeResponseMetadata ? NativeMediaOptions.SafeResult(body, RequiredKey(credentials, id)) : body;

    private Dictionary<string, string> Headers(HttpResponseMessage response)
        => responseHeaders?.Invoke(response) ?? NativeHttp.SafeResponseMetadataHeaders(response);

    private Dictionary<string, JsonElement>? Metadata(HttpResponseMessage response, JsonElement body)
        => ReportedProviderCost.Attach(NativeMediaOptions.Metadata(id, responseHeaders is null ? body
            : JsonSerializer.SerializeToElement(new { headers = Headers(response), raw = body }, Json)), usageCost?.Invoke(body) ?? billedCost?.Invoke(response));

    private bool HasFileUrl(Dictionary<string, JsonElement> fields)
    {
        if (!allowFileUrl || !fields.TryGetValue("file_url", out var url) || url.ValueKind == JsonValueKind.Null) return false;
        if (url.ValueKind != JsonValueKind.String || !Uri.TryCreate(url.GetString(), UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0)
            throw new ProviderRequestException("'file_url' must be an HTTP(S) URL.");
        return true;
    }

    private async Task<HttpResponseMessage> SendAsync(string endpoint, MultipartFormDataContent form, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (maxMultipartBytes is { } limit && form.Headers.ContentLength > limit)
            throw new ProviderRequestException("The multipart request exceeds the provider upload limit.", 413);
        using var client = clients.CreateClient(id);
        return await MediaHttp.SendAsync(client, HttpMethod.Post, endpoint, form, "Bearer", RequiredKey(credentials, id), headers, ct, errorCode);
    }

    private string ApplyQuery(string endpoint, Dictionary<string, JsonElement> fields, string? queryValue = null)
    {
        if (booleanQueryField is null) return endpoint;
        if (fields.Remove(booleanQueryField, out var value)) queryValue ??= value.ToString();
        if (queryValue is null) return endpoint;
        if (!bool.TryParse(queryValue, out var flag)) throw new ProviderRequestException($"'{booleanQueryField}' must be a boolean.");
        return endpoint + $"?{booleanQueryField}={(flag ? "true" : "false")}";
    }

    private static bool IsTextFormat(Dictionary<string, JsonElement> fields)
        => fields.GetValueOrDefault("response_format") is { ValueKind: JsonValueKind.String } format && format.GetString() is "text" or "srt" or "vtt";

    private MultipartFormDataContent Form(string model, Dictionary<string, JsonElement> fields, bool stream,
        string? defaultFormat = null, bool bracketArrays = false)
    {
        var form = new MultipartFormDataContent();
        try
        {
            if (!omitModel) form.Add(new StringContent(model), "model");
            if (stream) form.Add(new StringContent("true"), "stream");
            if (fields.Remove("responseFormat", out var format)) fields.TryAdd("response_format", format);
            if (fields.Remove("timestampGranularities", out var granularities)) fields.TryAdd("timestamp_granularities", granularities);
            prepareFields?.Invoke(fields);
            if (stream && streamingFormats is not null && fields.GetValueOrDefault("response_format") is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } wire
                && (wire.ValueKind != JsonValueKind.String || !streamingFormats.Contains(wire.GetString()!)))
                throw new ProviderRequestException("This response format is not supported for streaming transcription.", 422);
            if (defaultFormat is not null && (fields.ContainsKey("timestamp_granularities") || fields.ContainsKey("timestamp_granularities[]")))
                fields["response_format"] = JsonSerializer.SerializeToElement("verbose_json");
            if (defaultFormat is not null) fields.TryAdd("response_format", JsonSerializer.SerializeToElement(defaultFormat));
            foreach (var (name, value) in fields)
            {
                if (value.ValueKind == JsonValueKind.Undefined || !preserveJsonMultipart && value.ValueKind == JsonValueKind.Null) continue;
                if (value.ValueKind == JsonValueKind.Array && (!preserveJsonMultipart && bracketArrays || name is "timestamp_granularities" or "timestamp_granularities[]"))
                {
                    var field = bracketArrays && !name.EndsWith("[]", StringComparison.Ordinal) ? name + "[]" : name;
                    foreach (var item in value.EnumerateArray()) Add(field, item);
                }
                else Add(name, value);
            }
            return form;
        }
        catch { form.Dispose(); throw; }

        void Add(string name, JsonElement value)
        {
            if (encodeNestedMultipart)
            {
                if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return;
                if (value.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in value.EnumerateObject()) Add($"{name}[{property.Name}]", property.Value);
                    return;
                }
                if (value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in value.EnumerateArray()) Add(name + "[]", item);
                    return;
                }
            }
            form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
        }
    }

    private static double? Number(JsonElement body, string name)
        => Property(body, name) is { ValueKind: JsonValueKind.Number } n ? n.GetDouble() : null;

    private bool IsTranslation(string model) => translationPath is not null && model.EndsWith("/translate", StringComparison.OrdinalIgnoreCase);

    private (string Endpoint, string Model) Route(string model) => IsTranslation(model)
        ? (translationPath!, model[..^"/translate".Length]) : (path, model);

    private bool IsBatchOnly(string model) => IsTranslation(model) && !translationSupportsStreaming
        || batchOnlyModel is not null && model.Equals(batchOnlyModel, StringComparison.OrdinalIgnoreCase);

    private string TranscriptText(JsonElement body) => String(body, "text") ?? transcriptText?.Invoke(body)
        ?? (Property(body, "segments").ValueKind == JsonValueKind.Array
            ? string.Join(" ", Array(Property(body, "segments")).Select(part => String(part, "text")).Where(text => !string.IsNullOrWhiteSpace(text)))
            : throw new JsonException("Missing transcription text."));

    private TranscriptionSegment[] ReadSegments(JsonElement body)
        => (transcriptSegments?.Invoke(body) ?? Array(Property(body, "segments"))).Select(part =>
        {
            var start = Number(part, "start") ?? (acceptPlainText ? Number(part, "start_second") ?? Number(part, "startSecond") : null) ?? 0;
            var end = Number(part, "end") ?? (acceptPlainText ? Number(part, "end_second") ?? Number(part, "endSecond") : null) ?? 0;
            return new TranscriptionSegment { Text = String(part, "text") ?? "", StartSecond = start,
                EndSecond = preserveBatchStreamDetails ? Math.Max(start, end) : end };
        }).ToArray();

    private static TranscriptionResponse ReadSubRip(string body)
    {
        var segments = new List<TranscriptionSegment>();
        foreach (var block in body.ReplaceLineEndings("\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var lines = block.Trim().Split('\n');
            var time = System.Array.FindIndex(lines, line => line.Contains(" --> ", StringComparison.Ordinal));
            if (time < 0 || time == lines.Length - 1) continue;
            var parts = lines[time].Split(" --> ", 2);
            if (!ReadTime(parts[0], out var start) || !ReadTime(parts[1], out var end)) continue;
            segments.Add(new() { Text = string.Join(' ', lines.Skip(time + 1)), StartSecond = start.TotalSeconds, EndSecond = end.TotalSeconds });
        }
        return new() { Text = string.Join(' ', segments.Select(segment => segment.Text)), Segments = segments,
            DurationInSeconds = segments.Count == 0 ? null : segments[^1].EndSecond };

        static bool ReadTime(string text, out TimeSpan time) => TimeSpan.TryParse(text.Trim().Replace(',', '.'), CultureInfo.InvariantCulture, out time);
    }
}
