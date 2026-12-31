using System.Buffers.Binary;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class PlotWeaverProvider
{
    // Called only at EOF. Never estimate an interrupted request from the prefix delivered to the client.
    internal static void CompletePcm(HttpResponseMessage response, long bytes)
    {
        if (response is not SpeechProviderResponse { ProviderMetadata: { } metadata } || response.Content.Headers.ContentType?.MediaType != "audio/pcm") return;
        if (bytes <= 0 || bytes % 2 != 0) throw new IOException("Incomplete PlotWeaver audio.");
        ReportedProviderCost.Attach(metadata, bytes / 48000m * 0.06m / 60m);
    }

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeechAsync(request, false, headers, ct);

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeechAsync(request, true, headers, ct);

    private async Task<HttpResponseMessage> SpeechAsync(AudioSpeechRequest request, bool stream, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model) || string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Select PlotWeaver speech and supply text.");
        var options = Read(Id, request.AdditionalProperties, Controls, legacyMetadata: true);
        if (string.IsNullOrWhiteSpace(StringOption(options, "language"))) throw new ProviderRequestException("PlotWeaver speech requires language.", 422);
        var fields = options.Where(p => p.Key is "language" or "voice_id" or "fast" or "normalize" or "mode").ToDictionary();
        Set(fields, "text", request.Input);
        if (request.Model.StartsWith("speech/", StringComparison.Ordinal)) Set(fields, "voice_id", request.Model[7..]);
        else if (!fields.ContainsKey("voice_id") && !string.IsNullOrWhiteSpace(request.Voice)) Set(fields, "voice_id", request.Voice);
        if (request.Model.StartsWith("storm-", StringComparison.Ordinal)) Set(fields, "model", request.Model);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        client.Timeout = TimeSpan.FromMinutes(2);
        using var message = NativeHttp.Post(stream ? "speech/stream" : "speech", fields, Auth(key), headers, Json, stream ? "*/*" : "audio/wav");
        using var response = await NativeHttp.SendAsync(client, message, ct);
        var safe = HttpSpeechAudio.Headers(response, key, "X-Model", "X-Voice", "X-Language", "X-Characters", "X-Cross-Lingual", "X-Overflow", "X-Audio-Format", "X-Sample-Rate");
        if (response.Content.Headers.ContentLength == 0) throw new IOException("Empty PlotWeaver audio.");
        decimal? seconds = null;
        if (stream)
        {
            if (safe.GetValueOrDefault("X-Audio-Format") is not (null or "pcm_s16le") || safe.GetValueOrDefault("X-Sample-Rate") is not (null or "24000")
                || response.Content.Headers.ContentType?.MediaType is "application/json" or "text/html") throw new IOException("Unexpected PlotWeaver PCM format.");
            response.Content.Headers.ContentType = new("audio/pcm");
        }
        else
        {
            if (response.Content.Headers.ContentType?.MediaType != "audio/wav") throw new IOException("Expected PlotWeaver WAV audio.");
            await response.Content.LoadIntoBufferAsync(32 * 1024 * 1024, ct);
            seconds = WaveSeconds(await response.Content.ReadAsByteArrayAsync(ct));
        }
        var usage = long.TryParse(safe.GetValueOrDefault("X-Characters"), out var count) && count >= 0
            ? JsonSerializer.SerializeToElement(new { characters = count }) : (JsonElement?)null;
        var metadata = Metadata(Id, new { headers = safe, usage, audioFormat = stream ? "pcm" : "wav", sampleRate = stream ? 24000 : (int?)null,
            encoding = stream ? "pcm_s16le" : null, channels = stream ? 1 : (int?)null });
        var result = new SpeechProviderResponse(response.Content, ReportedProviderCost.Attach(metadata, seconds * 0.06m / 60m))
            { Usage = usage, ResponseHeaders = safe };
        response.Content = null;
        return result;
    }

    // Measure complete PCM data, not the RIFF container, character header or a partially delivered stream.
    private static decimal? WaveSeconds(ReadOnlySpan<byte> wave)
    {
        if (wave.Length < 12 || !wave.StartsWith("RIFF"u8) || !wave[8..].StartsWith("WAVE"u8)) return null;
        var rate = 0;
        for (var chunk = wave[12..]; chunk.Length >= 8;)
        {
            var size = BinaryPrimitives.ReadInt32LittleEndian(chunk[4..]);
            if (size < 0 || size > chunk.Length - 8) return null;
            if (chunk.StartsWith("fmt "u8) && size >= 16 && BinaryPrimitives.ReadUInt16LittleEndian(chunk[8..]) == 1)
                rate = BinaryPrimitives.ReadInt32LittleEndian(chunk[16..]);
            if (chunk.StartsWith("data"u8) && rate > 0 && size > 0) return (decimal)size / rate;
            var next = 8 + size + (size & 1);
            if (next > chunk.Length) return null;
            chunk = chunk[next..];
        }
        return null;
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Select a PlotWeaver transcription model.");
        var fields = Read(Id, options, Controls, legacyMetadata: true);
        if (!string.IsNullOrWhiteSpace(language)) Set(fields, "language", language);
        var lang = StringOption(fields, "language");
        var beta = lang is "af" or "am" or "bas" or "bem" or "dyu" or "fon" or "xh" or "kab" or "rw" or "lg" or "luo" or "nso" or "fuc" or "st" or "sw" or "ss" or "tig" or "tn" or "wo" or "zu";
        if (beta != (model == Beta) || beta && fields.Keys.Any(k => k is "keyterms" or "format" or "domain"))
            throw new ProviderRequestException("ASR 3.0 requires a beta language and does not support word lists or formatting.", 422);
        var format = StringOption(fields, "response_format") ?? "json";
        if (format is not ("json" or "srt" or "vtt")) throw new ProviderRequestException("Use JSON, SRT or VTT.");
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var form = new MultipartFormDataContent();
        var bytes = await BoundedBytesAsync(audio, 25 * 1024 * 1024, ct);
        AddFile(form, "file", new MemoryStream(bytes.Array!, bytes.Offset, bytes.Count, false), mediaType, fileName);
        foreach (var (name, value) in fields)
        {
            if (name == "keyterms")
            {
                if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 500 || value.EnumerateArray().Any(v => v.ValueKind != JsonValueKind.String))
                    throw new ProviderRequestException("Use up to 500 keyterms.");
                form.Add(new StringContent(value.GetRawText()), name);
            }
            else if (name is "language" or "timestamps" or "response_format" or "domain" or "format" && value.ValueKind == JsonValueKind.String)
                form.Add(new StringContent(value.GetString()!), name);
        }
        using var message = new HttpRequestMessage(HttpMethod.Post, "transcriptions") { Content = form };
        Auth(key)(message.Headers);
        using var response = await NativeHttp.SendAsync(client, message, ct);
        var safe = HttpSpeechAudio.Headers(response, key);
        var raw = SafeResult(format == "json" ? await NativeHttp.ReadAsync<JsonElement>(response, Json, ct)
            : JsonSerializer.SerializeToElement(new { text = await response.Content.ReadAsStringAsync(ct) }), key);
        var duration = Property(raw, "audio_duration_s");
        decimal? seconds = duration.ValueKind == JsonValueKind.Number && duration.TryGetDecimal(out var n) && n >= 0 ? n : null;
        return new()
        {
            Text = String(raw, "text") ?? throw new JsonException("Missing PlotWeaver transcript."),
            Language = String(raw, "detected_language") ?? String(raw, "language"), DurationInSeconds = (double?)seconds,
            Segments = HttpFileTranscription.Timings(raw, "segments", "text").ToArray(), Usage = UsageCounts(raw, "audio_duration_s"),
            ProviderMetadata = ReportedProviderCost.Attach(HttpFileTranscription.Metadata(Id, raw, safe), seconds * 0.003m / 60m),
            Response = new() { Timestamp = DateTime.UtcNow, ModelId = String(raw, "model") ?? model, Body = raw, Headers = safe }
        };
    }
}
