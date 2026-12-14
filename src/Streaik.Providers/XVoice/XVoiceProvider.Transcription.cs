using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.XVoice;

internal sealed partial class XVoiceProvider
{
    private const int AudioLimit = 25 * 1024 * 1024;
    private static readonly HashSet<string> FileControls = new(StringComparer.OrdinalIgnoreCase) { "model", "file", "stream" };

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var file = request.Files.GetFile("file") ?? throw new ProviderRequestException("An xVoice audio file is required.");
        if (file.Length > AudioLimit) throw new ProviderRequestException("xVoice transcription files must not exceed 25 MB.", 413);
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (name, values) in request)
        {
            if (FileControls.Contains(name)) continue;
            if (name is Id or "providerOptions")
            {
                try { fields[name] = JsonSerializer.Deserialize<JsonElement>(values.ToString()); }
                catch (JsonException) { throw new ProviderRequestException($"'{name}' must be valid JSON."); }
            }
            else fields[name] = values.Count > 1 ? JsonSerializer.SerializeToElement(values.ToArray()) : JsonSerializer.SerializeToElement(values.ToString());
        }
        await using var audio = file.OpenReadStream();
        return await SendTranscriptionAsync(model, audio, file.ContentType, file.FileName, Read(Id, fields, FileControls),
            request["stream"] == "true", headers, ct);
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = Read(Id, options, FileControls);
        if (language is not null) Set(fields, "language", language);
        using var response = await SendTranscriptionAsync(model, audio, mediaType, fileName, fields, false, headers, ct);
        var key = RequiredKey(credentials, Id);
        var raw = Field(fields, "response_format") == "text" || response.Content.Headers.ContentType?.MediaType == "text/plain"
            ? JsonSerializer.SerializeToElement(new { text = await response.Content.ReadAsStringAsync(ct) }, Json)
            : await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var body = SafeResult(raw, key);
        return new() { Text = String(body, "text") ?? throw new JsonException("xVoice returned no transcription text."),
            Language = String(body, "language"), DurationInSeconds = Duration(body), ProviderMetadata = Metadata(Id, body),
            Response = new() { Timestamp = DateTime.UtcNow, ModelId = Id + "/" + model, Headers = NativeHttp.SafeResponseMetadataHeaders(response) } };
    }

    public async IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var field = request.InputAudioFormat?.Type ?? throw new ProviderRequestException("xVoice requires inputAudioFormat.type.");
        var (mime, extension) = AudioType(field);
        var encoded = request.Audio ?? "";
        if (encoded.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = encoded.IndexOf(',');
            if (comma < 0 || !encoded.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                throw new ProviderRequestException("Invalid xVoice audio data URL.");
            encoded = encoded[(comma + 1)..];
        }
        if (encoded.Length > (AudioLimit + 2) / 3 * 4) throw new ProviderRequestException("xVoice transcription files must not exceed 25 MB.", 413);
        byte[] bytes;
        try { bytes = Convert.FromBase64String(encoded); }
        catch (FormatException) { throw new ProviderRequestException("Invalid base64 audio."); }
        using var audio = new MemoryStream(bytes, writable: false);
        using var response = await SendTranscriptionAsync(request.Model, audio, mime, "audio" + extension,
            ReadScoped(Id, request.ProviderOptions, FileControls), true, headers, ct);
        yield return new TranscriptionStreamStartPart();
        yield return new TranscriptionResponseMetadataPart { ModelId = Id + "/" + request.Model, Timestamp = DateTime.UtcNow,
            Headers = NativeHttp.SafeResponseMetadataHeaders(response) };
        await foreach (var (raw, type) in Events(response, RequiredKey(credentials, Id), ct))
        {
            if (request.IncludeRawChunks == true) yield return new TranscriptionRawPart { RawValue = raw };
            switch (type)
            {
                case "transcript.text.delta":
                    yield return new TranscriptionDeltaPart { Delta = String(raw, "delta") ?? throw new JsonException("Missing xVoice transcription delta.") };
                    break;
                case "transcript.text.done":
                    var text = String(raw, "text") ?? throw new JsonException("Missing xVoice final transcription text.");
                    yield return new TranscriptionFinalPart { Text = text };
                    yield return new TranscriptionFinishPart { Text = text, Language = String(raw, "language"), DurationInSeconds = Duration(raw),
                        Usage = Property(raw, "usage") is { ValueKind: JsonValueKind.Object } usage ? usage.EnumerateObject().ToDictionary(p => p.Name, p => p.Value) : null,
                        ProviderMetadata = Metadata(Id, raw) };
                    yield break;
                case "error":
                    yield return new TranscriptionErrorPart { Error = raw };
                    yield break;
            }
        }
        throw new IOException("xVoice did not return a terminal transcription event.");
    }

    private async Task<HttpResponseMessage> SendTranscriptionAsync(string model, Stream audio, string mediaType, string name, Dictionary<string, JsonElement> fields,
        bool stream, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        (model, _) = ParseModel(model, allowVoice: false);
        if (Field(fields, "response_format") is not (null or "json" or "text"))
            throw new ProviderRequestException("xVoice transcription supports json and text response formats.", 422);
        if (Field(fields, "prompt") is { } prompt && prompt.Length > 1000)
            throw new ProviderRequestException("xVoice transcription prompts are limited to 1000 characters.");
        if (audio.CanSeek && audio.Length - audio.Position is <= 0 or > AudioLimit)
            throw new ProviderRequestException("xVoice transcription requires a nonempty audio file of at most 25 MB.");
        var (mime, extension) = AudioType(mediaType, name);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(model), "model");
        if (stream) form.Add(new StringContent("true"), "stream");
        foreach (var (field, value) in fields)
            if (value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), field);
        AddFile(form, "file", audio, mime, "audio" + extension);
        using var client = clients.CreateClient(Id);
        return await SendAsync(client, HttpMethod.Post, "audio/transcriptions", form, "Bearer", RequiredKey(credentials, Id), headers, ct);
    }

    private static (string Mime, string Extension) AudioType(string? type, string? name = null)
        => ((type?.Split(';', 2)[0].Trim().ToLowerInvariant()) is null or "" or "application/octet-stream"
            ? Path.GetExtension(name)?.TrimStart('.').ToLowerInvariant() : type.Split(';', 2)[0].Trim().ToLowerInvariant()) switch
        {
            "flac" or "audio/flac" or "audio/x-flac" => ("audio/flac", ".flac"),
            "m4a" or "audio/mp4" or "audio/x-m4a" => ("audio/mp4", ".m4a"),
            "mp3" or "audio/mpeg" or "audio/mp3" => ("audio/mpeg", ".mp3"),
            "mp4" or "video/mp4" => ("video/mp4", ".mp4"),
            "ogg" or "audio/ogg" => ("audio/ogg", ".ogg"),
            "wav" or "audio/wav" or "audio/x-wav" or "audio/wave" => ("audio/wav", ".wav"),
            "webm" or "audio/webm" or "video/webm" => ("audio/webm", ".webm"),
            _ => throw new ProviderRequestException("xVoice transcription requires a FLAC, M4A, MP3, MP4, OGG, WAV, or WebM file.", 422)
        };

    private static double? Duration(JsonElement value)
        => Number(Property(value, "usage"), "seconds") ?? Number(value, "duration") ?? Number(value, "duration_seconds");

    private static double? Number(JsonElement value, string name)
        => Property(value, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetDouble(out var result) ? result : null;
}
