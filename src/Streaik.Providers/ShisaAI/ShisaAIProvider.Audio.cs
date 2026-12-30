using System.Net.Http.Json;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class ShisaAIProvider
{
    public bool IsSpeechModel(string model) => model == Speech || model.StartsWith(Speech + "/", StringComparison.Ordinal);
    public bool IsTranscriptionModel(string model) => model == Asr;

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeechAsync(request, request.StreamFormat == "audio", headers, ct);

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeechAsync(request, true, headers, ct);

    private async Task<HttpResponseMessage> SpeechAsync(AudioSpeechRequest request, bool stream, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Unknown Shisa speech model.", 404);
        var options = Read(Id, request.AdditionalProperties, new HashSet<string>(), legacyMetadata: true);
        var voice = request.Model == Speech ? StringOption(options, "voice_id") ?? request.Voice : request.Model[(Speech.Length + 1)..];
        if (!Guid.TryParseExact(voice, "D", out _)) throw new ProviderRequestException("Select a Shisa voice UUID.");
        var format = (StringOption(options, "format") ?? request.ResponseFormat ?? "mp3") switch
        {
            "audio/mpeg" => "mp3", "audio/wav" => "wav", "audio/ogg" => "ogg", "audio/pcm" or "pcm16" => "pcm",
            "audio/flac" => "flac", var other => other
        };
        var payload = options.Where(p => p.Key is "sample_rate" or "temperature").ToDictionary();
        Set(payload, "text", request.Input);
        Set(payload, "voice_id", voice);
        Set(payload, "format", format);
        Set(payload, "stream", stream || options.GetValueOrDefault("stream").ValueKind == JsonValueKind.True);
        using var client = CreateClient();
        using var content = JsonContent.Create(payload, options: Json);
        using var upstream = await SendAsync(client, HttpMethod.Post, "tts", content, "Bearer", ApiKey(), headers, ct, Code);
        return SpeechProviderResponse.TakeAudio(upstream, payload, Metadata(Id, new { voice_id = voice, format }));
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Unknown Shisa transcription model.", 404);
        var key = ApiKey();
        var fields = Read(Id, options, new HashSet<string>(), legacyMetadata: true);
        var payload = fields.Where(p => p.Key is "language" or "hotwords" or "temperature" or "top_p" or "frequency_penalty"
            or "repetition_penalty" or "vad" or "min_silence_gap" or "segment_padding" or "initial_segment_padding_ms"
            or "speech_pad_ms" or "min_segment_duration").ToDictionary();
        if (!string.IsNullOrWhiteSpace(language)) Set(payload, "language", language);
        Set(payload, "audio", await BoundedBase64Async(audio, 25 * 1024 * 1024, ct));
        using var client = CreateClient();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "asr/srt/audio_llm", payload, ChatAuth(), headers, Json, ct, errorCode: Code);
        var body = SafeResult(raw, key);
        var segments = Array(Property(body, "segments")).Select(item =>
        {
            var start = Seconds(item, "start");
            var end = Seconds(item, "end");
            if (end < start) throw new JsonException("Invalid Shisa segment boundaries.");
            return new TranscriptionSegment { StartSecond = start, EndSecond = end,
                Text = String(item, "text") ?? throw new JsonException("Missing Shisa segment text.") };
        }).ToArray();
        var text = String(body, "text") ?? (Property(body, "segments").ValueKind == JsonValueKind.Array
            ? string.Join(' ', segments.Select(s => s.Text)) : throw new JsonException("Missing Shisa transcription."));
        return new() { Text = text, Language = String(body, "language"), Segments = segments, Usage = NativeUsage(body),
            ProviderMetadata = Metadata(Id, body), Response = new() { ModelId = model, Body = body, Timestamp = DateTime.UtcNow,
                Headers = NativeHttp.SafeResponseMetadataHeaderValues(upstream) } };

        static double Seconds(JsonElement segment, string field) => Property(segment, field) is { ValueKind: JsonValueKind.Number } number
            && number.TryGetDouble(out var seconds) && double.IsFinite(seconds) && seconds >= 0 ? seconds : throw new JsonException("Invalid Shisa timestamp.");
    }
}
