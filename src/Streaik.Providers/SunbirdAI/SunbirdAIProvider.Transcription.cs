using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.Core.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class SunbirdAIProvider
{
    private static readonly HashSet<string> TranscriptionFields = new(StringComparer.OrdinalIgnoreCase) { "file", "audio", "model", "stream" };

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = NativeMediaOptions.Read(Id, options, TranscriptionFields);
        if (!string.IsNullOrWhiteSpace(language)) NativeMediaOptions.Set(fields, "language", language);
        using var form = new MultipartFormDataContent();
        if (string.IsNullOrWhiteSpace(mediaType)) mediaType = Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".mp3" => "audio/mpeg", ".m4a" or ".mp4" => "audio/mp4", ".wav" => "audio/wav", ".flac" => "audio/flac",
            ".ogg" => "audio/ogg", ".webm" => "audio/webm", _ => "application/octet-stream"
        };
        AddFile(form, "audio", audio, mediaType, fileName);
        foreach (var (name, value) in fields)
            if (value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);

        using var client = CreateClient();
        var key = ApiKey();
        using var upstream = await SendAsync(client, HttpMethod.Post, "audio/transcriptions", form, "Bearer", key, headers, ct);
        var raw = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct), key);
        var text = String(raw, "audio_transcription") ?? String(raw, "text") ?? throw new JsonException("SunbirdAI did not return a transcript.");
        var duration = Number(raw, "duration_seconds") ?? Number(raw, "original_duration_minutes") * 60;
        return new() { Text = text, Language = String(raw, "language") ?? (fields.TryGetValue("language", out var selected) &&
            selected.ValueKind == JsonValueKind.String ? selected.GetString() : null), DurationInSeconds = duration,
            Segments = [], ProviderMetadata = NativeMediaOptions.Metadata(Id, raw),
            Response = new() { ModelId = model, Timestamp = DateTime.UtcNow, Body = raw, Headers = NativeHttp.SafeResponseMetadataHeaders(upstream) } };

        static double? Number(JsonElement body, string name) => Property(body, name) switch
        {
            { ValueKind: JsonValueKind.Number } value when value.TryGetDouble(out var number) && double.IsFinite(number) => number,
            { ValueKind: JsonValueKind.String } value when double.TryParse(value.GetString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) => number,
            _ => null
        };
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var file = request.Files.GetFile("file") ?? throw new ProviderRequestException("SunbirdAI requires an audio file.");
        if (file.Length > AudioLimit) throw new ProviderRequestException("SunbirdAI audio is too large.", 413);
        var options = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (name, values) in request)
        {
            if (TranscriptionFields.Contains(name)) continue;
            if (name.Equals(Id, StringComparison.OrdinalIgnoreCase) || name == "providerOptions")
            {
                try { options[name] = JsonSerializer.Deserialize<JsonElement>(values.ToString()); }
                catch (JsonException) { throw new ProviderRequestException($"'{name}' must be valid JSON."); }
            }
            else if (name is "known_speaker_names[]" or "known_speaker_references[]" or "timestamp_granularities[]" or "include[]")
                options[name[..^2]] = JsonSerializer.SerializeToElement(values.ToArray());
            else
                options[name] = values.Count > 1 ? JsonSerializer.SerializeToElement(values.ToArray()) : JsonSerializer.SerializeToElement(values.ToString());
        }

        var format = request["response_format"].ToString().Trim().ToLowerInvariant();
        if (format is not ("" or "json" or "text" or "verbose_json"))
            throw new ProviderRequestException("Unsupported SunbirdAI transcription response format.");
        var stream = string.Equals(request["stream"], "true", StringComparison.OrdinalIgnoreCase);
        await using var audio = file.OpenReadStream();
        var result = await TranscribeAsync(model, audio, file.ContentType, file.FileName, request["language"], options, headers, ct);
        HttpContent content;
        if (stream)
        {
            var delta = result.Text.Length > 0 ? Frame(new OpenAITranscriptionTextDelta { Delta = result.Text }) : "";
            content = new StringContent(delta + Frame(new OpenAITranscriptionTextDone { Text = result.Text }), Encoding.UTF8, "text/event-stream");
        }
        else if (format == "text") content = new StringContent(result.Text, Encoding.UTF8, "text/plain");
        else if (format == "verbose_json")
            content = JsonContent(new { task = "transcribe", result.Text, duration = result.DurationInSeconds ?? 0,
                language = result.Language ?? "", segments = System.Array.Empty<object>(), words = System.Array.Empty<object>() });
        else content = JsonContent(new { result.Text });
        return new(HttpStatusCode.OK) { Content = content };

        static string Frame<T>(T part) => $"data: {JsonSerializer.Serialize(part, Json)}\n\n";
        static HttpContent JsonContent<T>(T body) => System.Net.Http.Json.JsonContent.Create(body, options: Json);
    }

    public async IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var mime = request.InputAudioFormat.Type.ToLowerInvariant() switch
        {
            "wav" => "audio/wav", "mp3" => "audio/mpeg", "m4a" or "mp4" => "audio/mp4",
            "ogg" => "audio/ogg", "flac" => "audio/flac", "webm" => "audio/webm",
            var value when value.StartsWith("audio/", StringComparison.Ordinal) => value,
            _ => throw new ProviderRequestException("Unsupported SunbirdAI audio format.", 415)
        };
        var encoded = request.Audio;
        if (encoded.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = encoded.IndexOf(',');
            if (comma is < 12 or > 96 || !encoded[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                throw new ProviderRequestException("Invalid SunbirdAI audio data URL.");
            encoded = encoded[(comma + 1)..];
        }
        if (encoded.Length > (AudioLimit + 2) / 3 * 4) throw new ProviderRequestException("SunbirdAI audio is too large.", 413);
        byte[] bytes;
        try { bytes = Convert.FromBase64String(encoded); }
        catch (FormatException) { throw new ProviderRequestException("Invalid SunbirdAI base64 audio."); }
        if (bytes.Length == 0) throw new ProviderRequestException("SunbirdAI requires nonempty audio.");
        if (bytes.Length > AudioLimit) throw new ProviderRequestException("SunbirdAI audio is too large.", 413);
        using var audio = new MemoryStream(bytes, writable: false);
        var options = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, TranscriptionFields);
        var result = await TranscribeAsync(request.Model, audio, mime, "audio." + (mime == "audio/mpeg" ? "mp3" : mime[6..]), null, options, headers, ct);
        yield return new TranscriptionStreamStartPart();
        yield return new TranscriptionResponseMetadataPart { ModelId = request.Model, Timestamp = result.Response?.Timestamp, Headers = result.Response?.Headers };
        if (request.IncludeRawChunks == true) yield return new TranscriptionRawPart { RawValue = result.ProviderMetadata![Id] };
        if (result.Text.Length > 0) yield return new TranscriptionDeltaPart { Delta = result.Text };
        yield return new TranscriptionFinishPart { Text = result.Text, Language = result.Language, DurationInSeconds = result.DurationInSeconds,
            ProviderMetadata = result.ProviderMetadata };
    }
}
