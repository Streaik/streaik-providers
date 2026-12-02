using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.Core.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class CortecsProvider
{
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "stream", "stream_format" };

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (body, mime) = SpeechPayload(request, false);
        using var upstream = await SendSpeechAsync(body, false, headers, ct);
        var audio = upstream.Content;
        if (audio.Headers.ContentType?.MediaType is null or "application/octet-stream") audio.Headers.ContentType = new(mime);
        var metadata = NativeMediaOptions.Metadata(Id, new { headers = NativeHttp.SafeResponseMetadataHeaders(upstream) });
        upstream.Content = null;
        return new SpeechProviderResponse(audio, metadata);
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeechEventsAsync(request, null, false, headers, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 } || request.Text.Any(part => part is null || part.Type != "text" || part.Text is null))
            throw new ProviderRequestException("Cortecs speech requires text parts.");
        var options = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, SpeechControls);
        foreach (var part in request.Text)
            foreach (var (name, value) in NativeMediaOptions.ReadScoped(Id, part.ProviderOptions, SpeechControls)) options[name] = value;
        if (request.Language is { } language) NativeMediaOptions.Set(options, "language", language);
        var voice = request.Voice ?? request.Text.Select(part => part.Voice).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        if (request.Text.Any(part => part.Voice is not null && part.Voice != voice))
            throw new ProviderRequestException("Cortecs speech supports one voice per request.", 422);
        return SpeechEventsAsync(new AudioSpeechRequest { Model = request.Model, Voice = voice!,
            Input = string.Concat(request.Text.Select(part => part.Text)), ResponseFormat = request.OutputFormat?.Type,
            Instructions = request.Instructions, Speed = request.Speed, AdditionalProperties = options },
            request.OutputFormat?.Rate, request.IncludeRawChunks == true, headers, ct);
    }

    private async IAsyncEnumerable<StreamingSpeechPart> SpeechEventsAsync(AudioSpeechRequest request, double? rate, bool includeRaw,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var (body, mime) = SpeechPayload(request, true);
        using var upstream = await SendSpeechAsync(body, true, headers, ct);
        var metadata = NativeHttp.SafeResponseMetadataHeaders(upstream);
        yield return new SpeechStreamStartPart();
        yield return new SpeechResponseMetadataPart { ModelId = request.Model, Timestamp = DateTime.UtcNow, Headers = metadata };
        var mediaType = upstream.Content.Headers.ContentType?.MediaType;
        var format = new AudioFormat { Type = mime, Rate = rate };
        if (mediaType != "text/event-stream")
        {
            if (mediaType is not (null or "application/octet-stream") && !mediaType.StartsWith("audio/", StringComparison.Ordinal))
                throw new IOException("Cortecs speech did not return audio or an event stream.");
            if (mediaType?.StartsWith("audio/", StringComparison.Ordinal) == true) format.Type = mediaType;
            await using var audio = await upstream.Content.ReadAsStreamAsync(ct);
            var buffer = new byte[24 * 1024];
            while (await audio.ReadAsync(buffer, ct) is > 0 and var count)
            {
                var chunk = Convert.ToBase64String(buffer, 0, count);
                if (includeRaw) yield return new SpeechRawPart { RawValue = chunk };
                yield return new SpeechAudioPart { Audio = chunk, AudioFormat = format };
            }
            yield return new SpeechFinishPart { ProviderMetadata = NativeMediaOptions.Metadata(Id, new { headers = metadata }) };
            yield break;
        }

        await foreach (var part in NativeHttp.ReadSseAsync<JsonElement>(upstream, Json,
            part => String(part, "type") is "speech.audio.done" or "error", ct))
        {
            var safe = NativeMediaOptions.SafeResult(part, ApiKey());
            if (includeRaw) yield return new SpeechRawPart { RawValue = safe };
            switch (String(part, "type"))
            {
                case "speech.audio.delta" when String(part, "audio") is { Length: > 0 } audio:
                    if (!System.Buffers.Text.Base64.IsValid(audio)) throw new JsonException("Invalid Cortecs speech audio delta.");
                    yield return new SpeechAudioPart { Audio = audio, AudioFormat = format };
                    break;
                case "speech.audio.done":
                    var usage = Property(safe, "usage");
                    yield return new SpeechFinishPart { ProviderMetadata = NativeMediaOptions.Metadata(Id, safe),
                        Usage = usage.ValueKind == JsonValueKind.Object ? usage.Deserialize<StreamingSpeechUsage>(Json) : null };
                    yield break;
                case "error": throw new IOException("Cortecs speech stream failed.");
            }
        }
        throw new IOException("Cortecs speech stream ended without completion.");
    }

    private static (Dictionary<string, JsonElement> Body, string Mime) SpeechPayload(AudioSpeechRequest request, bool stream)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Cortecs speech requires text input.");
        var body = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechControls);
        var voice = request.Voice?.Trim();
        if (string.IsNullOrWhiteSpace(voice)) voice = Option("voice");
        if (string.IsNullOrWhiteSpace(voice)) throw new ProviderRequestException("Cortecs speech requires a voice.");
        var format = (request.ResponseFormat ?? Option("response_format") ?? "mp3").Trim().ToLowerInvariant() switch
        {
            "audio/mpeg" or "audio/mp3" => "mp3", "audio/x-wav" => "wav",
            var value when value.StartsWith("audio/", StringComparison.Ordinal) => value[6..], var value => value
        };
        NativeMediaOptions.Set(body, "model", request.Model);
        NativeMediaOptions.Set(body, "input", request.Input);
        NativeMediaOptions.Set(body, "voice", voice);
        NativeMediaOptions.Set(body, "response_format", format);
        if (request.Instructions is { } instructions) NativeMediaOptions.Set(body, "instructions", instructions);
        if (request.Speed is { } speed) NativeMediaOptions.Set(body, "speed", speed);
        if (stream) NativeMediaOptions.Set(body, "stream_format", "sse");
        return (body, format switch { "mp3" => "audio/mpeg", "wav" or "aac" or "flac" or "opus" or "pcm" => $"audio/{format}",
            _ => "application/octet-stream" });

        string? Option(string name) => body.GetValueOrDefault(name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    }

    private async Task<HttpResponseMessage> SendSpeechAsync(Dictionary<string, JsonElement> body, bool stream,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "audio/speech") { Content = JsonContent.Create(body, options: Json) };
        Bearer(ApiKey())(request.Headers);
        if (stream) request.Headers.Accept.ParseAdd("text/event-stream");
        NativeHttp.ApplyHeaders(request, headers);
        return await NativeHttp.SendAsync(client, request, ct);
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await _transcription.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);
        if (result.Response?.Body is JsonElement raw)
        {
            if (Property(Property(raw, "usage"), "audio_duration_seconds") is { ValueKind: JsonValueKind.Number } duration)
                result.DurationInSeconds ??= duration.GetDouble();
            result.Segments = Array(Property(raw, "segments")).Select(segment => new TranscriptionSegment
            {
                Text = String(segment, "text") ?? "",
                StartSecond = Seconds(segment, "start", "startSecond", "start_time"),
                EndSecond = Seconds(segment, "end", "endSecond", "end_time")
            }).ToArray();
        }
        return result;

        static double Seconds(JsonElement segment, params string[] names) => names.Select(name => Property(segment, name))
            .FirstOrDefault(value => value.ValueKind == JsonValueKind.Number) is { ValueKind: JsonValueKind.Number } value ? value.GetDouble() : 0;
    }

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => _transcription.StreamAsync(request, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => _transcription.NativeAsync(model, request, headers, ct);
}
