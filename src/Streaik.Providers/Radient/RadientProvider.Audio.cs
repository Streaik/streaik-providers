using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.Core.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Radient;

internal sealed partial class RadientProvider : ISpeechProvider, IStreamingSpeechEventsProvider,
    ITranscriptionProvider, IRawAudioTranscriptionProvider, IStreamingTranscriptionProvider
{
    private const int AudioLimit = 25 * 1024 * 1024;
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase) { "model", "input", "stream", "stream_format" };
    private static readonly HashSet<string> TranscriptionControls = new(StringComparer.OrdinalIgnoreCase) { "model", "file", "audio", "stream" };

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Radient requires speech input.");
        var body = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechControls, legacyMetadata: true);
        NativeMediaOptions.Set(body, "model", request.Model);
        NativeMediaOptions.Set(body, "input", request.Input);
        if (request.Voice is { } voice) NativeMediaOptions.Set(body, "voice", voice);
        if (request.Speed is { } speed) NativeMediaOptions.Set(body, "speed", speed);
        if (request.Instructions is { } instructions) NativeMediaOptions.Set(body, "instructions", instructions);
        var format = SpeechWire.Format(request.ResponseFormat ?? StringField(body, "response_format"));
        if (request.ResponseFormat is not null) NativeMediaOptions.Set(body, "response_format", format);
        var key = ApiKey();
        var response = await SpeechWire.SendAsync(CreateClient(), Id, body, Bearer(key), headers, format, false, ct, path: "speech",
            responseHeaders: upstream => HttpSpeechAudio.Headers(upstream, key, "x-request-id"));
        try
        {
            if (response.Content.Headers.ContentType?.MediaType is not { } mime
                || !mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) && mime != "application/octet-stream")
                throw new JsonException("Radient did not return speech audio.");
            await response.Content.LoadIntoBufferAsync(AudioLimit, ct);
            if (response.Content.Headers.ContentLength == 0) throw new JsonException("Radient returned empty speech audio.");
            return response;
        }
        catch { response.Dispose(); throw; }
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeechParts(request, [], headers, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 } || request.Text.Any(part => part?.Type != "text" || part.Text is null))
            throw new ProviderRequestException("Radient speech requires text parts.");
        var voice = request.Text[0].Voice ?? request.Voice;
        var local = NativeMediaOptions.ReadScoped(Id, request.Text[0].ProviderOptions, SpeechControls);
        var first = JsonSerializer.SerializeToElement(local, Json);
        if (request.Text.Any(part => (part.Voice ?? request.Voice) != voice || !JsonElement.DeepEquals(first,
            JsonSerializer.SerializeToElement(NativeMediaOptions.ReadScoped(Id, part.ProviderOptions, SpeechControls), Json))))
            throw new ProviderRequestException("Radient supports one voice and configuration per speech request.", 422);
        var options = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, SpeechControls);
        foreach (var (name, value) in local) NativeMediaOptions.Set(options, name, value);
        if (request.Language is { } language) NativeMediaOptions.Set(options, "language", language);
        List<object> warnings = request.OutputFormat?.Rate is null ? [] : [new { type = "unsupported", feature = "outputFormat.rate" }];
        return SpeechParts(new() { Model = request.Model, Input = string.Concat(request.Text.Select(part => part.Text)), Voice = voice,
            ResponseFormat = request.OutputFormat?.Type, Speed = request.Speed, Instructions = request.Instructions,
            AdditionalProperties = options }, warnings, headers, ct);
    }

    private async IAsyncEnumerable<StreamingSpeechPart> SpeechParts(AudioSpeechRequest request, List<object> warnings,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var response = await SpeakAsync(request, headers, ct);
        yield return new SpeechStreamStartPart { Warnings = [.. warnings, new { type = "other", message = "Radient delivers completed audio only." }] };
        await using var audio = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[16384];
        while (await audio.ReadAsync(buffer, ct) is > 0 and var length)
            yield return new SpeechAudioPart { Audio = Convert.ToBase64String(buffer, 0, length), AudioFormat = new() { Type = response.Content.Headers.ContentType!.MediaType! } };
        yield return new SpeechFinishPart { ProviderMetadata = (response as SpeechProviderResponse)?.ProviderMetadata };
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = NativeMediaOptions.Read(Id, options, TranscriptionControls, legacyMetadata: true);
        if (!string.IsNullOrWhiteSpace(language)) NativeMediaOptions.Set(fields, "language", language);
        var (body, responseHeaders) = await ReadTranscriptAsync(model, audio, mediaType, fileName, fields, headers, ct);
        return new() { Text = String(body, "text")!, Language = String(body, "language") ?? StringField(fields, "language"),
            DurationInSeconds = Number(body, "duration"),
            Segments = Array(Property(body, "segments")).Select(segment => new TranscriptionSegment { Text = String(segment, "text") ?? "",
                StartSecond = Number(segment, "start") ?? 0, EndSecond = Number(segment, "end") ?? 0 }).ToArray(),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, body),
            Response = new() { ModelId = model, Timestamp = DateTime.UtcNow, Body = body, Headers = responseHeaders } };
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var file = request.Files.GetFile("file") ?? throw new ProviderRequestException("Radient requires an audio file.");
        if (request.Files.Count != 1 || file.Length is <= 0 or > AudioLimit)
            throw new ProviderRequestException("Radient requires one nonempty audio file up to 25 MB.", file.Length > AudioLimit ? 413 : 400);
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (name, value) in request)
        {
            if (TranscriptionControls.Contains(name)) continue;
            if (name is Id or "providerOptions" or "providerMetadata")
            {
                try { using var json = JsonDocument.Parse(value.ToString()); fields[name] = json.RootElement.Clone(); }
                catch (JsonException) { throw new ProviderRequestException("Invalid Radient transcription options."); }
            }
            else fields[name] = value.Count > 1 ? JsonSerializer.SerializeToElement(value.ToArray()) : JsonSerializer.SerializeToElement(value.ToString());
        }
        var options = NativeMediaOptions.Read(Id, fields, TranscriptionControls, legacyMetadata: true);
        foreach (var name in new[] { "response_format", "prompt", "temperature", "language" })
            if (fields.TryGetValue(name, out var value)) NativeMediaOptions.Set(options, name, value);
        await using var audio = file.OpenReadStream();
        var (body, _) = await ReadTranscriptAsync(model, audio, file.ContentType, file.FileName, options, headers, ct);
        var text = String(body, "text")!;
        if (string.Equals(request["stream"], "true", StringComparison.OrdinalIgnoreCase))
        {
            var delta = text.Length == 0 ? "" : $"data: {JsonSerializer.Serialize(new OpenAITranscriptionTextDelta { Delta = text }, Json)}\n\n";
            var done = Copy(body)!.AsObject();
            done["type"] = "transcript.text.done";
            return Reply(delta + $"data: {done.ToJsonString(Json)}\n\n", "text/event-stream");
        }
        var format = StringField(options, "response_format");
        return format switch { "text" or "srt" or "vtt" => Reply(text, "text/plain"), _ => Reply(body.GetRawText(), "application/json") };

        static HttpResponseMessage Reply(string value, string contentType) => new(HttpStatusCode.OK) { Content = new StringContent(value, Encoding.UTF8, contentType) };
    }

    public async IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var data = request.Audio;
        var media = request.InputAudioFormat?.Type;
        if (data.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = data.IndexOf(',');
            if (comma is < 12 or > 100 || !data.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                throw new ProviderRequestException("Invalid Radient audio data URL.");
            media ??= data[5..(comma - 7)];
            data = data[(comma + 1)..];
        }
        if (!Base64.IsValid(data, out var size) || size == 0 || size > AudioLimit)
            throw new ProviderRequestException("Invalid or oversized Radient audio.", size > AudioLimit ? 413 : 400);
        var mime = media?.Contains('/') == true ? media : media == "mp3" ? "audio/mpeg" : $"audio/{media ?? "wav"}";
        using var audio = new MemoryStream(Convert.FromBase64String(data), writable: false);
        var result = await TranscribeAsync(request.Model, audio, mime, "audio" + AudioExtension(mime), null, request.ProviderOptions, headers, ct);
        yield return new TranscriptionStreamStartPart { Warnings = [new { type = "other", message = "Radient delivers completed transcripts only." }] };
        yield return new TranscriptionResponseMetadataPart { Timestamp = result.Response!.Timestamp, ModelId = result.Response.ModelId,
            Body = result.Response.Body, Headers = result.Response.Headers };
        if (request.IncludeRawChunks == true) yield return new TranscriptionRawPart { RawValue = result.Response.Body };
        if (result.Text.Length > 0) yield return new TranscriptionDeltaPart { Delta = result.Text };
        yield return new TranscriptionFinalPart { Text = result.Text, EndSecond = result.DurationInSeconds };
        yield return new TranscriptionFinishPart { Text = result.Text, Language = result.Language, DurationInSeconds = result.DurationInSeconds,
            Segments = result.Segments, ProviderMetadata = result.ProviderMetadata };
    }

    private async Task<(JsonElement Body, Dictionary<string, string> Headers)> ReadTranscriptAsync(string model, Stream audio, string mediaType,
        string fileName, Dictionary<string, JsonElement> fields, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (audio.CanSeek && audio.Length - audio.Position is <= 0 or > AudioLimit)
            throw new ProviderRequestException("Invalid or oversized Radient audio.", 422);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(model), "model");
        var file = new StreamContent(audio);
        if (MediaTypeHeaderValue.TryParse(mediaType, out var mime)) file.Headers.ContentType = mime;
        var name = new string(fileName.Split('/', '\\')[^1].Where(c => !char.IsControl(c) && c != '"').Take(120).ToArray());
        form.Add(file, "file", string.IsNullOrWhiteSpace(name) ? "audio" + AudioExtension(mediaType) : name);
        fields.TryAdd("response_format", JsonSerializer.SerializeToElement("json"));
        foreach (var (field, value) in fields)
        {
            if (string.IsNullOrWhiteSpace(field) || field.Any(c => char.IsControl(c) || c == '"'))
                throw new ProviderRequestException("Invalid Radient transcription field name.");
            if (value.ValueKind != JsonValueKind.Undefined)
                form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), field);
        }

        using var client = CreateClient();
        var key = ApiKey();
        using var outbound = new HttpRequestMessage(HttpMethod.Post, "transcriptions") { Content = form };
        Bearer(key)(outbound.Headers);
        NativeHttp.ApplyHeaders(outbound, headers);
        using var response = await NativeHttp.SendAsync(client, outbound, ct);
        await response.Content.LoadIntoBufferAsync(4 * 1024 * 1024, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        JsonElement body;
        if (response.Content.Headers.ContentType?.MediaType?.EndsWith("json", StringComparison.OrdinalIgnoreCase) == true || text.TrimStart().StartsWith('{'))
        {
            using var json = JsonDocument.Parse(text);
            body = json.RootElement;
            if (String(body, "status")?.ToLowerInvariant() is "failed" or "error" || Property(body, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                throw new ProviderRequestException("Radient transcription failed.", 502);
            if (String(body, "text") is null) throw new JsonException("Radient returned no transcript.");
            body = NativeMediaOptions.SafeResult(body, key);
        }
        else body = NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(new { text }), key);
        return (body, HttpSpeechAudio.Headers(response, key, "x-request-id"));
    }

    private static string? StringField(Dictionary<string, JsonElement> body, string name)
        => body.GetValueOrDefault(name).ValueKind == JsonValueKind.String ? body[name].GetString() : null;

    private static double? Number(JsonElement body, string name)
        => Property(body, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetDouble(out var value) && double.IsFinite(value) ? value : null;

    private static string AudioExtension(string mime) => mime.ToLowerInvariant() switch
    { "audio/mpeg" => ".mp3", "audio/wav" or "audio/x-wav" => ".wav", "audio/mp4" => ".m4a", "audio/ogg" => ".ogg", "audio/flac" => ".flac", _ => ".audio" };
}
