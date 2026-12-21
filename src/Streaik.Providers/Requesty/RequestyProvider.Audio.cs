using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Requesty;

internal sealed partial class RequestyProvider : ISpeechProvider, IStreamingSpeechEventsProvider, ITranscriptionProvider, INativeAudioTranscriptionProvider
{
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase) { "model", "input", "stream", "stream_format" };

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (body, format) = SpeechPayload(request, false);
        var key = ApiKey();
        return SpeechWire.SendAsync(CreateClient(), Id, body, Bearer(key), headers, format, false, ct,
            responseHeaders: response => HttpSpeechAudio.Headers(response, key));
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeechEvents(request, false, headers, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 } || request.Text.Any(part => part is null || part.Type != "text" || part.Text is null))
            throw new ProviderRequestException("Requesty speech requires text parts.");
        var common = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, SpeechControls);
        Dictionary<string, JsonElement>? effective = null;
        foreach (var part in request.Text)
        {
            var options = new Dictionary<string, JsonElement>(common, StringComparer.Ordinal);
            foreach (var (name, value) in NativeMediaOptions.ReadScoped(Id, part.ProviderOptions, SpeechControls)) options[name] = value;
            if ((part.Voice ?? request.Voice) is { } voice) NativeMediaOptions.Set(options, "voice", voice);
            if (effective is not null && !JsonElement.DeepEquals(JsonSerializer.SerializeToElement(effective), JsonSerializer.SerializeToElement(options)))
                throw new ProviderRequestException("Requesty accepts one voice and option set per speech request.", 422);
            effective = options;
        }
        return SpeechEvents(new() { Model = request.Model, Input = string.Concat(request.Text.Select(part => part.Text)),
            ResponseFormat = request.OutputFormat?.Type, Speed = request.Speed, Instructions = request.Instructions,
            AdditionalProperties = new() { [Id] = JsonSerializer.SerializeToElement(effective) } }, request.IncludeRawChunks == true, headers, ct);
    }

    private async IAsyncEnumerable<StreamingSpeechPart> SpeechEvents(AudioSpeechRequest request, bool rawChunks,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var (body, format) = SpeechPayload(request, true);
        var key = ApiKey();
        using var upstream = await SpeechWire.SendAsync(CreateClient(), Id, body, Bearer(key), headers, format, true, ct,
            responseHeaders: response => HttpSpeechAudio.Headers(response, key));
        if (upstream.Content.Headers.ContentType?.MediaType != "text/event-stream") throw new IOException("Expected a Requesty speech event stream.");
        yield return new SpeechStreamStartPart();
        yield return new SpeechResponseMetadataPart { ModelId = request.Model, Timestamp = DateTime.UtcNow,
            Headers = (upstream as SpeechProviderResponse)?.ResponseHeaders };
        var receivedAudio = false;
        await foreach (var frame in NativeHttp.ReadSseAsync<JsonElement>(upstream, Json, part => String(part, "type") is "speech.audio.done" or "error", ct))
        {
            var safe = NativeMediaOptions.SafeResult(frame, key);
            if (rawChunks) yield return new SpeechRawPart { RawValue = safe };
            switch (String(frame, "type"))
            {
                case "speech.audio.delta":
                    var audio = String(frame, "audio");
                    if (audio is not { Length: > 0 } || !System.Buffers.Text.Base64.IsValid(audio)) throw new JsonException("Invalid Requesty speech audio delta.");
                    receivedAudio = true;
                    yield return new SpeechAudioPart { Audio = audio, AudioFormat = new() { Type = format }, ProviderMetadata = NativeMediaOptions.Metadata(Id, WithoutAudio(safe)) };
                    break;
                case "speech.audio.done":
                    if (!receivedAudio) throw new IOException("Requesty completed speech without audio.");
                    var usage = Property(safe, "usage");
                    yield return new SpeechFinishPart { ProviderMetadata = NativeMediaOptions.Metadata(Id, safe), Usage = usage.ValueKind == JsonValueKind.Object
                        ? new() { InputTokens = Count("input_tokens"), OutputTokens = Count("output_tokens"),
                            Raw = usage.EnumerateObject().ToDictionary(field => field.Name, field => field.Value) } : null };
                    yield break;
                    long? Count(string name) => Property(usage, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var count) ? count : null;
                case "error": throw new IOException("Requesty speech stream failed.");
            }
        }
        throw new IOException("Requesty speech stream ended without completion.");
    }

    private static JsonElement WithoutAudio(JsonElement frame)
        => JsonSerializer.SerializeToElement(frame.EnumerateObject().Where(field => field.Name != "audio").ToDictionary(field => field.Name, field => field.Value));

    private static (Dictionary<string, JsonElement> Body, string Format) SpeechPayload(AudioSpeechRequest request, bool stream)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Requesty speech requires text input.");
        var body = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechControls, legacyMetadata: true);
        var format = SpeechWire.Format(request.ResponseFormat ?? StringValue(body, "response_format"));
        NativeMediaOptions.Set(body, "model", request.Model);
        NativeMediaOptions.Set(body, "input", request.Input);
        NativeMediaOptions.Set(body, "voice", request.Voice ?? StringValue(body, "voice") ?? "alloy");
        NativeMediaOptions.Set(body, "response_format", format);
        if (request.Instructions is not null) NativeMediaOptions.Set(body, "instructions", request.Instructions);
        if (request.Speed is { } speed) NativeMediaOptions.Set(body, "speed", speed);
        if (stream) NativeMediaOptions.Set(body, "stream_format", "sse");
        return (body, format);
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await transcription.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);
        if (result.ProviderMetadata?.GetValueOrDefault(Id) is { } native)
        {
            if (result.Response is { } response && String(native, "model") is { } nativeModel) response.ModelId = nativeModel;
            if (result.DurationInSeconds is null && Property(Property(native, "usage"), "seconds") is { ValueKind: JsonValueKind.Number } seconds
                && seconds.TryGetDouble(out var duration)) result.DurationInSeconds = (float)duration;
        }
        return result;
    }

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.Equals(request["stream"], "true", StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("Requesty file transcription does not stream.", 422);
        return transcription.NativeAsync(model, request, headers, ct, bracketArrays: true);
    }
}
