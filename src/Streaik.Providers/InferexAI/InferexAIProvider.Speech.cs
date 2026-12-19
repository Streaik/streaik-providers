using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.InferexAI;

internal sealed partial class InferexAIProvider : ISpeechProvider, IStreamingSpeechEventsProvider
{
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase) { "model", "input", "stream" };

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = SpeechPayload(request, streaming: false);
        var format = StringValue(payload, "response_format")!;
        var key = ApiKey();
        using var client = CreateClient();
        using var message = NativeHttp.Post("audio/speech", payload, Bearer(key), headers, Json, SpeechMime(format));
        using var upstream = await NativeHttp.SendAsync(client, message, ct);
        var mime = AudioMime(upstream, format);
        await using var input = await upstream.Content.ReadAsStreamAsync(ct);
        var encoded = await BoundedBase64Async(input, 32 * 1024 * 1024, ct);
        if (encoded.Length == 0) throw new IOException("InferexAI returned empty speech audio.");
        var bytes = Convert.FromBase64String(encoded);
        var output = new ByteArrayContent(bytes);
        output.Headers.ContentType = new(mime);
        var safeHeaders = NativeHttp.SafeResponseMetadataHeaders(upstream);
        return new SpeechProviderResponse(output, NativeMediaOptions.Metadata(Id, new { headers = safeHeaders, format, bytes = bytes.Length }))
            { RequestBody = payload, ResponseHeaders = safeHeaders };
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ReadSpeechAsync(request.Model, SpeechPayload(request, streaming: true), headers, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 } || request.Text.Any(part => part is null || part.Type != "text" || part.Text is null))
            throw new ProviderRequestException("InferexAI requires ordered text parts.");
        var input = string.Concat(request.Text.Select(part => part.Text));
        Dictionary<string, JsonElement>? payload = null;
        foreach (var part in request.Text)
        {
            var options = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, SpeechControls);
            foreach (var (name, value) in NativeMediaOptions.ReadScoped(Id, part.ProviderOptions, SpeechControls)) options[name] = value;
            if (request.OutputFormat?.Rate is { } rate)
            {
                if (!double.IsFinite(rate) || rate <= 0 || rate > int.MaxValue || rate != Math.Truncate(rate))
                    throw new ProviderRequestException("InferexAI requires an integer sample rate.");
                NativeMediaOptions.Set(options, "sample_rate", (int)rate);
            }
            var current = SpeechPayload(new()
            {
                Model = request.Model, Input = input, Voice = part.Voice ?? request.Voice,
                ResponseFormat = request.OutputFormat?.Type switch { "audio/L16" or "audio/pcm" => "pcm", "audio/basic" => "mulaw", var type => type },
                Speed = request.Speed, AdditionalProperties = options
            }, streaming: true);
            if (payload is not null && !JsonElement.DeepEquals(JsonSerializer.SerializeToElement(payload, Json), JsonSerializer.SerializeToElement(current, Json)))
                throw new ProviderRequestException("InferexAI requires one effective voice and configuration per speech request.", 422);
            payload = current;
        }
        var warnings = new List<object>();
        if (request.Instructions is not null) warnings.Add(new { type = "unsupported", feature = "instructions" });
        if (request.Language is not null) warnings.Add(new { type = "unsupported", feature = "language" });
        return ReadSpeechAsync(request.Model, payload!, headers, ct, request.IncludeRawChunks == true, warnings);
    }

    private static Dictionary<string, JsonElement> SpeechPayload(AudioSpeechRequest request, bool streaming)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("InferexAI requires speech input.");
        var payload = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechControls, legacyMetadata: true);
        NativeMediaOptions.Set(payload, "model", request.Model);
        NativeMediaOptions.Set(payload, "input", request.Input);
        if (request.Voice is { } voice) NativeMediaOptions.Set(payload, "voice", voice);
        if (string.IsNullOrWhiteSpace(StringValue(payload, "voice"))) throw new ProviderRequestException("InferexAI requires a voice.");
        if (request.Speed is { } speed) NativeMediaOptions.Set(payload, "speed", speed);
        var format = request.ResponseFormat ?? StringValue(payload, "response_format") ?? (streaming ? "pcm" : "mp3");
        _ = SpeechMime(format);
        NativeMediaOptions.Set(payload, "response_format", format);
        var streamFormat = request.StreamFormat is { } typed ? JsonSerializer.SerializeToElement(typed, Json) : payload.GetValueOrDefault("stream_format");
        foreach (var name in payload.Keys.Where(name => name.Equals("stream_format", StringComparison.OrdinalIgnoreCase)).ToArray()) payload.Remove(name);
        if (streamFormat.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) &&
            (!streaming || streamFormat.ValueKind != JsonValueKind.String || streamFormat.GetString() != "sse"))
            throw new ProviderRequestException("InferexAI accepts stream_format=sse on streaming speech only.", 422);
        if (streaming)
        {
            if (format is not ("pcm" or "mulaw")) throw new ProviderRequestException("InferexAI streaming speech supports pcm or mulaw only.", 422);
            if (streamFormat.ValueKind != JsonValueKind.Null) NativeMediaOptions.Set(payload, "stream_format", "sse");
        }
        return payload;
    }

    private async IAsyncEnumerable<StreamingSpeechPart> ReadSpeechAsync(string model, Dictionary<string, JsonElement> payload,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct, bool includeRaw = false, IEnumerable<object>? warnings = null)
    {
        var format = StringValue(payload, "response_format")!;
        var rate = format == "mulaw" ? 8000 : Number(JsonSerializer.SerializeToElement(payload, Json), "sample_rate");
        var key = ApiKey();
        using var client = CreateClient();
        using var message = NativeHttp.Post("audio/speech", payload, Bearer(key), headers, Json,
            payload.ContainsKey("stream_format") ? "text/event-stream" : SpeechMime(format));
        using var upstream = await NativeHttp.SendAsync(client, message, ct);
        var responseHeaders = NativeHttp.SafeResponseMetadataHeaders(upstream);
        yield return new SpeechStreamStartPart { Warnings = warnings ?? [] };
        yield return new SpeechResponseMetadataPart { ModelId = model, Timestamp = DateTime.UtcNow, Headers = responseHeaders };
        long bytes = 0;
        if (payload.ContainsKey("stream_format"))
        {
            if (upstream.Content.Headers.ContentType?.MediaType != "text/event-stream") throw new IOException("InferexAI returned no speech event stream.");
            await foreach (var (eventName, data) in NativeHttp.ReadNamedSseAsync(upstream, ct))
            {
                var raw = JsonSerializer.Deserialize<JsonElement>(data);
                CheckError(raw, key);
                var kind = String(raw, "type") ?? eventName;
                if (kind == "error") throw UpstreamError(raw, key);
                var safe = NativeMediaOptions.SafeResult(raw, key);
                if (includeRaw) yield return new SpeechRawPart { RawValue = safe };
                if (kind == "speech.audio.delta")
                {
                    var audio = String(raw, "audio") ?? throw new JsonException("InferexAI omitted speech audio.");
                    bytes += Convert.FromBase64String(audio).Length;
                    yield return AudioPart(audio, format, rate, safe);
                }
                else if (kind == "speech.audio.done")
                {
                    ValidateAudioLength(bytes, format);
                    var usage = Property(safe, "usage");
                    yield return new SpeechFinishPart { ProviderMetadata = NativeMediaOptions.Metadata(Id, safe), Usage = usage.ValueKind == JsonValueKind.Object
                        ? new() { InputTokens = ReadTokens(usage, "input_tokens"), OutputTokens = ReadTokens(usage, "output_tokens"),
                            Raw = usage.EnumerateObject().ToDictionary(p => p.Name, p => p.Value) } : null };
                    yield break;
                }
                else yield return new SpeechResponseMetadataPart { ModelId = model, Timestamp = DateTime.UtcNow, Body = safe };
            }
            throw new IOException("InferexAI speech ended before speech.audio.done.");
        }

        _ = AudioMime(upstream, format);
        await using var stream = await upstream.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[8192];
        while (await stream.ReadAsync(buffer, ct) is var length && length > 0)
        {
            bytes += length;
            var audio = Convert.ToBase64String(buffer, 0, length);
            if (includeRaw) yield return new SpeechRawPart { RawValue = new { audio } };
            yield return AudioPart(audio, format, rate);
        }
        ValidateAudioLength(bytes, format);
        yield return new SpeechFinishPart { ProviderMetadata = NativeMediaOptions.Metadata(Id, new { format, sample_rate = rate, bytes }) };
    }

    private static SpeechAudioPart AudioPart(string audio, string format, double? rate, JsonElement? raw = null)
        => new() { Audio = audio, AudioFormat = new() { Type = SpeechMime(format), Rate = rate },
            ProviderMetadata = raw is { } value ? NativeMediaOptions.Metadata(Id, value) : null };

    private static void ValidateAudioLength(long bytes, string format)
    {
        if (bytes == 0 || format == "pcm" && bytes % 2 != 0) throw new IOException("InferexAI returned empty or truncated speech audio.");
    }

    private static long? ReadTokens(JsonElement usage, string name)
        => Property(usage, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt64(out var tokens) ? tokens : null;

    private static string? StringValue(IReadOnlyDictionary<string, JsonElement> payload, string key)
        => payload.GetValueOrDefault(key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static string AudioMime(HttpResponseMessage response, string format)
    {
        var mime = SpeechMime(format);
        var received = response.Content.Headers.ContentType?.MediaType;
        if (received is not (null or "application/octet-stream") && !received.Equals(mime, StringComparison.OrdinalIgnoreCase))
            throw new IOException("InferexAI returned an unexpected speech content type.");
        return mime;
    }

    private static string SpeechMime(string format) => format switch
    {
        "mp3" => "audio/mpeg", "wav" => "audio/wav", "opus" => "audio/ogg", "flac" => "audio/flac", "aac" => "audio/aac",
        "pcm" => "audio/L16", "mulaw" => "audio/basic", _ => throw new ProviderRequestException("Unsupported InferexAI speech format.", 422)
    };
}
