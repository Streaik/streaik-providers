using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class XiaomiMIMOProvider
{
    private static (Dictionary<string, JsonElement> Body, string Format) SpeechBody(AudioSpeechRequest request, bool stream)
    {
        var model = request.Model;
        if (model is not (Tts or VoiceDesign or VoiceClone)) throw new ProviderRequestException("Select a MiMo speech model.");
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("MiMo requires speech input.");

        var options = Options(request.AdditionalProperties);
        var audio = TakeObject(options, "audio");
        var legacyFormat = TakeString(options, "response_format", "responseFormat");
        var format = SpeechWire.Format(TakeString(audio, "format") ?? request.ResponseFormat ?? legacyFormat ?? (stream ? "pcm" : "wav"));
        if (format == "raw") format = "pcm";
        if (stream ? format is not ("pcm" or "pcm16") : format is not ("wav" or "mp3" or "pcm" or "pcm16"))
            throw new ProviderRequestException(stream ? "MiMo streaming speech requires PCM output." : "MiMo speech supports WAV, MP3, and PCM output.");
        NativeMediaOptions.Set(audio, "format", format);

        var legacyVoice = TakeString(options, "voice", "voice_sample", "voiceSample");
        var voice = TakeString(audio, "voice") ?? request.Voice?.Trim() ?? legacyVoice;
        if (string.IsNullOrWhiteSpace(voice)) voice = null;
        if (model == VoiceDesign && voice is not null) throw new ProviderRequestException("MiMo voice design does not accept audio.voice.");
        if (model == VoiceClone)
        {
            if (voice is null) throw new ProviderRequestException("MiMo voice cloning requires a Base64 MP3 or WAV sample in audio.voice.");
            if (voice.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var comma = voice.IndexOf(',');
                if (comma <= 12 || !voice[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                    throw new ProviderRequestException("MiMo requires a Base64 MP3 or WAV voice sample.");
                _ = InlineAudio(voice, AsrFormat(voice[5..(comma - 7)]));
            }
            else _ = Base64(voice);
        }
        if (model != VoiceDesign) NativeMediaOptions.Set(audio, "voice", voice ?? "mimo_default");

        foreach (var key in new[] { "optimize_text_preview", "optimizeTextPreview" })
            if (options.Remove(key, out var optimize)) audio.TryAdd("optimize_text_preview", optimize);
        var style = TakeString(options, "style_prompt", "stylePrompt", "voice_description", "voiceDescription", "instructions");
        var prompt = string.IsNullOrWhiteSpace(request.Instructions) ? style : request.Instructions;
        if (model == VoiceDesign && prompt is null && audio.GetValueOrDefault("optimize_text_preview").ValueKind != JsonValueKind.True)
            throw new ProviderRequestException("MiMo voice design requires instructions unless optimize_text_preview is enabled.");
        options.Remove("speed");
        options.Remove("language");
        var messages = new List<object>();
        if (prompt is not null || model is VoiceDesign or VoiceClone) messages.Add(new { role = "user", content = prompt ?? "" });
        messages.Add(new { role = "assistant", content = request.Input });
        NativeMediaOptions.Set(options, "audio", audio);
        return (AudioBody(options, model, messages, stream), format);
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (body, format) = SpeechBody(request, false);
        var key = ApiKey();
        var result = await PostAudioAsync(body, key, headers, ct);
        var data = String(Property(Payload(result.Body, "message"), "audio"), "data") ?? throw new JsonException("MiMo returned no speech audio.");
        var audio = new ByteArrayContent(Base64(data, upstream: true));
        audio.Headers.ContentType = new(AudioMime(format));
        return new SpeechProviderResponse(audio, NativeMediaOptions.Metadata(Id, new
        {
            response = NativeMediaOptions.SafeMediaResult(result.Body, key, [data]), headers = result.Headers
        }));
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeechEvents(request, headers, false, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 } || request.Text.Any(part => part is null || part.Type != "text" || part.Text is null))
            throw new ProviderRequestException("MiMo speech requires text parts.");
        if (request.OutputFormat?.Rate is not null) throw new ProviderRequestException("MiMo speech does not accept a custom audio rate.", 422);
        var defaults = Scoped(request.ProviderOptions);
        Dictionary<string, JsonElement> ForPart(StreamingSpeechTextPart part)
        {
            var options = new Dictionary<string, JsonElement>(defaults, StringComparer.Ordinal);
            foreach (var (name, value) in Scoped(part.ProviderOptions)) options[name] = value;
            return options;
        }
        var voice = request.Text[0].Voice ?? request.Voice;
        var first = ForPart(request.Text[0]);
        var firstJson = JsonSerializer.SerializeToElement(first);
        if (request.Text.Skip(1).Any(part => (part.Voice ?? request.Voice) != voice
            || !JsonElement.DeepEquals(firstJson, JsonSerializer.SerializeToElement(ForPart(part)))))
            throw new ProviderRequestException("MiMo speech requires the same voice and options across all text parts.", 422);
        return SpeechEvents(new() { Model = request.Model, Input = string.Concat(request.Text.Select(part => part.Text)), Voice = voice,
            ResponseFormat = request.OutputFormat?.Type, Instructions = request.Instructions, AdditionalProperties = first },
            headers, request.IncludeRawChunks == true, ct);
    }

    private async IAsyncEnumerable<StreamingSpeechPart> SpeechEvents(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers,
        bool includeRaw, [EnumeratorCancellation] CancellationToken ct)
    {
        var (body, format) = SpeechBody(request, true);
        var key = ApiKey();
        JsonElement last = default;
        JsonElement usage = default;
        var emittedAudio = false;
        await foreach (var frame in AudioFrames(body, key, headers, ct))
        {
            if (last.ValueKind == JsonValueKind.Undefined) yield return new SpeechStreamStartPart();
            var data = String(Property(Payload(frame, "delta"), "audio"), "data");
            last = data is null ? NativeMediaOptions.SafeResult(frame, key) : NativeMediaOptions.SafeMediaResult(frame, key, [data]);
            if (Property(last, "usage") is { ValueKind: JsonValueKind.Object } reported) usage = reported;
            if (includeRaw) yield return new SpeechRawPart { RawValue = last };
            if (data is { Length: > 0 })
            {
                emittedAudio = true;
                yield return new SpeechAudioPart { Audio = Convert.ToBase64String(Base64(data, upstream: true)), AudioFormat = new() { Type = AudioMime(format) },
                    ProviderMetadata = NativeMediaOptions.Metadata(Id, last) };
            }
        }
        if (!emittedAudio) throw new IOException("MiMo returned no speech audio.");
        yield return new SpeechFinishPart
        {
            ProviderMetadata = NativeMediaOptions.Metadata(Id, last),
            Usage = usage.ValueKind == JsonValueKind.Object ? new StreamingSpeechUsage { InputTokens = Count(usage, "prompt_tokens"),
                OutputTokens = Count(usage, "completion_tokens"), Raw = usage.Deserialize<Dictionary<string, JsonElement>>() } : null
        };
    }

    internal static AudioSpeechUsage? OpenAISpeechUsage(StreamingSpeechUsage? usage)
        => usage?.Raw is { } values ? new() { InputTokens = Int(values, "prompt_tokens"), OutputTokens = Int(values, "completion_tokens"),
            TotalTokens = Int(values, "total_tokens") } : null;

    private static int? Int(Dictionary<string, JsonElement> usage, string name)
        => usage.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var count) ? count : null;
}
