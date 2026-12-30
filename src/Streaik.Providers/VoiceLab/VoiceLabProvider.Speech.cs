using System.Buffers.Binary;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class VoiceLabProvider
{
    private const int AudioLimit = 128 * 1024 * 1024;

    private HttpContent Synthesis(AudioSpeechRequest request, bool stream, out bool mayReuseAudio)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Select a VoiceLab speech model.", 422);
        var route = request.Model.Split('/');
        var body = MediaJobs.Options(Id, request.AdditionalProperties, "language", "voice_id", "use_cache", "segments", "speed", "text");
        mayReuseAudio = body.GetValueOrDefault("use_cache").ValueKind == JsonValueKind.True;
        NativeMediaOptions.Set(body, "model_id", route[0]);
        if (route.Length == 3) NativeMediaOptions.Set(body, "language", route[1]);
        if (string.IsNullOrWhiteSpace(NativeMediaOptions.StringOption(body, "language"))) throw new ProviderRequestException("Select a VoiceLab language.");
        if (request.Speed is { } speed) NativeMediaOptions.Set(body, "speed", speed);
        if (body.TryGetValue("speed", out var rate) && (rate.ValueKind != JsonValueKind.Number || rate.GetDouble() is < 0.5 or > 2 || stream && rate.GetDouble() != 1))
            throw new ProviderRequestException("Invalid VoiceLab speed.", 422);
        if (body.TryGetValue("segments", out var segments))
        {
            if (stream || body.ContainsKey("use_cache") || body.ContainsKey("text") || body.ContainsKey("voice_id")
                || segments.ValueKind != JsonValueKind.Array || segments.GetArrayLength() is < 2 or > 8
                || segments.EnumerateArray().Any(s => string.IsNullOrWhiteSpace(String(s, "voice_id")) || string.IsNullOrWhiteSpace(String(s, "text")))
                || segments.EnumerateArray().Sum(s => String(s, "text")!.EnumerateRunes().Count()) > 5000)
                throw new ProviderRequestException("VoiceLab requires 2–8 speaker segments without streaming or cache.", 422);
        }
        else
        {
            var voice = route.Length == 3 ? route[2] : NativeMediaOptions.StringOption(body, "voice_id") ?? request.Voice;
            var text = NativeMediaOptions.StringOption(body, "text") ?? request.Input;
            if (string.IsNullOrWhiteSpace(voice) || string.IsNullOrWhiteSpace(text) || text.Trim().EnumerateRunes().Count() > 5000)
                throw new ProviderRequestException("Select a VoiceLab voice and enter 1–5000 characters.", 422);
            NativeMediaOptions.Set(body, "voice_id", voice);
            NativeMediaOptions.Set(body, "text", text);
        }
        if (stream)
        {
            if (route[0] != "lison-v2" || mayReuseAudio)
                throw new ProviderRequestException("VoiceLab HTTP streaming requires Lison v2 without cache.", 422);
            NativeMediaOptions.Set(body, "stream", true);
        }
        var json = JsonSerializer.SerializeToUtf8Bytes(body, Json);
        if (json.Length > 65536) throw new ProviderRequestException("VoiceLab request exceeds 64 KiB.", 413);
        return new ByteArrayContent(json) { Headers = { ContentType = new("application/json") } };
    }

    private async Task<(ArraySegment<byte> Wav, JsonElement Metadata)> DownloadAsync(HttpClient client, string id, double delay, CancellationToken ct)
    {
        var job = await PollAsync(client, Generations, id, delay, ct);
        using var assets = clients.CreateClient(Assets);
        var url = String(job, "audio_url") ?? throw new JsonException("Missing VoiceLab audio.");
        var (wav, mime) = await PublicMediaDelivery.DownloadBytesAsync(assets, url, "audio/wav", AudioLimit, ct);
        if (mime is not ("audio/wav" or "audio/x-wav")) throw new IOException("Expected VoiceLab WAV audio.");
        return (wav, SafeJob(job));
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.ResponseFormat is not (null or "" or "wav" or "audio/wav")) throw new ProviderRequestException("VoiceLab returns WAV.", 422);
        using var body = Synthesis(request, false, out var mayReuseAudio);
        using var client = clients.CreateClient(Id);
        using var response = await SubmitAsync(client, "tts", body, headers, false, true, ct);
        string? id = null;
        ArraySegment<byte> wav;
        JsonElement metadata;
        if (response.StatusCode == HttpStatusCode.Accepted)
        {
            var ack = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
            id = JobId(String(ack, "id"), "gen_");
            (wav, metadata) = await DownloadAsync(client, id, Delay(response), ct);
        }
        else
        {
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentType?.MediaType != "audio/wav")
                throw new IOException("Expected VoiceLab WAV audio.");
            if (response.Headers.TryGetValues("X-VoiceLab-Generation-ID", out var values)) id = JobId(values.Single(), "gen_");
            var details = response.Headers.Where(x => x.Key.StartsWith("X-VoiceLab-", StringComparison.OrdinalIgnoreCase))
                .ToDictionary(x => x.Key, x => string.Join(',', x.Value));
            metadata = NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(details), Key);
            await using var input = await response.Content.ReadAsStreamAsync(ct);
            wav = await BoundedBytesAsync(input, AudioLimit, ct);
        }
        try { return MediaJobs.Speech(Id, wav, "audio/wav", metadata, null); }
        finally { if (id != null && !mayReuseAudio && NewSubmission(response)) await DeleteAsync(client, Generations, id); }
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 } || request.Text.Any(p => p.Type != "text" || p.ProviderOptions is not null)
            || request.Text.Select(p => p.Voice ?? request.Voice).Distinct().Count() != 1 || request.OutputFormat?.Rate is not (null or 24000))
            throw new ProviderRequestException("VoiceLab streams a single voice at 24 kHz.", 422);
        var options = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, new HashSet<string>());
        if (request.Language != null) NativeMediaOptions.Set(options, "language", request.Language);
        return StreamSpeechAsync(new AudioSpeechRequest { Model = request.Model, Input = string.Concat(request.Text.Select(x => x.Text)),
            Voice = request.Text[0].Voice ?? request.Voice, Speed = request.Speed, AdditionalProperties = options }, headers, ct);
    }

    public async IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var body = Synthesis(request, true, out _);
        using var client = clients.CreateClient(Id);
        using var response = await SubmitAsync(client, "tts", body, headers, true, true, ct);
        yield return new SpeechStreamStartPart { Warnings = [] };
        yield return new SpeechResponseMetadataPart { ModelId = request.Model, Timestamp = DateTime.UtcNow };
        string? id = null;
        JsonElement finished = default;
        using var delivered = new MemoryStream();
        if (response.StatusCode == HttpStatusCode.Accepted)
            id = JobId(String(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), "id"), "gen_");
        else
        {
            var next = 0;
            await using var reader = NativeHttp.ReadNamedSseAsync(response, ct).GetAsyncEnumerator(ct);
            while (true)
            {
                try { if (!await reader.MoveNextAsync()) break; }
                catch (Exception ex) when (id != null && ex is IOException or HttpRequestException) { break; }
                var (kind, data) = reader.Current;
                var frame = JsonSerializer.Deserialize<JsonElement>(data);
                if (kind == "generation" && id is null)
                {
                    id = JobId(String(frame, "id"), "gen_");
                    if (String(frame, "format") != "pcm_s16le" || ProviderModelJson.ReadInt32(frame, "sample_rate") != 24000
                        || ProviderModelJson.ReadInt32(frame, "channels") != 1) throw new IOException("Invalid VoiceLab audio format.");
                }
                else if (kind == "audio.delta" && id != null)
                {
                    if (ProviderModelJson.ReadInt32(frame, "sequence") != next++) break;
                    var bytes = Property(frame, "audio_base64").GetBytesFromBase64();
                    if (bytes.Length % 2 != 0 || delivered.Length + bytes.Length > AudioLimit) throw new IOException("Invalid VoiceLab PCM.");
                    delivered.Write(bytes);
                    yield return Audio(bytes);
                }
                else if (kind is "pending" or "completed" or "error")
                {
                    if (String(frame, "id") is { } terminal && terminal != id) throw new IOException("Mismatched VoiceLab stream.");
                    if (kind == "completed" && delivered.Length > 0) finished = SafeJob(frame);
                    break;
                }
                else throw new IOException("Unexpected VoiceLab stream event.");
            }
        }
        if (id is null) throw new IOException("Missing VoiceLab generation.");
        try
        {
            if (finished.ValueKind == JsonValueKind.Undefined)
            {
                var result = await DownloadAsync(client, id, Delay(response), ct);
                var pcm = RemainingAudio(result.Wav, delivered);
                finished = result.Metadata;
                if (pcm.Length > 0) yield return Audio(pcm);
            }
            yield return new SpeechFinishPart { ProviderMetadata = NativeMediaOptions.Metadata(Id, finished) };
        }
        finally { if (finished.ValueKind != JsonValueKind.Undefined && NewSubmission(response)) await DeleteAsync(client, Generations, id); }

        static SpeechAudioPart Audio(byte[] bytes) => new() { Audio = Convert.ToBase64String(bytes), AudioFormat = new() { Type = "audio/pcm", Rate = 24000 } };
    }

    // A pending/gapped stream resolves to a full WAV, not an incremental continuation.
    private static byte[] RemainingAudio(ArraySegment<byte> wav, MemoryStream sent)
    {
        var data = wav.AsSpan();
        if (data.Length < 12 || !data.StartsWith("RIFF"u8) || !data[8..].StartsWith("WAVE"u8)) throw new IOException("Invalid VoiceLab WAV.");
        for (int offset = 12; offset <= data.Length - 8; )
        {
            var chunk = data[offset..];
            var size = BinaryPrimitives.ReadInt32LittleEndian(chunk[4..]);
            if (size < 0 || size > chunk.Length - 8) break;
            if (chunk.StartsWith("data"u8))
            {
                var pcm = chunk.Slice(8, size);
                if (size == 0 || size % 2 != 0 || !pcm.StartsWith(sent.GetBuffer().AsSpan(0, (int)sent.Length))) break;
                return pcm[(int)sent.Length..].ToArray();
            }
            offset += 8 + size + size % 2;
        }
        throw new IOException("Cannot safely resume VoiceLab audio.");
    }
}
