using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class ReadAloudAIProvider
{
    private static readonly HashSet<string> TranscriptControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "file", "stream", "response_format" };
    private static readonly HashSet<string> WorkerFields = new(StringComparer.OrdinalIgnoreCase)
        { "format", "word_timestamps", "diarize", "max_speakers", "keyterm", "dict_mode", "keyterms_json", "guard" };

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = NativeMediaOptions.Read(Id, options, TranscriptControls);
        if (!string.IsNullOrWhiteSpace(language)) NativeMediaOptions.Set(fields, "language", language);
        var (body, metadataHeaders) = await TranscribeFileAsync(model, audio, mediaType, fileName, fields, headers, ct);
        return new()
        {
            Text = TranscriptText(body), Language = String(body, "language") ?? String(body, "language_code"),
            DurationInSeconds = Number(body, "duration") ?? Number(body, "audio_duration_secs"),
            Segments = Array(Property(body, "segments")).Select(part => new TranscriptionSegment
            {
                Text = String(part, "text") ?? "", StartSecond = Number(part, "start") ?? 0, EndSecond = Number(part, "end") ?? 0
            }).ToArray(),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, body),
            Response = new() { ModelId = model, Body = body, Headers = metadataHeaders, Timestamp = DateTime.UtcNow }
        };
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Files.Count != 1 || request.Files.GetFile("file") is not { Length: > 0 } file)
            throw new ProviderRequestException("ReadAloud requires one nonempty audio file.");
        if (string.Equals(request["stream"], "true", StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("ReadAloud supports batch transcription on this route.", 422);
        var format = request["response_format"].ToString();
        if (format is not ("" or "json" or "verbose_json" or "text"))
            throw new ProviderRequestException("ReadAloud supports json, verbose_json and text transcription responses.", 422);

        var options = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, values) in request)
        {
            if (TranscriptControls.Contains(name)) continue;
            if (name is "providerOptions" or Id)
            {
                try { options[name] = JsonSerializer.Deserialize<JsonElement>(values.ToString()); }
                catch (JsonException) { throw new ProviderRequestException($"'{name}' must be valid JSON."); }
            }
            else options[name] = values.Count > 1 ? JsonSerializer.SerializeToElement(values.ToArray()) : JsonSerializer.SerializeToElement(values.ToString());
        }
        var fields = NativeMediaOptions.Read(Id, options, TranscriptControls);
        await using var audio = file.OpenReadStream();
        var (body, metadataHeaders) = await TranscribeFileAsync(model, audio, file.ContentType, file.FileName, fields, headers, ct);
        var text = TranscriptText(body);
        var result = ToObject(body);
        if (format == "verbose_json")
        {
            if (Number(body, "audio_duration_secs") is { } duration) result["duration"] ??= duration;
            if (String(body, "language_code") is { } language) result["language"] ??= language;
            result["task"] = "transcribe";
            if (result["words"] is JsonArray words)
                foreach (var word in words.OfType<JsonObject>())
                    word["word"] ??= word["text"]?.DeepClone();
        }
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        { Content = format == "text" ? new StringContent(text, Encoding.UTF8, "text/plain") : JsonContent.Create(result, options: Json) };
        if (metadataHeaders.TryGetValue("x-compat-ignored", out var ignored)) response.Headers.TryAddWithoutValidation("x-compat-ignored", ignored);
        return response;
    }

    private async Task<(JsonElement Body, Dictionary<string, string> Headers)> TranscribeFileAsync(string model, Stream audio, string mediaType,
        string fileName, Dictionary<string, JsonElement> fields, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Select ReadAloud Speech to Text.", 422);
        var key = RequiredKey(credentials, Id);
        if (fields.Remove("timestamp_granularities", out var timestamps) || fields.Remove("timestamp_granularities[]", out timestamps))
        {
            var items = timestamps.ValueKind == JsonValueKind.Array ? Array(timestamps) : [timestamps];
            if (items.Any(item => item.ValueKind != JsonValueKind.String || item.GetString() != "word"))
                throw new ProviderRequestException("ReadAloud's compatibility endpoint supports word timestamps only.", 422);
            fields.TryAdd("timestamps_granularity", JsonSerializer.SerializeToElement("word"));
        }
        // An explicitly disabled diarizer should not force authorization on a separate worker.
        if (fields.TryGetValue("diarize", out var diarize) && (diarize.ValueKind is JsonValueKind.Null or JsonValueKind.False
                || diarize.ValueKind == JsonValueKind.String && string.Equals(diarize.GetString(), "false", StringComparison.OrdinalIgnoreCase)))
            fields.Remove("diarize");
        if (fields.Remove("language", out var language) && language.ValueKind != JsonValueKind.Null)
        {
            if (language.ValueKind != JsonValueKind.String) throw new ProviderRequestException("ReadAloud language must be a string.");
            var locale = language.GetString();
            if (!string.IsNullOrWhiteSpace(locale))
            {
                if (fields.Keys.Any(WorkerFields.Contains)) NativeMediaOptions.Set(fields, "language", locale);
                else if (!locale.Equals("auto", StringComparison.OrdinalIgnoreCase)) fields.TryAdd("language_code", language);
            }
        }

        using var client = clients.CreateClient(Id);
        if (fields.Keys.Any(WorkerFields.Contains))
            return await TranscribeWithWorkerAsync(client, audio, mediaType, fileName, fields, key, ct);
        if (fields.ContainsKey("num_speakers") || fields.ContainsKey("detect_speaker_roles") || fields.ContainsKey("diarization"))
            throw new ProviderRequestException("Use ReadAloud's diarize and max_speakers options to request speaker labels.", 422);
        fields.TryAdd("model_id", JsonSerializer.SerializeToElement("scribe_v3"));
        using var form = new MultipartFormDataContent();
        AddFields(form, ToObject(fields));
        AddFile(form, "file", audio, mediaType, fileName);
        using var request = new HttpRequestMessage(HttpMethod.Post, "v1/speech-to-text") { Content = form };
        request.Headers.Add("xi-api-key", key);
        NativeHttp.ApplyHeaders(request, headers);
        using var response = await NativeHttp.SendAsync(client, request, ct);
        return await ReadResultAsync(response, key, ct);
    }

    private static async Task<(JsonElement, Dictionary<string, string>)> TranscribeWithWorkerAsync(HttpClient client, Stream audio, string mediaType,
        string fileName, Dictionary<string, JsonElement> fields, string key, CancellationToken ct)
    {
        if (fields.Keys.Any(name => !WorkerFields.Contains(name) && name != "language"))
            throw new ProviderRequestException("ReadAloud native transcription options cannot be combined with Scribe options.", 422);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        ct = deadline.Token;
        using var authorize = new HttpRequestMessage(HttpMethod.Post, "stt/authorize") { Content = JsonContent.Create(new { key }, options: Json) };
        using var auth = await client.SendAsync(authorize, HttpCompletionOption.ResponseHeadersRead, ct);
        CheckWorkerResponse(auth, "ReadAloud transcription authorization failed.");
        var lease = await NativeHttp.ReadAsync<JsonElement>(auth, Json, ct);
        if (String(lease, "url") is not { Length: > 0 and <= 512 } value || value.Contains(key, StringComparison.Ordinal)
            || !Uri.TryCreate(value, UriKind.Absolute, out var origin) || !Trusted(origin, "https") || origin.AbsolutePath != "/" || origin.Query.Length != 0
            || String(lease, "token") is not { Length: > 0 and <= 4096 } token || token.Contains(key, StringComparison.Ordinal)
            || token.StartsWith("rtts_", StringComparison.OrdinalIgnoreCase) || token.Any(c => c is < '!' or > '~'))
            throw new ProviderRequestException("ReadAloud returned untrusted transcription credentials.", 502);

        using var form = new MultipartFormDataContent();
        foreach (var (name, field) in fields)
        {
            if (field.ValueKind == JsonValueKind.Null) continue;
            if (name == "keyterm" && field.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in Array(field))
                {
                    if (entry.ValueKind != JsonValueKind.String) throw new ProviderRequestException("ReadAloud keyterms must be strings.");
                    form.Add(new StringContent(entry.GetString()!), name);
                }
            }
            else form.Add(new StringContent(field.ValueKind == JsonValueKind.String ? field.GetString()! : field.GetRawText()), name);
        }
        AddFile(form, "file", audio, mediaType, fileName);
        var target = new Uri(origin, "/v1/stt");
        for (var hop = 0; hop <= 16; hop++)
        {
            using var request = new HttpRequestMessage(hop == 0 ? HttpMethod.Post : HttpMethod.Get, target) { Content = hop == 0 ? form : null };
            request.Headers.Authorization = new("Bearer", token);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode != HttpStatusCode.SeeOther)
            {
                CheckWorkerResponse(response, "ReadAloud transcription failed.");
                return await ReadResultAsync(response, key, ct, token);
            }
            if (response.Headers.Location is not { } location || !Uri.TryCreate(target, location, out var next)
                || !Trusted(next, "https") || next.IdnHost != origin.IdnHost || next.AbsoluteUri.Contains(key, StringComparison.Ordinal))
                throw new ProviderRequestException("ReadAloud returned an untrusted transcription redirect.", 502);
            target = next;
            if (response.Headers.RetryAfter?.Delta is { } delay && delay > TimeSpan.Zero)
                await Task.Delay(delay < TimeSpan.FromSeconds(30) ? delay : TimeSpan.FromSeconds(30), ct);
        }
        throw new ProviderRequestException("ReadAloud transcription did not complete after polling.", 504);
    }

    private static void CheckWorkerResponse(HttpResponseMessage response, string message)
    {
        if (!response.IsSuccessStatusCode) throw new ProviderRequestException(message,
            (int)response.StatusCode is >= 400 and <= 599 ? (int)response.StatusCode : 502);
    }

    private static async Task<(JsonElement, Dictionary<string, string>)> ReadResultAsync(HttpResponseMessage response, string key, CancellationToken ct,
        string? token = null)
    {
        var body = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
        if (token is not null) body = NativeMediaOptions.SafeResult(body, token);
        var headers = NativeHttp.SafeResponseMetadataHeaders(response);
        if (response.Headers.TryGetValues("x-compat-ignored", out var ignored)) headers["x-compat-ignored"] = string.Join(", ", ignored);
        return (body, headers);
    }

    private static string TranscriptText(JsonElement body) => String(body, "text") ?? throw new JsonException("ReadAloud did not return transcript text.");
    private static double? Number(JsonElement body, string name) => Property(body, name) is { ValueKind: JsonValueKind.Number } value
        && value.TryGetDouble(out var number) ? number : null;
}
