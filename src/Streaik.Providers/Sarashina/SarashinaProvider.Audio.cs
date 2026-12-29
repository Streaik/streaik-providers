using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class SarashinaProvider : ISpeechProvider, IStreamingSpeechEventsProvider, ITranscriptionProvider, IRawAudioTranscriptionProvider
{
    private const string Fingerprint = "X-ASR-Model-Fingerprint";
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase) { "model", "input", "stream", "stream_format" };
    private readonly CompatibleTranscriptionEndpoints _transcription = new(clients, credentials, Id, "audio/transcriptions",
        includeResponseMetadata: true, acceptPlainText: true, preserveJsonMultipart: true, responseHeaders: TranscriptionHeaders,
        maxMultipartBytes: 2 * 1024 * 1024);

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcription.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request["stream"] == "true") throw new ProviderRequestException("Sarashina transcription is batch-only.", 422);
        if (request.Files.Count != 1) throw new ProviderRequestException("Sarashina transcription requires exactly one audio file.");
        return _transcription.NativeAsync(model, request, headers, ct);
    }

    internal static Dictionary<string, string> TranscriptionHeaders(HttpResponseMessage response)
    {
        var headers = NativeHttp.SafeResponseMetadataHeaders(response);
        if (response.Headers.TryGetValues(Fingerprint, out var values)) headers[Fingerprint] = string.Join(", ", values);
        return headers;
    }

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SendSpeechAsync(SpeechPayload(request, request.StreamFormat), "*/*", headers, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeechEventsAsync(request, false, headers, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 } || request.Text.Any(part => part is null || part.Type != "text" || part.Text is null))
            throw new ProviderRequestException("Sarashina speech requires text parts.");
        var options = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, SpeechControls);
        foreach (var part in request.Text)
            foreach (var (name, value) in NativeMediaOptions.ReadScoped(Id, part.ProviderOptions, SpeechControls)) options[name] = value;
        var voice = request.Voice ?? request.Text.Select(part => part.Voice).FirstOrDefault(value => value is not null);
        if (request.Text.Any(part => part.Voice is not null && part.Voice != voice))
            throw new ProviderRequestException("Sarashina speech supports one voice per request.", 422);
        return SpeechEventsAsync(new() { Model = request.Model, Input = string.Concat(request.Text.Select(part => part.Text)),
            Voice = voice, ResponseFormat = request.OutputFormat?.Type, Speed = request.Speed, AdditionalProperties = options },
            request.IncludeRawChunks == true, headers, ct);
    }

    private async IAsyncEnumerable<StreamingSpeechPart> SpeechEventsAsync(AudioSpeechRequest request, bool includeRaw,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var upstream = await SendSpeechAsync(SpeechPayload(request, "sse"), "text/event-stream", headers, ct);
        yield return new SpeechStreamStartPart();
        yield return new SpeechResponseMetadataPart { ModelId = request.Model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(upstream) };
        await foreach (var part in NativeHttp.ReadSseAsync<JsonElement>(upstream, Json,
            part => String(part, "type") is "speech.audio.done" or "speech.audio.error", ct))
        {
            var safe = NativeMediaOptions.SafeResult(part, ApiKey());
            if (includeRaw) yield return new SpeechRawPart { RawValue = safe };
            switch (String(part, "type"))
            {
                case "speech.audio.delta":
                    var audio = String(part, "audio") ?? throw new JsonException("Missing Sarashina audio chunk.");
                    if (!System.Buffers.Text.Base64.IsValid(audio)) throw new JsonException("Invalid Sarashina audio chunk.");
                    yield return new SpeechAudioPart { Audio = audio, AudioFormat = new()
                        { Type = String(part, "response_format") == "pcm" ? "audio/pcm" : "audio/wav", Rate = 24000 },
                        ProviderMetadata = NativeMediaOptions.Metadata(Id, safe) };
                    break;
                case "speech.audio.done":
                    var usage = Property(safe, "usage");
                    var measured = usage.ValueKind == JsonValueKind.Object ? usage.Deserialize<AudioSpeechUsage>(Json) : null;
                    yield return new SpeechFinishPart { ProviderMetadata = NativeMediaOptions.Metadata(Id, safe),
                        Usage = measured is null ? null : new() { InputTokens = measured.InputTokens, OutputTokens = measured.OutputTokens,
                            Raw = usage.Deserialize<Dictionary<string, JsonElement>>(Json) } };
                    yield break;
                case "speech.audio.error": throw new IOException("Sarashina speech stream failed.");
            }
        }
        throw new IOException("Sarashina speech stream ended without completion.");
    }

    private static Dictionary<string, JsonElement> SpeechPayload(AudioSpeechRequest request, string? stream)
    {
        var body = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechControls);
        NativeMediaOptions.Set(body, "model", request.Model);
        NativeMediaOptions.Set(body, "input", request.Input);
        if (request.Voice is { } voice) NativeMediaOptions.Set(body, "voice", voice);
        var option = body.GetValueOrDefault("response_format");
        if ((request.ResponseFormat ?? (option.ValueKind == JsonValueKind.String ? option.GetString() : null)) is { } format)
            NativeMediaOptions.Set(body, "response_format", format.ToLowerInvariant() switch
            {
                "audio/wav" or "audio/x-wav" => "wav", "audio/pcm" => "pcm", "audio/flac" => "flac",
                "audio/mpeg" or "audio/mp3" => "mp3", "audio/ogg" or "audio/opus" => "opus", _ => format
            });
        if (request.Speed is { } speed) NativeMediaOptions.Set(body, "speed", speed);
        if (stream is not null) NativeMediaOptions.Set(body, "stream_format", stream);
        return body;
    }

    private async Task<HttpResponseMessage> SendSpeechAsync(Dictionary<string, JsonElement> body, string accept,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        using var request = NativeHttp.Post("audio/speech", body, ChatAuth(), headers, Json, accept);
        return await NativeHttp.SendAsync(client, request, ct);
    }
}
