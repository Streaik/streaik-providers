using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.AIHubMix;

internal sealed partial class AIHubMixProvider : ISpeechProvider, IStreamingSpeechEventsProvider
{
    private const string SpeechPath = "audio/speech";
    private static readonly HashSet<string> SpeechFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "voice", "response_format", "instructions", "speed", "stream_format", "stream" };

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (payload, format) = SpeechPayload(request);
        using var client = CreateClient();
        using var upstream = await SendAsync(client, HttpMethod.Post, SpeechPath, JsonContent.Create(payload, options: Json), "Bearer", ApiKey(), headers, ct);
        var audio = upstream.Content;
        if (audio.Headers.ContentType?.MediaType is null or "application/octet-stream") audio.Headers.ContentType = new(SpeechMime(format));
        var metadata = NativeMediaOptions.Metadata(Id, new { contentType = audio.Headers.ContentType?.MediaType,
            contentLength = audio.Headers.ContentLength, headers = NativeHttp.SafeResponseMetadataHeaders(upstream) });
        var result = new SpeechProviderResponse(audio, metadata);
        upstream.Content = null; // The gateway owns the audio stream.
        return result;
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamSpeechCoreAsync(request, includeRaw: false, headers, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 } || request.Text.Any(part => part is null || part.Type != "text" || part.Text is null))
            throw new ProviderRequestException("AIHubMix speech requires text parts.");
        var voice = request.Voice ?? request.Text.Select(part => part.Voice).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "alloy";
        if (request.Text.Any(part => part.Voice is { } partVoice && partVoice != voice))
            throw new ProviderRequestException("AIHubMix speech supports one voice per request.", 422);
        var options = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, SpeechFields);
        foreach (var part in request.Text)
            foreach (var (key, value) in NativeMediaOptions.ReadScoped(Id, part.ProviderOptions, SpeechFields))
                options[key] = value;
        return StreamSpeechCoreAsync(new AudioSpeechRequest
        {
            Model = request.Model, Input = string.Concat(request.Text.Select(part => part.Text)), Voice = voice,
            ResponseFormat = request.OutputFormat?.Type, Speed = request.Speed, Instructions = request.Instructions, AdditionalProperties = options
        }, request.IncludeRawChunks == true, headers, ct);
    }

    private async IAsyncEnumerable<StreamingSpeechPart> StreamSpeechCoreAsync(AudioSpeechRequest request, bool includeRaw,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var (payload, format) = SpeechPayload(request);
        var audioFormat = new AudioFormat { Type = SpeechMime(format) };
        if (ModelName(request.Model) is "tts-1" or "tts-1-hd")
        {
            using var binary = await SpeakAsync(request, headers, ct);
            var metadata = (binary as SpeechProviderResponse)?.ProviderMetadata;
            audioFormat.Type = binary.Content.Headers.ContentType?.MediaType ?? audioFormat.Type;
            yield return new SpeechStreamStartPart();
            yield return new SpeechResponseMetadataPart { ModelId = request.Model, Timestamp = DateTime.UtcNow };
            await using var audio = await binary.Content.ReadAsStreamAsync(ct);
            var chunk = new byte[24 * 1024];
            while (await audio.ReadAsync(chunk, ct) is > 0 and var count)
                yield return new SpeechAudioPart { Audio = Convert.ToBase64String(chunk, 0, count), AudioFormat = audioFormat };
            yield return new SpeechFinishPart { ProviderMetadata = metadata };
            yield break;
        }

        payload["stream_format"] = "sse";
        using var client = CreateClient();
        using var outbound = new HttpRequestMessage(HttpMethod.Post, SpeechPath) { Content = JsonContent.Create(payload, options: Json) };
        outbound.Headers.Authorization = new("Bearer", ApiKey());
        outbound.Headers.Accept.ParseAdd("text/event-stream");
        NativeHttp.ApplyHeaders(outbound, headers);
        using var upstream = await NativeHttp.SendAsync(client, outbound, ct);
        yield return new SpeechStreamStartPart();
        yield return new SpeechResponseMetadataPart { ModelId = request.Model, Timestamp = DateTime.UtcNow,
            Headers = NativeHttp.SafeResponseMetadataHeaders(upstream) };
        await foreach (var part in NativeHttp.ReadSseAsync<JsonElement>(upstream, Json,
            part => String(part, "type") is "speech.audio.done" or "error", ct))
        {
            if (includeRaw) yield return new SpeechRawPart { RawValue = part };
            switch (String(part, "type"))
            {
                case "speech.audio.delta" when String(part, "audio") is { } audio:
                    yield return new SpeechAudioPart { Audio = audio, AudioFormat = audioFormat };
                    break;
                case "speech.audio.done":
                    yield return new SpeechFinishPart { ProviderMetadata = NativeMediaOptions.Metadata(Id, part), Usage = SpeechUsage(part) };
                    yield break;
                case "error": throw new IOException("AIHubMix speech stream failed.");
            }
        }
        throw new IOException("AIHubMix speech stream ended without completion.");
    }

    private static StreamingSpeechUsage? SpeechUsage(JsonElement part)
    {
        if (Property(part, "usage") is not { ValueKind: JsonValueKind.Object } usage) return null;
        return new() { InputTokens = TokenCount("input_tokens"), OutputTokens = TokenCount("output_tokens"),
            Raw = usage.EnumerateObject().ToDictionary(field => field.Name, field => field.Value) };

        long? TokenCount(string name) => Property(usage, name) is { ValueKind: JsonValueKind.Number } value
            && value.TryGetInt64(out var count) && count >= 0 ? count : null;
    }

    private static (JsonObject Body, string Format) SpeechPayload(AudioSpeechRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("AIHubMix speech requires text input.");
        var format = string.IsNullOrWhiteSpace(request.ResponseFormat) ? "mp3" : request.ResponseFormat.Trim().ToLowerInvariant() switch
        {
            "audio/mpeg" or "audio/mp3" => "mp3", "audio/x-wav" => "wav",
            var value when value.StartsWith("audio/", StringComparison.Ordinal) => value[6..], var value => value
        };
        var payload = ToObject(NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechFields));
        payload["model"] = request.Model;
        payload["input"] = request.Input;
        payload["voice"] = string.IsNullOrWhiteSpace(request.Voice) ? "alloy" : request.Voice;
        payload["response_format"] = format;
        if (!string.IsNullOrWhiteSpace(request.Instructions)) payload["instructions"] = request.Instructions;
        if (request.Speed is { } speed) payload["speed"] = speed;
        return (payload, format);
    }

    private static string SpeechMime(string format) => format switch
    {
        "mp3" => "audio/mpeg", "opus" => "audio/opus", "aac" => "audio/aac", "flac" => "audio/flac",
        "wav" => "audio/wav", "pcm" => "audio/pcm", _ => "application/octet-stream"
    };
}
