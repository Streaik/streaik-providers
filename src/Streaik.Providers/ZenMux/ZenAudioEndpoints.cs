using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

// ZenMux adds native speech SSE; Zenlayer adapts completed audio to the streaming contracts.
internal abstract class ZenAudioEndpoints(IHttpClientFactory clients, IProviderCredentials credentials, string id, string prefix, bool nativeStreaming)
    : CompatibleChatEmbeddingProvider(clients, credentials, id, prefix), ISpeechProvider, IStreamingSpeechEventsProvider, IChatAudioRoutingProvider
{
    public bool IsSpeechModel(string model) => ZenModelType.For(model) == "speech";
    public bool IsTranscriptionModel(string model) => ZenModelType.For(model) == "transcription";

    public virtual Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var format = SpeechWire.Format(request.ResponseFormat);
        var (body, key) = SpeechPayload(request, format, false);
        return SpeechWire.SendAsync(CreateClient(), ProviderId, body, Bearer(key), headers, format, false, ct, CompatiblePath("audio/speech"));
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeechEvents(request, false, headers, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 } || request.Text.Any(part => part is null || part.Type != "text" || part.Text is null))
            throw new ProviderRequestException("Speech streaming requires text parts.");
        var voice = request.Voice ?? request.Text.Select(part => part.Voice).FirstOrDefault(value => value is not null);
        if (request.Text.Any(part => part.Voice is not null && part.Voice != voice))
            throw new ProviderRequestException("Speech streaming supports one voice per request.", 422);
        var options = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (request.ProviderOptions?.TryGetValue(ProviderId, out var selected) == true) options[ProviderId] = selected;
        foreach (var part in request.Text)
        {
            if (part.ProviderOptions?.TryGetValue(ProviderId, out var native) != true) continue;
            if (options.TryGetValue(ProviderId, out var current) && !JsonElement.DeepEquals(current, native))
                throw new ProviderRequestException("Speech streaming supports one provider configuration per request.", 422);
            options[ProviderId] = native;
        }
        if (request.Language is not null) Set(options, "language", request.Language);
        return SpeechEvents(new() { Model = request.Model, Input = string.Concat(request.Text.Select(p => p.Text)), Voice = voice,
            ResponseFormat = request.OutputFormat?.Type, Speed = request.Speed, Instructions = request.Instructions,
            AdditionalProperties = options }, request.IncludeRawChunks == true, headers, ct);
    }

    private async IAsyncEnumerable<StreamingSpeechPart> SpeechEvents(AudioSpeechRequest request, bool includeRaw,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var format = SpeechWire.Format(request.ResponseFormat ?? (nativeStreaming ? "pcm" : "mp3"));
        var (body, key) = SpeechPayload(request, format, nativeStreaming);
        using var response = await SpeechWire.SendAsync(CreateClient(), ProviderId, body, Bearer(key), headers, format, nativeStreaming, ct, CompatiblePath("audio/speech"));
        yield return new SpeechStreamStartPart();
        yield return new SpeechResponseMetadataPart { Timestamp = DateTime.UtcNow, ModelId = request.Model };
        if (!nativeStreaming)
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            yield return new SpeechAudioPart { Audio = await BoundedBase64Async(stream, 25 * 1024 * 1024, ct), AudioFormat = new() { Type = format } };
            yield return new SpeechFinishPart { ProviderMetadata = (response as SpeechProviderResponse)?.ProviderMetadata };
            yield break;
        }

        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream") throw new IOException("Expected an upstream speech event stream.");
        await foreach (var frame in NativeHttp.ReadSseAsync<JsonElement>(response, Json, part => String(part, "type") is "speech.audio.done" or "error", ct))
        {
            var safe = SafeResult(frame, key);
            if (includeRaw) yield return new SpeechRawPart { RawValue = safe };
            switch (String(safe, "type"))
            {
                case "speech.audio.delta":
                    yield return new SpeechAudioPart { Audio = String(safe, "audio") ?? throw new JsonException("Missing speech audio delta."),
                        AudioFormat = new() { Type = format, Rate = format == "pcm" ? 24000 : null }, ProviderMetadata = Metadata(ProviderId, safe) };
                    break;
                case "speech.audio.done":
                    var usage = Property(safe, "usage");
                    yield return new SpeechFinishPart { ProviderMetadata = Metadata(ProviderId, safe), Usage = usage.ValueKind == JsonValueKind.Object
                        ? new() { InputTokens = Count("input_tokens"), OutputTokens = Count("output_tokens"), Raw = new() { ["usage"] = usage } } : null };
                    yield break;
                    long? Count(string name) => Property(usage, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var count) ? count : null;
                case "error": throw new IOException("Provider speech stream failed.");
            }
        }
        throw new IOException("Provider speech stream ended without completion.");
    }

    protected (Dictionary<string, JsonElement> Body, string Key) SpeechPayload(AudioSpeechRequest request, string format, bool stream)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Speech requires text input.");
        if (nativeStreaming && format != "pcm") throw new ProviderRequestException("ZenMux speech supports PCM audio.", 422);
        if (request.Speed is { } speed && (!double.IsFinite(speed) || speed <= 0)) throw new ProviderRequestException("Speech speed must be positive.");
        var body = NativeOptionsPayload.Build(request, ProviderId, Json, nativeStreaming ? stream : null, mediaOptions: true, legacyMetadata: true);
        body.Remove("stream_format");
        Set(body, "response_format", format);
        return (body, ApiKey());
    }
}
