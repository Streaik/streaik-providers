using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class FeatherlessProvider : ISpeechProvider, IStreamingSpeechEventsProvider
{
    private const int SpeechLimit = 32 * 1024 * 1024;
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "stream", "stream_format", "provider_options" };

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = SpeechPayload(request, NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechControls));
        var delivery = Read(payload, "delivery", "bulk");
        var encoding = Read(payload, "encoding", "binary");
        if (delivery is not ("json" or "bulk")) throw new ProviderRequestException("Use the streaming speech endpoint for Featherless SSE delivery.");
        var response = await OpenSpeechAsync(payload, headers, false, ct);
        if (delivery == "bulk" && encoding == "binary" && response.Content.Headers.ContentType?.MediaType != "application/json")
        {
            if (response.Content.Headers.ContentType?.MediaType is null or "application/octet-stream")
                response.Content.Headers.ContentType = new(Mime(Read(payload, "response_format", "mp3")));
            return response;
        }
        using (response)
        {
            var safeHeaders = NativeHttp.SafeResponseMetadataHeaders(response);
            var format = Read(payload, "response_format", "mp3");
            using var buffer = new MemoryStream();
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var chunk = new byte[16384];
            while (await stream.ReadAsync(chunk, ct) is > 0 and var size)
            {
                if (buffer.Length + size > SpeechLimit) throw new IOException("Featherless speech output exceeds the inline size limit.");
                buffer.Write(chunk, 0, size);
            }
            JsonElement? body = null;
            string encoded;
            if (delivery == "json" || response.Content.Headers.ContentType?.MediaType == "application/json")
            {
                using var doc = JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length));
                var root = doc.RootElement;
                encoded = String(root, "audio") ?? throw new JsonException("Featherless JSON speech is missing audio.");
                format = String(root, "format") ?? format;
                var metadata = root.EnumerateObject().Where(field => field.Name != "audio").ToDictionary(field => field.Name, field => field.Value);
                body = JsonSerializer.SerializeToElement(metadata, Json);
            }
            else encoded = System.Text.Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
            var content = new ByteArrayContent(Decode(encoded));
            content.Headers.ContentType = new(Mime(format));
            return new SpeechProviderResponse(content, body is { } native
                ? NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeResult(native, ApiKey()))
                : NativeMediaOptions.Metadata(Id, new { headers = safeHeaders }));
        }
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamAsync(request, NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechControls), null, false, headers, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 } || request.Text.Any(part => part is not { Type: "text", Text: not null }))
            throw new ProviderRequestException("Featherless streaming requires speech text parts.");
        var voices = request.Text.Select(part => part.Voice ?? request.Voice).Distinct(StringComparer.Ordinal).ToArray();
        if (voices.Length != 1 || request.Text.Any(part => NativeMediaOptions.ReadScoped(Id, part.ProviderOptions, SpeechControls).Count != 0))
            throw new ProviderRequestException("Featherless streaming requires a single voice and request-level provider options.", 422);
        var speech = new AudioSpeechRequest { Model = request.Model, Input = string.Concat(request.Text.Select(part => part.Text)),
            Voice = voices[0], ResponseFormat = request.OutputFormat?.Type, Instructions = request.Instructions, Speed = request.Speed };
        return StreamAsync(speech, NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, SpeechControls), request.Language,
            request.IncludeRawChunks == true, headers, ct);
    }

    private async IAsyncEnumerable<StreamingSpeechPart> StreamAsync(AudioSpeechRequest request, Dictionary<string, JsonElement> fields,
        string? language, bool raw, IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var payload = SpeechPayload(request, fields);
        NativeMediaOptions.Set(payload, "delivery", "stream");
        foreach (var field in payload.Keys.Where(key => key.Equals("encoding", StringComparison.OrdinalIgnoreCase)).ToArray()) payload.Remove(field);
        var format = Read(payload, "response_format", "mp3");
        using var response = await OpenSpeechAsync(payload, headers, true, ct);
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream") throw new IOException("Expected Featherless speech SSE.");
        yield return new SpeechStreamStartPart { Warnings = string.IsNullOrWhiteSpace(language) ? [] : [new { type = "unsupported", feature = "language" }] };
        yield return new SpeechResponseMetadataPart { Timestamp = DateTime.UtcNow, ModelId = request.Model, Headers = NativeHttp.SafeResponseMetadataHeaders(response) };
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var audio = false;
        await foreach (var item in SseParser.Create(stream).EnumerateAsync(ct))
        {
            if (string.IsNullOrWhiteSpace(item.Data)) continue;
            var body = JsonSerializer.Deserialize<JsonElement>(item.Data);
            if (raw) yield return new SpeechRawPart { RawValue = new { @event = item.EventType, data = body } };
            switch (item.EventType == "message" ? String(body, "type") : item.EventType)
            {
                case "speech.audio.delta":
                    var encoded = String(body, "audio") ?? throw new JsonException("Featherless speech delta is missing audio.");
                    if (encoded.Length == 0) continue;
                    if (Decode(encoded).Length == 0) continue;
                    audio = true;
                    yield return new SpeechAudioPart { Audio = encoded, AudioFormat = new() { Type = format } };
                    break;
                case "speech.audio.done":
                    if (!audio) throw new IOException("Featherless speech completed without audio.");
                    var usage = Property(body, "usage");
                    if (usage.ValueKind != JsonValueKind.Object) throw new JsonException("Featherless speech completion is missing usage.");
                    var input = Property(usage, "input_characters");
                    long? count = input.ValueKind == JsonValueKind.Undefined ? null
                        : input.ValueKind == JsonValueKind.Number && input.TryGetInt64(out var characters) && characters >= 0 ? characters
                        : throw new JsonException("Invalid Featherless speech input character count.");
                    yield return new SpeechFinishPart { Usage = new() { InputCharacters = count,
                        Raw = usage.EnumerateObject().ToDictionary(field => field.Name, field => field.Value) },
                        ProviderMetadata = NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeResult(body, ApiKey())) };
                    yield break;
                case "error": throw new IOException("Featherless reported a speech stream error.");
            }
        }
        throw new IOException("Featherless speech stream ended without a completion event.");
    }

    private async Task<HttpResponseMessage> OpenSpeechAsync(Dictionary<string, JsonElement> payload,
        IReadOnlyDictionary<string, string> headers, bool stream, CancellationToken ct)
    {
        using var client = CreateClient();
        using var outgoing = new HttpRequestMessage(HttpMethod.Post, "audio/speech") { Content = JsonContent.Create(payload, options: Json) };
        if (stream) outgoing.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        ChatAuth()(outgoing.Headers);
        NativeHttp.ApplyHeaders(outgoing, headers);
        return await NativeHttp.SendAsync(client, outgoing, ct);
    }

    private static Dictionary<string, JsonElement> SpeechPayload(AudioSpeechRequest request, Dictionary<string, JsonElement> fields)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Featherless speech requires text.");
        NativeMediaOptions.Set(fields, "model", request.Model);
        NativeMediaOptions.Set(fields, "input", request.Input);
        if (!string.IsNullOrWhiteSpace(request.Voice)) NativeMediaOptions.Set(fields, "voice", request.Voice);
        if (!string.IsNullOrWhiteSpace(request.ResponseFormat)) NativeMediaOptions.Set(fields, "response_format", request.ResponseFormat);
        if (!string.IsNullOrWhiteSpace(request.Instructions)) NativeMediaOptions.Set(fields, "instructions", request.Instructions);
        if (request.Speed is { } speed) NativeMediaOptions.Set(fields, "speed", speed);
        foreach (var (name, fallback) in new[] { ("response_format", "mp3"), ("delivery", "bulk"), ("encoding", "binary") })
            NativeMediaOptions.Set(fields, name, Read(fields, name, fallback));
        return fields;
    }

    private static string Read(Dictionary<string, JsonElement> fields, string name, string fallback)
        => fields.LastOrDefault(field => field.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value switch
        {
            { ValueKind: JsonValueKind.Undefined or JsonValueKind.Null } => fallback,
            { ValueKind: JsonValueKind.String } value => value.GetString()!.Trim().ToLowerInvariant(),
            _ => throw new ProviderRequestException($"Featherless '{name}' must be a string.")
        };

    private static byte[] Decode(string data)
    {
        try { return Convert.FromBase64String(data); }
        catch (FormatException exception) { throw new JsonException("Invalid Featherless base64 speech audio.", exception); }
    }

    private static string Mime(string format) => format.ToLowerInvariant() switch
    {
        "mp3" or "mpeg" => "audio/mpeg", "wav" => "audio/wav", "flac" => "audio/flac", "opus" => "audio/ogg",
        "aac" => "audio/aac", "pcm" or "pcm16" => "audio/pcm", _ => "application/octet-stream"
    };
}
