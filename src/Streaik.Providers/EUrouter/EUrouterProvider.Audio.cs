using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.EUrouter;

internal sealed partial class EUrouterProvider : ISpeechProvider, IStreamingSpeechEventsProvider,
    ITranscriptionProvider, IStreamingTranscriptionProvider, INativeAudioTranscriptionProvider
{
    private const int AudioLimit = 25 * 1024 * 1024;
    private const string SpeechPath = "audio/speech", TranscriptionPath = "audio/transcriptions";
    private static readonly HashSet<string> TranscriptionFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "file", "input_audio", "stream", "response_format" };
    private static readonly HashSet<string> SpeechFields = new(StringComparer.OrdinalIgnoreCase) { "model", "input", "stream", "stream_format" };

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        var response = await SendAudioAsync(client, SpeechPath, SpeechPayload(request, "audio"), headers, false, ct);
        response.Content.Headers.ContentType ??= new(AudioMime(request.ResponseFormat));
        return response;
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamSpeechCoreAsync(request, false, [], headers, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 } || request.Text.Any(part => part is null || part.Type != "text" || part.Text is null))
            throw new ProviderRequestException("EUrouter speech requires ordered text parts.");
        var voice = request.Text[0].Voice ?? request.Voice;
        var local = NativeMediaOptions.ReadScoped(Id, request.Text[0].ProviderOptions, SpeechFields);
        var localJson = JsonSerializer.SerializeToNode(local, Json);
        if (request.Text.Any(part => (part.Voice ?? request.Voice) != voice || !JsonNode.DeepEquals(localJson,
            JsonSerializer.SerializeToNode(NativeMediaOptions.ReadScoped(Id, part.ProviderOptions, SpeechFields), Json))))
            throw new ProviderRequestException("EUrouter speech requires one voice and identical provider options across text parts.", 422);
        var options = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, SpeechFields);
        foreach (var (field, value) in local) options[field] = value;
        List<object> warnings = [];
        if (request.Language is not null) warnings.Add(new { type = "unsupported", feature = "language" });
        if (request.OutputFormat?.Rate is not null) warnings.Add(new { type = "unsupported", feature = "outputFormat.rate" });
        return StreamSpeechCoreAsync(new() { Model = request.Model, Input = string.Concat(request.Text.Select(part => part.Text)),
            Voice = voice, ResponseFormat = request.OutputFormat?.Type is { } format ? InputFormat(format, null) : null, Speed = request.Speed,
            Instructions = request.Instructions, AdditionalProperties = options }, request.IncludeRawChunks == true, warnings, headers, ct);
    }

    private async IAsyncEnumerable<StreamingSpeechPart> StreamSpeechCoreAsync(AudioSpeechRequest request, bool includeRaw,
        List<object> warnings, IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        using var response = await SendAudioAsync(client, SpeechPath, SpeechPayload(request, "sse"), headers, true, ct);
        RequireSse(response);
        yield return new SpeechStreamStartPart { Warnings = warnings };
        var key = ApiKey();
        await foreach (var part in NativeHttp.ReadSseAsync<JsonElement>(response, Json, static part => String(part, "type") is "speech.audio.done" or "error", ct))
        {
            var type = String(part, "type");
            if (type == "error") throw new IOException("EUrouter speech stream failed.");
            if (includeRaw) yield return new SpeechRawPart { RawValue = NativeMediaOptions.SafeResult(part, key) };
            if (type == "speech.audio.delta" && String(part, "audio") is { Length: > 0 } audio)
                yield return new SpeechAudioPart { Audio = audio, AudioFormat = new() { Type = AudioMime(request.ResponseFormat) } };
            if (type != "speech.audio.done") continue;
            var usage = Property(part, "usage");
            yield return new SpeechFinishPart { Usage = usage.ValueKind == JsonValueKind.Object
                ? new() { InputTokens = (int?)Number(usage, "input_tokens"), OutputTokens = (int?)Number(usage, "output_tokens"),
                    Raw = usage.EnumerateObject().ToDictionary(field => field.Name, field => field.Value) } : null,
                ProviderMetadata = NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeResult(part, key)) };
            yield break;
        }
        throw new IOException("EUrouter speech stream ended without completion.");
    }

    private static Dictionary<string, JsonElement> SpeechPayload(AudioSpeechRequest request, string transport)
    {
        if (string.IsNullOrWhiteSpace(request.Input) || request.Input.Length > 4096 || request.Speed is < 0.25 or > 4)
            throw new ProviderRequestException("EUrouter speech requires 1–4096 characters and speed between 0.25 and 4.");
        var payload = NativeOptionsPayload.Build(request, Id, Json);
        payload.Remove("stream");
        NativeMediaOptions.Set(payload, "stream_format", transport);
        return payload;
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = NativeMediaOptions.ReadScoped(Id, options, TranscriptionFields);
        if (language is not null) NativeMediaOptions.Set(fields, "language", language);
        var payload = TranscriptPayload(fields, model, await BoundedBase64Async(audio, AudioLimit, ct), InputFormat(mediaType, fileName), false);
        using var client = CreateClient();
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, TranscriptionPath, payload, ChatAuth(), headers, Json, ct);
        return Transcript(NativeMediaOptions.SafeResult(body, ApiKey()), model, SafeHeaders(upstream));
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var file = request.Files.GetFile("file") ?? throw new ProviderRequestException("EUrouter transcription requires an audio file.");
        var stream = request["stream"].ToString().Equals("true", StringComparison.OrdinalIgnoreCase);
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (key, value) in request)
        {
            var name = key.EndsWith("[]", StringComparison.Ordinal) ? key[..^2] : key;
            if (TranscriptionFields.Contains(name)) continue;
            if (name == Id || name == "chunking_strategy" && value.ToString().StartsWith('{'))
            {
                try { fields[name] = JsonSerializer.Deserialize<JsonElement>(value.ToString(), Json); }
                catch (JsonException) { throw new ProviderRequestException($"Invalid EUrouter transcription field '{name}'."); }
            }
            else if (name == "temperature")
            {
                if (!double.TryParse(value.ToString(), System.Globalization.CultureInfo.InvariantCulture, out var temperature) || !double.IsFinite(temperature))
                    throw new ProviderRequestException("Invalid EUrouter transcription temperature.");
                NativeMediaOptions.Set(fields, name, temperature);
            }
            else if (name is "timestamp_granularities" or "include") NativeMediaOptions.Set(fields, name, value.ToArray());
            else NativeMediaOptions.Set(fields, name, value.ToString());
        }
        var payload = NativeMediaOptions.Read(Id, fields, TranscriptionFields);
        await using var audio = file.OpenReadStream();
        TranscriptPayload(payload, model, await BoundedBase64Async(audio, AudioLimit, ct), InputFormat(file.ContentType, file.FileName), stream);
        using var client = CreateClient();
        var format = request["response_format"].ToString();
        if (format is not ("" or "json" or "verbose_json" or "text" or "srt" or "vtt" or "diarized_json"))
            throw new ProviderRequestException("Unsupported EUrouter transcription response format.");
        if (stream && format is not ("" or "json")) throw new ProviderRequestException("EUrouter streaming transcription requires JSON.");
        if (format is "srt" or "vtt" or "diarized_json") NativeMediaOptions.Set(payload, "response_format", format);
        var response = await SendAudioAsync(client, TranscriptionPath, payload, headers, stream, ct);
        if (response.Content.Headers.ContentType?.MediaType != "application/json") return response;
        using (response)
        {
            var body = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), ApiKey());
            var wire = body.GetRawText();
            var mime = "application/json";
            if (format == "text" || stream)
            {
                var text = Transcript(body, model, null).Text;
                if (stream)
                {
                    var done = Copy(body)!.AsObject();
                    done["type"] = "transcript.text.done";
                    done["text"] = text;
                    wire = $"data: {JsonSerializer.Serialize(new { type = "transcript.text.delta", delta = text }, Json)}\n\ndata: {done.ToJsonString(Json)}\n\n";
                    mime = "text/event-stream";
                }
                else { wire = text; mime = "text/plain"; }
            }
            return new(System.Net.HttpStatusCode.OK) { Content = new StringContent(wire, Encoding.UTF8, mime) };
        }
    }

    public async IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var media = request.InputAudioFormat?.Type ?? throw new ProviderRequestException("EUrouter transcription requires an input audio format.");
        var data = request.Audio;
        if (data.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = data.IndexOf(',');
            if (comma < 0 || !data[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                throw new ProviderRequestException("Invalid EUrouter audio data URL.");
            data = data[(comma + 1)..];
        }
        if (data.Length == 0 || data.Length > (AudioLimit + 2) / 3 * 4) throw new ProviderRequestException("Invalid EUrouter audio size.");
        try { if (Convert.FromBase64String(data).Length > AudioLimit) throw new FormatException(); }
        catch (FormatException) { throw new ProviderRequestException("Invalid EUrouter audio data."); }
        var fields = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, TranscriptionFields);
        using var client = CreateClient();
        using var response = await SendAudioAsync(client, TranscriptionPath, TranscriptPayload(fields, request.Model, data, InputFormat(media, null), true), headers, true, ct);
        yield return new TranscriptionStreamStartPart { Warnings = request.InputAudioFormat?.Rate is null ? [] : [new { type = "unsupported", feature = "inputAudioFormat.rate" }] };
        var key = ApiKey();
        JsonElement done = default;
        var text = new StringBuilder();
        if (response.Content.Headers.ContentType?.MediaType == "application/json")
            done = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
        else
        {
            RequireSse(response);
            await foreach (var raw in NativeHttp.ReadSseAsync<JsonElement>(response, Json, static part => String(part, "type") is "transcript.text.done" or "error", ct))
            {
                var frame = NativeMediaOptions.SafeResult(raw, key);
                var type = String(frame, "type");
                if (type == "error") throw new IOException("EUrouter transcription stream failed.");
                if (request.IncludeRawChunks == true) yield return new TranscriptionRawPart { RawValue = frame };
                if (type == "transcript.text.delta" && String(frame, "delta") is { Length: > 0 } delta)
                {
                    text.Append(delta);
                    yield return new TranscriptionDeltaPart { Delta = delta, ProviderMetadata = NativeMediaOptions.Metadata(Id, frame) };
                }
                if (type == "transcript.text.done" || type is null && String(frame, "text") is not null) { done = frame; break; }
            }
        }
        if (done.ValueKind != JsonValueKind.Object) throw new IOException("EUrouter transcription stream ended without completion.");
        var result = Transcript(done, request.Model, NativeHttp.SafeResponseMetadataHeaders(response), text.ToString());
        if (text.Length == 0 && result.Text.Length > 0) yield return new TranscriptionDeltaPart { Delta = result.Text, ProviderMetadata = result.ProviderMetadata };
        yield return new TranscriptionFinalPart { Text = result.Text, EndSecond = result.DurationInSeconds, ProviderMetadata = result.ProviderMetadata };
        yield return new TranscriptionFinishPart { Text = result.Text, Language = result.Language, DurationInSeconds = result.DurationInSeconds,
            Segments = result.Segments, ProviderMetadata = result.ProviderMetadata };
    }

    private static TranscriptionResponse Transcript(JsonElement body, string model, Dictionary<string, string>? headers, string? fallback = null)
    {
        var segments = Array(Property(body, "segments")).Select(part => new TranscriptionSegment { Text = String(part, "text") ?? "",
            StartSecond = Number(part, "start") ?? 0, EndSecond = Number(part, "end") ?? 0 }).ToArray();
        return new() { Text = String(body, "text") ?? (segments.Length == 0 ? fallback ?? throw new JsonException("Missing EUrouter transcript.")
                : string.Join(' ', segments.Select(part => part.Text))), Language = String(body, "language"), DurationInSeconds = Number(body, "duration"),
            Segments = segments, ProviderMetadata = NativeMediaOptions.Metadata(Id, body), Response = new() { ModelId = model, Body = body,
                Timestamp = DateTime.UtcNow, Headers = headers } };
    }

    private static Dictionary<string, JsonElement> TranscriptPayload(Dictionary<string, JsonElement> fields, string model, string data, string format, bool stream)
    {
        NativeMediaOptions.Set(fields, "model", model);
        NativeMediaOptions.Set(fields, "input_audio", new { data, format });
        NativeMediaOptions.Set(fields, "response_format", stream ? "json" : "verbose_json");
        NativeMediaOptions.Set(fields, "stream", stream);
        return fields;
    }

    private async Task<HttpResponseMessage> SendAudioAsync(HttpClient client, string path, Dictionary<string, JsonElement> payload,
        IReadOnlyDictionary<string, string> headers, bool stream, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(payload, options: Json) };
        NativeHttp.ApplyHeaders(request, headers);
        ChatAuth()(request.Headers);
        if (stream) request.Headers.Accept.ParseAdd("text/event-stream");
        return await NativeHttp.SendAsync(client, request, ct);
    }

    private static void RequireSse(HttpResponseMessage response)
    {
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream") throw new JsonException("Expected EUrouter audio SSE.");
    }

    private static double? Number(JsonElement body, string name) => Property(body, name) is { ValueKind: JsonValueKind.Number } n ? n.GetDouble() : null;
    private static string InputFormat(string media, string? file) => Path.GetExtension(file) is { Length: > 1 } extension ? extension[1..].ToLowerInvariant()
        : media.Split(';')[0].Trim().ToLowerInvariant() switch { "audio/mpeg" => "mp3", "audio/mp4" or "audio/x-m4a" => "m4a",
            "audio/x-wav" => "wav", "application/octet-stream" or "" => "wav", var other => other.Split('/').Last() };
    private static string AudioMime(string? format) => format?.Split('/').Last().ToLowerInvariant() switch
    { "wav" or "x-wav" => "audio/wav", "opus" => "audio/opus", "aac" => "audio/aac", "flac" => "audio/flac", "pcm" => "audio/pcm", _ => "audio/mpeg" };
}
