using System.Buffers.Text;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.Core.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class MiniMaxProvider : ITranscriptionProvider, IStreamingTranscriptionProvider, INativeAudioTranscriptionProvider
{
    private const int AsrLimit = 50 * 1024 * 1024;
    private static readonly HashSet<string> AsrFields = new(StringComparer.OrdinalIgnoreCase) { "model", "file", "audio", "stream" };

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = NativeMediaOptions.Read(Id, options, AsrFields);
        var format = StringField(fields, "response_format") ?? "json";
        if (format is not ("json" or "verbose_json"))
            throw new ProviderRequestException("Use the multipart transcription route to request MiniMax subtitles.", 422);
        using var client = CreateClient();
        using var upstream = await SendAsrAsync(client, model, audio, mediaType, fileName, language ?? StringField(fields, "language"),
            format, StringField(fields, "timestamp_level"), false, headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        var body = SafeResult(raw, ApiKey());
        return new()
        {
            Text = String(body, "text") ?? throw new JsonException("MiniMax returned no transcript."),
            DurationInSeconds = AsrDuration(body),
            Segments = Array(Property(body, "segments")).Select(part => new TranscriptionSegment
            {
                Text = String(part, "text") ?? "", StartSecond = AsrNumber(part, "start") ?? 0, EndSecond = AsrNumber(part, "end") ?? 0
            }).ToArray(),
            ProviderMetadata = AsrMetadata(body),
            Response = new() { ModelId = model, Timestamp = DateTime.UtcNow, Body = body, Headers = NativeHttp.SafeResponseMetadataHeaders(upstream) }
        };
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection form, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var file = form.Files.GetFile("file") ?? throw new ProviderRequestException("MiniMax transcription requires an audio file.");
        CheckAsrLength(file.Length);
        var options = AsrFormOptions(form);
        var format = StringField(options, "response_format") ?? "json";
        await using var audio = file.OpenReadStream();
        using var client = CreateClient();
        using var upstream = await SendAsrAsync(client, model, audio, file.ContentType, file.FileName, StringField(options, "language"),
            format == "text" ? "json" : format, StringField(options, "timestamp_level"), false, headers, ct);
        if (format is "srt" or "vtt")
        {
            var subtitle = await upstream.Content.ReadAsStringAsync(ct);
            return new() { Content = new StringContent(subtitle.Replace(ApiKey(), "[redacted]", StringComparison.Ordinal), Encoding.UTF8, format == "vtt" ? "text/vtt" : "text/plain") };
        }
        var safe = SafeResult(await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct), ApiKey());
        var content = format == "text" ? (HttpContent)new StringContent(String(safe, "text") ?? "", Encoding.UTF8, "text/plain") : JsonContent.Create(safe, options: Json);
        return new AsrResponse(content, AsrDuration(safe));
    }

    internal async IAsyncEnumerable<StreamingTranscriptionPart> StreamAsrFormAsync(string model, IFormCollection form,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var file = form.Files.GetFile("file") ?? throw new ProviderRequestException("MiniMax transcription requires an audio file.");
        CheckAsrLength(file.Length);
        var options = AsrFormOptions(form);
        await using var stream = file.OpenReadStream();
        await foreach (var part in StreamAsrAsync(model, stream, file.ContentType, file.FileName, options, false, headers, ct)) yield return part;
    }

    public async IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var type = request.InputAudioFormat?.Type ?? throw new ProviderRequestException("MiniMax transcription requires an audio format.");
        var data = request.Audio;
        if (data.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && data.IndexOf(',') is > 0 and var comma
            && data.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase)) data = data[(comma + 1)..];
        if (!Base64.IsValid(data, out var length)) throw new ProviderRequestException("Invalid MiniMax transcription audio.");
        CheckAsrLength(length);
        var ext = type.ToLowerInvariant().Split('/')[^1] switch { "mpeg" => "mp3", "x-wav" => "wav", "x-aiff" => "aiff", "mp4" => "m4a", var extension => extension };
        if (ext is not ("wav" or "aiff" or "flac" or "alac" or "m4a" or "mp3" or "aac" or "opus" or "ogg"))
            throw new ProviderRequestException("MiniMax transcription requires a supported audio container.");
        using var audio = new MemoryStream(Convert.FromBase64String(data), writable: false);
        var options = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, AsrFields);
        await foreach (var part in StreamAsrAsync(request.Model, audio, "audio/" + ext, "audio." + ext, options, request.IncludeRawChunks == true, headers, ct))
            yield return part;
    }

    private async IAsyncEnumerable<StreamingTranscriptionPart> StreamAsrAsync(string model, Stream audio, string mediaType, string fileName,
        Dictionary<string, JsonElement> options, bool rawChunks, IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        using var upstream = await SendAsrAsync(client, model, audio, mediaType, fileName, StringField(options, "language"),
            StringField(options, "response_format") ?? "json", StringField(options, "timestamp_level"), true, headers, ct);
        yield return new TranscriptionStreamStartPart();
        yield return new TranscriptionResponseMetadataPart { ModelId = model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(upstream) };
        var text = new StringBuilder();
        var key = ApiKey();
        var index = 0;
        await foreach (var frame in NativeHttp.ReadSseAsync<JsonElement>(upstream, Json, part => Property(part, "finish").ValueKind == JsonValueKind.True, ct))
        {
            if (Property(frame, "index") is not { ValueKind: JsonValueKind.Number } number || !number.TryGetInt32(out var actual) || actual != index++)
                throw new JsonException("MiniMax returned an out-of-order transcription event.");
            var safe = SafeResult(frame, key);
            if (rawChunks) yield return new TranscriptionRawPart { RawValue = safe };
            if (String(safe, "delta") is { Length: > 0 } delta)
            {
                text.Append(delta);
                yield return new TranscriptionDeltaPart { Delta = delta };
            }
            if (Property(frame, "finish").ValueKind != JsonValueKind.True) continue;
            var duration = AsrDuration(safe);
            yield return new TranscriptionFinishPart { Text = text.ToString(), DurationInSeconds = duration, ProviderMetadata = AsrMetadata(safe),
                Usage = TranscriptionJson.Usage(safe) ?? (duration is { } seconds ? JsonSerializer.SerializeToElement(new { audio_seconds = seconds }) : null) };
            yield break;
        }
        throw new JsonException("MiniMax transcription stream ended without a final event.");
    }

    private async Task<HttpResponseMessage> SendAsrAsync(HttpClient client, string model, Stream audio, string mediaType, string fileName, string? language,
        string format, string? timestamp, bool stream, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Unsupported MiniMax transcription model.");
        if (stream ? format != "json" : format is not ("json" or "verbose_json" or "srt" or "vtt"))
            throw new ProviderRequestException("MiniMax streaming requires JSON; batch transcription supports JSON, verbose JSON, SRT and VTT.");
        if (language is { Length: > 35 } || language?.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch != '-') == true)
            throw new ProviderRequestException("Invalid MiniMax transcription language tag.");
        if (audio.CanSeek) CheckAsrLength(audio.Length - audio.Position);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(AsrModel), "model");
        form.Add(new StringContent(format), "response_format");
        if (timestamp is not null) form.Add(new StringContent(timestamp), "timestamp_level");
        if (stream) form.Add(new StringContent("true"), "stream");
        var file = new StreamContent(audio);
        if (System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(mediaType, out var mime)) file.Headers.ContentType = mime;
        form.Add(file, "file", Path.GetFileName(fileName));
        var forwarded = new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(language)) forwarded["language"] = language;
        return await SendAsync(client, HttpMethod.Post, "v1/speech_to_text", form, "Bearer", ApiKey(), forwarded, ct);
    }

    private static Dictionary<string, JsonElement> AsrFormOptions(IFormCollection form)
    {
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (key, value) in form)
        {
            if (AsrFields.Contains(key) || key is "timestamp_granularities" or "timestamp_granularities[]") continue;
            try { fields[key] = key is Id or "providerOptions" ? JsonSerializer.Deserialize<JsonElement>(value.ToString(), Json)
                : JsonSerializer.SerializeToElement(value.ToString(), Json); }
            catch (JsonException) { throw new ProviderRequestException($"Invalid JSON in MiniMax multipart field '{key}'."); }
        }
        var options = NativeMediaOptions.Read(Id, fields, AsrFields);
        var granularities = form["timestamp_granularities"].Concat(form["timestamp_granularities[]"]);
        if (granularities.Contains("word", StringComparer.Ordinal)) options.TryAdd("timestamp_level", JsonSerializer.SerializeToElement("word"));
        return options;
    }

    private static string? StringField(Dictionary<string, JsonElement> fields, string name)
        => fields.GetValueOrDefault(name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static void CheckAsrLength(long size)
    {
        if (size <= 0) throw new ProviderRequestException("MiniMax transcription requires nonempty audio.");
        if (size > AsrLimit) throw new ProviderRequestException("MiniMax transcription audio exceeds 50 MiB.", 413);
    }

    private static double? AsrNumber(JsonElement value, string name) => Property(value, name) is { ValueKind: JsonValueKind.Number } number
        && number.TryGetDouble(out var amount) && double.IsFinite(amount) && amount >= 0 ? amount : null;
    private static double? AsrDuration(JsonElement value) => AsrNumber(value, "duration") is <= 500 and var seconds ? seconds : null;
    internal static decimal? AsrCost(double? duration) => duration is >= 0 and <= 500 ? (decimal)duration.Value * .38m / 3600 : null;

    private static Dictionary<string, JsonElement> AsrMetadata(JsonElement raw)
    {
        var metadata = Metadata(Id, raw);
        if (AsrCost(AsrDuration(raw)) is { } cost) metadata["gateway"] = JsonSerializer.SerializeToElement(new { cost }, Json);
        return metadata;
    }

    internal sealed class AsrResponse : HttpResponseMessage
    {
        internal AsrResponse(HttpContent content, double? duration) : base(System.Net.HttpStatusCode.OK)
        {
            Content = content;
            Duration = duration;
        }
        internal double? Duration { get; }
    }
}
