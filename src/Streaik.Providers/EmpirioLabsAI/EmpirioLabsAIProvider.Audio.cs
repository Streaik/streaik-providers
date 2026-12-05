using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.EmpirioLabsAI;

internal sealed partial class EmpirioLabsAIProvider : ISpeechProvider, IStreamingSpeechEventsProvider,
    ITranscriptionProvider, IStreamingTranscriptionProvider, INativeAudioTranscriptionProvider
{
    private const string SpeechPath = "audio/speech", TranscriptionPath = "audio/transcriptions";
    private static readonly HashSet<string> SpeechFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "voice", "response_format", "output_format", "instructions", "speed", "stream", "stream_format" };
    private static readonly HashSet<string> TranscriptionFields = new(StringComparer.OrdinalIgnoreCase) { "model", "file", "stream" };

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await PostAsync(SpeechPath, SpeechPayload(request), headers, ct);
        var item = PayloadRoot(result.Body);
        if (Array(Property(item, "data")).FirstOrDefault() is { ValueKind: not JsonValueKind.Undefined } first) item = first;
        else if (Array(Property(result.Body, "data")).FirstOrDefault() is { ValueKind: not JsonValueKind.Undefined } outer) item = outer;
        var asset = String(item, "b64_json") ?? String(item, "audio") ?? String(item, "url") ?? String(result.Body, "url")
            ?? throw new JsonException("EmpirioLabsAI returned no speech audio.");
        using var delivery = CreateClient(Assets);
        var (data, mime, _) = await OutputAsync(delivery, asset, AudioMime(String(item, "format") ?? request.ResponseFormat), AudioLimit, ct);
        var content = new ByteArrayContent(Convert.FromBase64String(data)) { Headers = { ContentType = new(mime) } };
        return new SpeechProviderResponse(content, NativeMediaOptions.Metadata(Id, SafeMedia(result.Body)));
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamSpeechCoreAsync(request, false, [], headers, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 } || request.Text.Any(part => part is null || part.Type != "text" || part.Text is null))
            throw new ProviderRequestException("EmpirioLabsAI speech requires ordered text parts.");
        var voice = request.Text[0].Voice ?? request.Voice;
        var local = NativeMediaOptions.ReadScoped(Id, request.Text[0].ProviderOptions, SpeechFields);
        var localJson = JsonSerializer.SerializeToNode(local, Json);
        if (request.Text.Any(part => (part.Voice ?? request.Voice) != voice || !JsonNode.DeepEquals(localJson,
            JsonSerializer.SerializeToNode(NativeMediaOptions.ReadScoped(Id, part.ProviderOptions, SpeechFields), Json))))
            throw new ProviderRequestException("EmpirioLabsAI speech requires one voice and identical provider options across text parts.", 422);
        var options = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, SpeechFields);
        foreach (var field in local) options[field.Key] = field.Value;
        Optional(options, "language", request.Language);
        var warnings = request.OutputFormat?.Rate is null ? new List<object>() : [new { type = "unsupported", feature = "outputFormat.rate" }];
        return StreamSpeechCoreAsync(new() { Model = request.Model, Input = string.Concat(request.Text.Select(part => part.Text)), Voice = voice,
            ResponseFormat = request.OutputFormat?.Type?.Split('/').Last(), Speed = request.Speed, Instructions = request.Instructions,
            AdditionalProperties = options }, request.IncludeRawChunks == true, warnings, headers, ct);
    }

    private async IAsyncEnumerable<StreamingSpeechPart> StreamSpeechCoreAsync(AudioSpeechRequest request, bool includeRaw, List<object> warnings,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (!request.Model.Contains("tts-1-5-mini", StringComparison.OrdinalIgnoreCase) && !request.Model.Contains("tts-1-5-max", StringComparison.OrdinalIgnoreCase))
        {
            using var finished = await SpeakAsync(request, headers, ct);
            yield return new SpeechStreamStartPart { Warnings = [.. warnings, new { type = "other", message = "This model delivers completed audio only." }] };
            var bytes = await finished.Content.ReadAsByteArrayAsync(ct);
            yield return new SpeechAudioPart { Audio = Convert.ToBase64String(bytes), AudioFormat = new() { Type = finished.Content.Headers.ContentType!.MediaType! } };
            yield return new SpeechFinishPart { ProviderMetadata = (finished as SpeechProviderResponse)?.ProviderMetadata };
            yield break;
        }
        using var client = CreateClient();
        using var outbound = new HttpRequestMessage(HttpMethod.Post, SpeechPath + ":stream") { Content = JsonContent.Create(SpeechPayload(request), options: Json) };
        ChatAuth()(outbound.Headers);
        outbound.Headers.Accept.ParseAdd("text/event-stream");
        NativeHttp.ApplyHeaders(outbound, headers);
        using var response = await NativeHttp.SendAsync(client, outbound, ct);
        yield return new SpeechStreamStartPart { Warnings = warnings };
        var bytesSent = 0;
        await foreach (var (eventName, frame) in FramesAsync(response, ct))
        {
            var type = (eventName ?? String(frame, "type"))?.ToLowerInvariant();
            if (type is "audio.error" or "error") throw new IOException("EmpirioLabsAI speech stream failed.");
            if (includeRaw) yield return new SpeechRawPart { RawValue = SafeMedia(frame) };
            if (type == "audio.chunk" && (String(frame, "audio") ?? String(frame, "data") ?? String(frame, "chunk")) is { Length: > 0 } chunk)
            {
                var bytes = Decode(chunk, AudioLimit - bytesSent);
                bytesSent += bytes.Length;
                yield return new SpeechAudioPart { Audio = Convert.ToBase64String(bytes), AudioFormat = new() { Type = AudioMime(request.ResponseFormat) } };
            }
            if (type != "audio.done") continue;
            if (bytesSent == 0) throw new JsonException("EmpirioLabsAI returned no streamed audio.");
            var usage = Property(frame, "usage");
            yield return new SpeechFinishPart { Usage = usage.ValueKind == JsonValueKind.Object ? new() {
                InputTokens = Integer(usage, "input_tokens"), OutputTokens = Integer(usage, "output_tokens"),
                Raw = usage.EnumerateObject().ToDictionary(field => field.Name, field => field.Value) } : null,
                ProviderMetadata = NativeMediaOptions.Metadata(Id, SafeMedia(frame)) };
            yield break;
        }
        throw new IOException("EmpirioLabsAI speech stream ended without completion.");
    }

    private static Dictionary<string, JsonElement> SpeechPayload(AudioSpeechRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("EmpirioLabsAI speech requires text.");
        var fields = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechFields);
        Set(fields, "model", request.Model);
        Set(fields, "input", request.Input);
        Optional(fields, "voice", request.Voice);
        Optional(fields, "output_format", request.ResponseFormat);
        Optional(fields, "instructions", request.Instructions);
        Optional(fields, "speed", request.Speed);
        return fields;
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = NativeMediaOptions.ReadScoped(Id, options, TranscriptionFields);
        Optional(fields, "language", language);
        var result = await TranscribeJobAsync(model, audio, mediaType, fileName, fields, headers, ct);
        return Transcription(result, model);
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var file = request.Files.GetFile("file") ?? throw new ProviderRequestException("EmpirioLabsAI transcription requires an audio file.");
        if (file.Length > AudioLimit) throw new ProviderRequestException("EmpirioLabsAI audio is too large.", 413);
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (key, value) in request)
        {
            var name = key.EndsWith("[]", StringComparison.Ordinal) ? key[..^2] : key;
            if (TranscriptionFields.Contains(name)) continue;
            if (name == Id)
            {
                try { fields[name] = JsonSerializer.Deserialize<JsonElement>(value.ToString(), Json); }
                catch (JsonException) { throw new ProviderRequestException("Invalid EmpirioLabsAI transcription options."); }
            }
            else if (name == "timestamp_granularities" || value.Count > 1) Set(fields, name, value.ToArray());
            else Set(fields, name, value.ToString());
        }
        var options = NativeMediaOptions.Read(Id, fields, TranscriptionFields);
        var format = request["response_format"].ToString();
        Set(options, "response_format", format is "" or "text" ? "json" : format);
        await using var audio = file.OpenReadStream();
        var result = await TranscribeJobAsync(model, audio, file.ContentType, file.FileName, options, headers, ct);
        var body = SafeMedia(result.Body);
        var root = PayloadRoot(body);
        var text = String(root, "text") ?? String(body, "text") ?? throw new JsonException("EmpirioLabsAI returned no transcript.");
        if (request["stream"].ToString().Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            var delta = JsonSerializer.Serialize(new { type = "transcript.text.delta", delta = text }, Json);
            var done = Copy(root)!.AsObject();
            done["type"] = "transcript.text.done";
            done["text"] = text;
            return Reply($"data: {delta}\n\ndata: {done.ToJsonString(Json)}\n\n", "text/event-stream");
        }
        return format == "text" ? Reply(text, "text/plain") : Reply(root.GetRawText(), "application/json");

        static HttpResponseMessage Reply(string body, string media) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, media) };
    }

    public async IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var media = request.InputAudioFormat?.Type ?? throw new ProviderRequestException("EmpirioLabsAI transcription requires an audio format.");
        var data = request.Audio;
        if (data.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = data.IndexOf(',');
            if (comma is < 12 or > 96 || !data[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                throw new ProviderRequestException("Invalid EmpirioLabsAI audio data URL.");
            data = data[(comma + 1)..];
        }
        byte[] bytes;
        try { bytes = Decode(data, AudioLimit); }
        catch (JsonException) { throw new ProviderRequestException("Invalid or oversized EmpirioLabsAI audio."); }
        await using var audio = new MemoryStream(bytes);
        var mime = media.Contains('/') ? media : AudioMime(media);
        yield return new TranscriptionStreamStartPart { Warnings = [new { type = "other", message = "EmpirioLabsAI delivers completed transcripts only." }] };
        var result = await TranscribeAsync(request.Model, audio, mime, "audio." + mime.Split('/').Last(), null, request.ProviderOptions, headers, ct);
        yield return new TranscriptionResponseMetadataPart { Timestamp = result.Response!.Timestamp, ModelId = result.Response.ModelId,
            Body = result.Response.Body, Headers = result.Response.Headers };
        if (request.IncludeRawChunks == true) yield return new TranscriptionRawPart { RawValue = result.Response.Body };
        if (result.Text.Length > 0) yield return new TranscriptionDeltaPart { Delta = result.Text, ProviderMetadata = result.ProviderMetadata };
        yield return new TranscriptionFinalPart { Text = result.Text, StartSecond = 0, EndSecond = result.DurationInSeconds, ProviderMetadata = result.ProviderMetadata };
        yield return new TranscriptionFinishPart { Text = result.Text, Language = result.Language, DurationInSeconds = result.DurationInSeconds,
            Segments = result.Segments, ProviderMetadata = result.ProviderMetadata };
    }

    private async Task<Result> TranscribeJobAsync(string model, Stream audio, string media, string fileName, Dictionary<string, JsonElement> fields,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(model), "model");
        foreach (var (name, value) in fields)
            if (value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
        AddFile(form, "file", audio, media, fileName);
        return await CompleteJobAsync(await ReadAsync(HttpMethod.Post, TranscriptionPath, form, headers, ct), headers, ct);
    }

    private TranscriptionResponse Transcription(Result result, string model)
    {
        var safe = SafeMedia(result.Body);
        var root = PayloadRoot(safe);
        var text = String(root, "text") ?? String(safe, "text") ?? throw new JsonException("EmpirioLabsAI returned no transcript.");
        return new() { Text = text, Language = String(root, "language"), DurationInSeconds = Number(root, "duration"),
            Segments = Array(Property(root, "segments")).Select(item => new TranscriptionSegment { Text = String(item, "text") ?? "",
                StartSecond = Number(item, "start") ?? 0, EndSecond = Number(item, "end") ?? 0 }).ToArray(),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, safe), Response = new() { ModelId = model, Headers = result.Headers, Timestamp = DateTime.UtcNow, Body = safe } };
    }

    private static string AudioMime(string? format) => format?.Split('/').Last().ToLowerInvariant() switch
    { "wav" or "wave" or "x-wav" => "audio/wav", "ogg" or "opus" or "ogg_opus" => "audio/ogg", "flac" => "audio/flac", "pcm" => "audio/pcm",
        "webm" => "audio/webm", "m4a" or "mp4" => "audio/mp4", _ => "audio/mpeg" };

    private static async IAsyncEnumerable<(string? Event, JsonElement Data)> FramesAsync(HttpResponseMessage response, [EnumeratorCancellation] CancellationToken ct)
    {
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream") throw new JsonException("Expected EmpirioLabsAI SSE.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        string? name = null;
        var data = new StringBuilder();
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.StartsWith("event:", StringComparison.Ordinal)) name = line[6..].Trim();
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (data.Length != 0) data.Append('\n');
                data.Append(line.AsSpan(5).TrimStart());
                if (data.Length > 2_000_000) throw new IOException("EmpirioLabsAI event exceeds the size limit.");
            }
            else if (line.Length == 0)
            {
                if (data.Length > 0)
                {
                    var wire = data.ToString();
                    if (wire == "[DONE]") yield break;
                    yield return (name, JsonSerializer.Deserialize<JsonElement>(wire, Json));
                }
                data.Clear();
                name = null;
            }
        }
        if (data.Length > 0 && data.ToString() != "[DONE]") yield return (name, JsonSerializer.Deserialize<JsonElement>(data.ToString(), Json));
    }
}
