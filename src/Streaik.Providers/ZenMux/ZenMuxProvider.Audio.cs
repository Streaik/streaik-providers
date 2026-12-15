using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class ZenMuxProvider : ITranscriptionProvider, IStreamingTranscriptionProvider, INativeAudioTranscriptionProvider
{
    private const int AudioLimit = 25 * 1024 * 1024;
    private const string TranscriptionPath = "audio/transcriptions";
    private static readonly HashSet<string> TranscriptControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "file", "input_audio", "stream", "response_format" };

    public override async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (payload, key) = SpeechPayload(request, SpeechWire.Format(request.ResponseFormat ?? "pcm"), false);
        using var client = CreateClient();
        var (body, _) = await NativeHttp.PostJsonAsync(client, "audio/speech", payload, Bearer(key), headers, Json, ct);
        var encoded = String(body, "audio") ?? throw new JsonException("Missing ZenMux speech audio.");
        var bytes = DecodeAudio(encoded, upstream: true);
        if (!MediaTypeHeaderValue.TryParse(String(body, "mime_type") ?? "audio/pcm", out var mime)
            || mime.MediaType is not { } type || !(type.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) || type == "application/octet-stream"))
            throw new JsonException("Invalid ZenMux speech MIME type.");
        var content = new ByteArrayContent(bytes) { Headers = { ContentType = mime } };
        var metadata = ToObject(SafeResult(body, key));
        metadata.Remove("audio"); // The audio is already in the response body.
        return new SpeechProviderResponse(content, Metadata(Id, metadata));
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var format = AudioFormatName(mediaType, fileName);
        var fields = Read(Id, options, TranscriptControls);
        if (language is not null) Set(fields, "language", language);
        var body = TranscriptBody(model, await BoundedBase64Async(audio, AudioLimit, ct), format, fields, false);
        var key = ApiKey();
        using var response = await SendTranscriptAsync(body, key, headers, false, ct);
        var raw = SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
        return new() { Text = TranscriptText(raw), Language = String(raw, "language") ?? String(JsonSerializer.SerializeToElement(fields, Json), "language"),
            DurationInSeconds = Seconds(raw), Segments = [], ProviderMetadata = Metadata(Id, raw), Response = new()
            { Timestamp = DateTime.UtcNow, ModelId = String(raw, "model") ?? model, Headers = NativeHttp.SafeResponseMetadataHeaders(response), Body = raw } };
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var file = request.Files.GetFile("file") ?? throw new ProviderRequestException("An audio file is required.");
        if (request["response_format"].ToString() is not ("" or "json"))
            throw new ProviderRequestException("ZenMux transcription returns JSON.", 422);
        var stream = request["stream"].ToString().Equals("true", StringComparison.OrdinalIgnoreCase);
        var options = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (name, values) in request)
        {
            if (TranscriptControls.Contains(name)) continue;
            if (name == Id || name == "providerOptions")
            {
                try { options[name] = JsonSerializer.Deserialize<JsonElement>(values.ToString()); }
                catch (JsonException) { throw new ProviderRequestException($"{name} must be valid JSON."); }
            }
            else if (values.Count > 1) options[name] = JsonSerializer.SerializeToElement(values.ToArray(), Json);
            else if (name == "enable_itn" && bool.TryParse(values.ToString(), out var itn)) Set(options, name, itn);
            else Set(options, name, values.ToString());
        }
        await using var input = file.OpenReadStream();
        var body = TranscriptBody(model, await BoundedBase64Async(input, AudioLimit, ct), AudioFormatName(file.ContentType, file.FileName),
            Read(Id, options, TranscriptControls), stream);
        var key = ApiKey();
        if (stream) return await SendTranscriptAsync(body, key, headers, true, ct);
        using var response = await SendTranscriptAsync(body, key, headers, false, ct);
        var raw = SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
        _ = TranscriptText(raw);
        var result = ToObject(raw);
        var usage = Property(raw, "usage");
        if (result["usage"] is System.Text.Json.Nodes.JsonObject typedUsage && !typedUsage.ContainsKey("type"))
        {
            if (new[] { "input_tokens", "output_tokens", "total_tokens" }.All(name => Property(usage, name).ValueKind == JsonValueKind.Number))
                typedUsage["type"] = "tokens";
            else if (Seconds(raw) is { } seconds) { typedUsage["type"] = "duration"; typedUsage["seconds"] = seconds; }
            else { result.Remove("usage"); result["providerMetadata"] = JsonSerializer.SerializeToNode(Metadata(Id, raw), Json); }
        }
        return new(HttpStatusCode.OK) { Content = JsonContent.Create(result, options: Json) };
    }

    public async IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var media = request.InputAudioFormat?.Type ?? throw new ProviderRequestException("Input audio format is required.");
        var data = Convert.ToBase64String(DecodeAudio(request.Audio));
        var options = ReadScoped(Id, request.ProviderOptions, TranscriptControls);
        var payload = TranscriptBody(request.Model, data, AudioFormatName(media, null), options, true);
        var key = ApiKey();
        using var response = await SendTranscriptAsync(payload, key, headers, true, ct);
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream") throw new IOException("Expected a ZenMux transcript event stream.");
        yield return new TranscriptionStreamStartPart();
        yield return new TranscriptionResponseMetadataPart { Timestamp = DateTime.UtcNow, ModelId = request.Model,
            Headers = NativeHttp.SafeResponseMetadataHeaders(response) };
        var text = new StringBuilder();
        await foreach (var raw in NativeHttp.ReadSseAsync<JsonElement>(response, Json,
            value => String(value, "type") is "error" or "transcript.text.done", ct))
        {
            var safe = SafeResult(raw, key);
            if (request.IncludeRawChunks == true) yield return new TranscriptionRawPart { RawValue = safe };
            switch (String(safe, "type"))
            {
                case "transcript.text.delta" when String(safe, "delta") is { Length: > 0 } delta:
                    text.Append(delta);
                    yield return new TranscriptionDeltaPart { Delta = delta, ProviderMetadata = Metadata(Id, safe) };
                    break;
                case "transcript.text.done":
                    var usage = Property(safe, "usage");
                    yield return new TranscriptionFinishPart { Text = String(safe, "text") ?? text.ToString(), Segments = [], DurationInSeconds = Seconds(safe),
                        ProviderMetadata = Metadata(Id, safe), Usage = usage.ValueKind == JsonValueKind.Object
                            ? usage.EnumerateObject().ToDictionary(pair => pair.Name, pair => pair.Value) : null };
                    yield break;
                case "error": throw new IOException("ZenMux transcription failed.");
            }
        }
        throw new IOException("ZenMux transcription ended without a completion event.");
    }

    private async Task<HttpResponseMessage> SendTranscriptAsync(Dictionary<string, JsonElement> payload, string key,
        IReadOnlyDictionary<string, string> headers, bool stream, CancellationToken ct)
    {
        using var client = CreateClient();
        using var request = NativeHttp.Post(TranscriptionPath, payload, Bearer(key), headers, Json,
            stream ? "text/event-stream" : "application/json");
        return await NativeHttp.SendAsync(client, request, ct);
    }

    private static Dictionary<string, JsonElement> TranscriptBody(string model, string data, string format, Dictionary<string, JsonElement> fields, bool stream)
    {
        if (data.Length == 0) throw new ProviderRequestException("Audio input cannot be empty.");
        Set(fields, "model", model);
        Set(fields, "input_audio", new { data, format });
        if (stream) Set(fields, "stream", true);
        return fields;
    }

    private static double? Seconds(JsonElement body) => Property(Property(body, "usage"), "seconds") is { ValueKind: JsonValueKind.Number } value
        && value.TryGetDouble(out var seconds) && double.IsFinite(seconds) && seconds >= 0 ? seconds : null;
    private static string TranscriptText(JsonElement body) => String(body, "text") ?? throw new JsonException("ZenMux returned no transcript.");

    private static byte[] DecodeAudio(string? data, bool upstream = false)
    {
        if (!upstream && data?.StartsWith("data:", StringComparison.OrdinalIgnoreCase) == true)
        {
            var comma = data.IndexOf(',');
            data = comma > 0 && data.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase) ? data[(comma + 1)..] : null;
        }
        if (data is { Length: > 0 and <= ((AudioLimit + 2) / 3) * 4 })
        {
            try { if (Convert.FromBase64String(data) is { Length: > 0 and <= AudioLimit } audio) return audio; }
            catch (FormatException) { }
        }
        if (upstream) throw new JsonException("Invalid ZenMux speech audio.");
        throw new ProviderRequestException("Audio must be nonempty base64 within the inline size limit.");
    }

    private static string AudioFormatName(string mediaType, string? fileName)
    {
        var format = mediaType.Split(';', 2)[0].Trim().ToLowerInvariant();
        format = format.StartsWith("audio/", StringComparison.Ordinal) ? format[6..] : format;
        if (format == "application/octet-stream" || format.Length == 0) format = Path.GetExtension(fileName)?.TrimStart('.').ToLowerInvariant() ?? "";
        return format switch
        {
            "mpeg" => "mp3", "wave" or "x-wav" => "wav", "x-flac" => "flac", "mp4" => "m4a",
            "wav" or "mp3" or "flac" or "m4a" or "ogg" or "webm" or "aac" => format,
            _ => throw new ProviderRequestException("Unsupported ZenMux audio format.", 415)
        };
    }
}
