using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.XVoice;

internal sealed partial class XVoiceProvider
{
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase) { "model", "input" };

    internal Task<HttpResponseMessage> SpeakNativeAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SendSpeechAsync(SpeechPayload(request, Read(Id, request.AdditionalProperties, SpeechControls), false), headers, ct);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = SpeechPayload(request, Read(Id, request.AdditionalProperties, SpeechControls), false);
        var response = await SendSpeechAsync(fields, headers, ct);
        if (Field(fields, "stream_format") != "sse") return response;
        using (response)
        using (var buffer = new MemoryStream())
        {
            Dictionary<string, JsonElement>? metadata = null;
            var mime = SpeechMime(Field(fields, "response_format")!);
            await foreach (var part in SpeechEvents(response, fields, false, ct))
            {
                if (part is SpeechAudioPart audio)
                {
                    var data = Convert.FromBase64String(audio.Audio);
                    if (buffer.Length + data.Length > 25 * 1024 * 1024) throw new ProviderRequestException("xVoice speech exceeds the inline size limit.", 413);
                    await buffer.WriteAsync(data, ct);
                    mime = audio.AudioFormat.Type;
                }
                else if (part is SpeechFinishPart finish) metadata = finish.ProviderMetadata;
                else if (part is SpeechErrorPart) throw new IOException("xVoice speech stream failed.");
            }
            var content = new ByteArrayContent(buffer.ToArray());
            content.Headers.ContentType = new(mime);
            return new SpeechProviderResponse(content, metadata);
        }
    }

    public async IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var fields = SpeechPayload(request, Read(Id, request.AdditionalProperties, SpeechControls), true);
        using var response = await SendSpeechAsync(fields, headers, ct);
        await foreach (var part in SpeechEvents(response, fields, false, ct)) yield return part;
    }

    public async IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 } || request.Text.Any(part => part is null || part.Type != "text" || part.Text is null))
            throw new ProviderRequestException("xVoice speech requires text parts.");
        if (request.OutputFormat?.Rate is { } rate && rate != 24000)
            throw new ProviderRequestException("xVoice speech uses 24000 Hz.", 422);
        var text = string.Concat(request.Text.Select(part => part.Text));
        Dictionary<string, JsonElement>? fields = null;
        foreach (var part in request.Text)
        {
            var options = ReadScoped(Id, request.ProviderOptions, SpeechControls);
            foreach (var (name, value) in ReadScoped(Id, part.ProviderOptions, SpeechControls)) options[name] = value;
            if (request.Language is { } language) Set(options, "language", language);
            var candidate = SpeechPayload(new() { Model = request.Model, Input = text, Voice = part.Voice ?? request.Voice,
                Instructions = request.Instructions, Speed = request.Speed, ResponseFormat = request.OutputFormat?.Type }, options, true);
            if (fields is not null && !JsonElement.DeepEquals(JsonSerializer.SerializeToElement(fields, Json), JsonSerializer.SerializeToElement(candidate, Json)))
                throw new ProviderRequestException("xVoice supports one effective voice and configuration per request.", 422);
            fields = candidate;
        }
        using var response = await SendSpeechAsync(fields!, headers, ct);
        await foreach (var part in SpeechEvents(response, fields!, request.IncludeRawChunks == true, ct)) yield return part;
    }

    private static Dictionary<string, JsonElement> SpeechPayload(AudioSpeechRequest request, Dictionary<string, JsonElement> fields, bool stream)
    {
        var (model, voice) = ParseModel(request.Model, allowVoice: true);
        if (string.IsNullOrWhiteSpace(request.Input) || request.Input.EnumerateRunes().Count() > 8000)
            throw new ProviderRequestException("xVoice speech input must contain between 1 and 8000 characters.");
        Set(fields, "model", model);
        Set(fields, "input", request.Input);
        if ((voice ?? request.Voice) is { } selectedVoice) Set(fields, "voice", selectedVoice);
        if (request.Instructions is { } instructionsOption) Set(fields, "instructions", instructionsOption);
        if (request.Speed is { } speedOption) Set(fields, "speed", speedOption);
        Set(fields, "response_format", SpeechWire.Format(request.ResponseFormat ?? Field(fields, "response_format") ?? "wav"));
        if (string.IsNullOrWhiteSpace(Field(fields, "voice"))) throw new ProviderRequestException("xVoice requires a voice.");
        if (Field(fields, "instructions") is { } instructions && instructions.EnumerateRunes().Count() > 1000)
            throw new ProviderRequestException("xVoice instructions are limited to 1000 characters.");
        if (request.StreamFormat is { } streamOption) Set(fields, "stream_format", streamOption);
        var streamFormat = Field(fields, "stream_format");
        if (streamFormat is not (null or "audio" or "sse")) throw new ProviderRequestException("xVoice stream_format must be audio or sse.");
        if (stream || streamFormat is not null) Set(fields, "stream", true);
        if (stream && streamFormat is null) Set(fields, "stream_format", "sse");
        if (fields.TryGetValue("speed", out var speed) && speed.ValueKind != JsonValueKind.Null
            && (speed.ValueKind != JsonValueKind.Number || !speed.TryGetDouble(out var value) || !double.IsFinite(value) || value <= 0
                || fields.GetValueOrDefault("stream").ValueKind == JsonValueKind.True && value != 1))
            throw new ProviderRequestException("xVoice speed must be positive and 1.0 while streaming.");
        return fields;
    }

    private Task<HttpResponseMessage> SendSpeechAsync(Dictionary<string, JsonElement> fields, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeechWire.SendAsync(clients.CreateClient(Id), Id, fields, NativeHttp.Bearer(RequiredKey(credentials, Id)), headers,
            Field(fields, "response_format")!, Field(fields, "stream_format") == "sse", ct);

    private async IAsyncEnumerable<StreamingSpeechPart> SpeechEvents(HttpResponseMessage response, Dictionary<string, JsonElement> fields, bool includeRaw,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var format = SpeechMime(Field(fields, "response_format")!);
        yield return new SpeechStreamStartPart { Warnings = Field(fields, "model") == "cadence-tts" && Field(fields, "instructions") is { Length: > 0 }
            ? [new { type = "unsupported", feature = "instructions", details = "Accepted but ignored by cadence-tts." }] : [] };
        yield return new SpeechResponseMetadataPart { ModelId = Id + "/" + Field(fields, "model"), Timestamp = DateTime.UtcNow,
            Headers = NativeHttp.SafeResponseMetadataHeaders(response) };
        var hasAudio = false;
        if (Field(fields, "stream_format") == "sse")
        {
            await foreach (var (raw, type) in Events(response, RequiredKey(credentials, Id), ct))
            {
                if (includeRaw) yield return new SpeechRawPart { RawValue = raw };
                switch (type)
                {
                    case "speech.audio.delta" when String(raw, "audio") is { Length: > 0 } audio:
                        hasAudio = true;
                        yield return new SpeechAudioPart { Audio = audio, AudioFormat = new() { Type = String(raw, "response_format") is { } nativeFormat
                            ? SpeechMime(SpeechWire.Format(nativeFormat)) : format, Rate = 24000 } };
                        break;
                    case "speech.audio.done" when hasAudio:
                        var usage = Property(raw, "usage");
                        yield return new SpeechFinishPart { ProviderMetadata = Metadata(Id, raw), Usage = usage.ValueKind == JsonValueKind.Object
                            ? new() { InputCharacters = Count(usage, "input_characters") ?? Count(usage, "characters"), InputTokens = Count(usage, "input_tokens"),
                                OutputTokens = Count(usage, "output_tokens"), Raw = usage.EnumerateObject().ToDictionary(p => p.Name, p => p.Value) } : null };
                        yield break;
                    case "error":
                        yield return new SpeechErrorPart { Error = raw };
                        yield break;
                }
            }
            throw new IOException("xVoice did not return a complete speech stream with audio.");
        }

        if (response.Content.Headers.ContentType?.MediaType is { } mime && mime != "application/octet-stream"
            && !mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)) throw new IOException("xVoice did not return binary audio.");
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        var chunk = new byte[16384];
        while (await input.ReadAsync(chunk, ct) is > 0 and var length)
        {
            hasAudio = true;
            var encoded = Convert.ToBase64String(chunk, 0, length);
            if (includeRaw) yield return new SpeechRawPart { RawValue = encoded };
            yield return new SpeechAudioPart { Audio = encoded, AudioFormat = new() { Type = format, Rate = 24000 } };
        }
        if (!hasAudio) throw new IOException("xVoice returned no audio.");
        yield return new SpeechFinishPart { ProviderMetadata = (response as SpeechProviderResponse)?.ProviderMetadata };
    }

    private static string SpeechMime(string format) => format == "mp3" ? "audio/mpeg" : "audio/" + format;
}
