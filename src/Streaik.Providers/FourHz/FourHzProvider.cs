using System.Buffers.Binary;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class FourHzRegistration
{
    public static IServiceCollection AddFourHz(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, FourHzProvider.Id, "https://api.fourhz.ai/");
        return services.AddProvider<FourHzProvider>(FourHzProvider.Id);
    }
}

internal sealed class FourHzProvider(IHttpClientFactory clients, IProviderCredentials credentials, TimeProvider? clock = null)
    : IModelListingProvider, IChatAudioRoutingProvider, ITranscriptionProvider, IRealtimeTokenProvider
{
    internal const string Id = "fourhz";
    private const string Focus = "fourhz-focus";
    private const string Pre = "v1/asr/pre-recorded/";
    private const string Socket = "wss://api.fourhz.ai/v1/";
    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => model is Focus or "fourhz-spectrum";
    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct) => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);

    private async Task<JsonElement> Send(string path, HttpContent? content, CancellationToken ct, bool agent = false)
    {
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var request = new HttpRequestMessage(content is null ? HttpMethod.Get : HttpMethod.Post, path) { Content = content };
        if (agent) NativeHttp.Bearer(key)(request.Headers);
        else request.Headers.TryAddWithoutValidation("Authorization", key);
        using var response = await NativeHttp.SendAsync(client, request, ct, errorCode: body => String(body, "error_code"));
        var result = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        // Token responses are consumed only by the broker. The media sanitizer removes access_token.
        return agent || path.StartsWith("v1/token?", StringComparison.Ordinal) ? result : NativeMediaOptions.SafeResult(result, key);
    }

    public async Task<RealtimeTokenResponse> CreateRealtimeTokenAsync(string model, RealtimeTokenRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var agent = model is "AmphionLive-Pro/light" or "AmphionLive-Pro/thinking";
        if (!agent && !IsTranscriptionModel(model)) throw new ProviderRequestException("Unknown 4Hz realtime model.", 422);
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var result = agent
            ? await Send("auth/v1/ephemeral-tokens", JsonContent.Create(new { resource = "speech.realtime", expires_in_seconds = 60, max_session_seconds = 1800 }), ct, true)
            : await Send("v1/token?expires_in_seconds=60", null, ct);
        var expires = now.AddSeconds(60);
        var key = RequiredKey(credentials, Id);
        if (String(result, agent ? "access_token" : "token") is not { Length: > 0 and <= 8192 } token
            || token.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) || token.Contains(key, StringComparison.Ordinal)
            || agent && (String(result, "code") is not (null or "success") || String(result, "scope") is not (null or "speech:realtime")
                || String(result, "resource") is not (null or "speech.realtime") || String(result, "protocol") is not (null or "websocket")
                || String(result, "expires_at") is { } time && (!DateTimeOffset.TryParse(time, out expires) || expires <= now)))
            throw new JsonException("Invalid 4Hz credential.");
        return new() { Token = token, ExpiresAt = expires.ToUnixTimeSeconds(), Url = Socket + (agent
            ? $"agent/realtime?model=AmphionLive-Pro&engine={model.Split('/')[1]}&audio=binary" : $"asr/realtime?speech_model={model}") };
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Unknown 4Hz transcription model.", 422);
        var fields = MediaJobs.FileOptions(Id, audio, options, "fourhz_enrollment_id", "speaker_vad", "reject_background_speech", "speaker_labels", "fourhz_identify_candidates",
            "language_code", "language_codes", "keyterms_prompt", "word_boost", "cleanup_level", "translate_mode", "target_language",
            "cleanup_text_emotion", "text_emotion", "hotword_pool_id", "fourhz_cleanup_level", "fourhz_translate_mode",
            "fourhz_target_language", "fourhz_text_emotion", "fourhz_hotword_pool_id", "callback_url", "webhook_url", "config");
        if (fields.Remove("config", out var config))
        {
            if (config.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("Invalid 4Hz config.");
            foreach (var p in config.EnumerateObject()) fields[p.Name] = p.Value;
        }
        if (fields.Keys.Any(k => k.ToLowerInvariant() is "callback_url" or "webhook_url" or "audio_url" or "speaker_labels" or "fourhz_identify_candidates" or "headers" or "authorization" or "api_key"))
            throw new ProviderRequestException("Unsupported 4Hz file option.");
        if (model == Focus && string.IsNullOrWhiteSpace(NativeMediaOptions.StringOption(fields, "fourhz_enrollment_id")))
            throw new ProviderRequestException("Focus requires fourhz_enrollment_id.", 422);
        language ??= NativeMediaOptions.StringOption(fields, "language");
        fields.Remove("language");
        fields.Remove("model");
        fields.Remove("speech_model");
        if (language is { Length: > 0 } and not "auto") fields.TryAdd("language_code", JsonSerializer.SerializeToElement(language));

        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int count;
        while ((count = await audio.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + count > 512 * 1024 * 1024) throw new ProviderRequestException("4Hz audio exceeds 512 MiB.", 413);
            buffer.Write(chunk, 0, count);
        }
        var bytes = buffer.GetBuffer();
        var size = (int)buffer.Length;
        var pcm = mediaType.Split(';')[0] == "audio/pcm" || fileName.EndsWith(".pcm", StringComparison.OrdinalIgnoreCase);
        if (pcm && size % 2 != 0) throw new ProviderRequestException("Invalid PCM16 audio length.", 422);
        var seconds = pcm ? size / 32000d : Duration(bytes.AsSpan(0, size));
        if (seconds < .08) throw new ProviderRequestException("4Hz requires at least 80 ms of audio.", 422);
        var sync = seconds <= 30 && size <= 40_000_000;
        Normalize(fields, sync, model == Focus);
        JsonElement result;
        if (sync)
        {
            using var form = new MultipartFormDataContent();
            buffer.Position = 0;
            AddFile(form, "audio", buffer, mediaType, fileName);
            NativeMediaOptions.Set(fields, "model", model);
            if (pcm)
            {
                form.Add(new StringContent("16000"), "sample_rate");
                form.Add(new StringContent("1"), "channels");
            }
            if (model == Focus)
                foreach (var (name, value) in fields)
                    form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
            else form.Add(JsonContent.Create(fields), "config");
            result = await Send("v1/asr/sync", form, ct);
        }
        else
        {
            if (pcm)
            {
                // PRE needs a complete container. Wrap the same mono 16 kHz samples without resampling.
                buffer.SetLength(size + 44);
                bytes = buffer.GetBuffer();
                System.Array.Copy(bytes, 0, bytes, 44, size);
                buffer.Position = 0;
                using var wav = new BinaryWriter(buffer, System.Text.Encoding.UTF8, leaveOpen: true);
                wav.Write("RIFF"u8); wav.Write(size + 36); wav.Write("WAVEfmt "u8); wav.Write(16);
                wav.Write((short)1); wav.Write((short)1); wav.Write(16000); wav.Write(32000); wav.Write((short)2); wav.Write((short)16);
                wav.Write("data"u8); wav.Write(size);
                size += 44;
            }
            using var content = new ByteArrayContent(bytes, 0, size);
            content.Headers.ContentType = new("application/octet-stream");
            var upload = await Send(Pre + "upload", content, ct);
            var url = String(upload, "upload_url");
            if (string.IsNullOrWhiteSpace(url)) throw new JsonException("Missing 4Hz upload_url.");
            NativeMediaOptions.Set(fields, "audio_url", url);
            NativeMediaOptions.Set(fields, "speech_model", model);
            var job = await Send(Pre + "transcript", JsonContent.Create(fields), ct);
            if (String(job, "id") is not { Length: > 0 } id || id is "." or "..") throw new JsonException("Missing 4Hz transcript ID.");
            result = await MediaJobs.PollAsync(job, state => String(state, "status") switch
            {
                "queued" or "processing" => 1,
                "completed" => null,
                "error" => throw new ProviderRequestException(String(state, "error") ?? "4Hz transcription failed.", 422),
                _ => throw new JsonException("Unknown 4Hz transcript status.")
            }, async (_, token) =>
            {
                var next = await Send(Pre + "transcript/" + Uri.EscapeDataString(id), null, token);
                return String(next, "id") == id ? next : throw new JsonException("Mismatched 4Hz transcript.");
            }, clock ?? TimeProvider.System, ct);
        }
        var duration = sync ? HttpFileTranscription.Number(result, "audio_duration_ms") / 1000 : HttpFileTranscription.Number(result, "audio_duration");
        if (Property(result, "text").ValueKind is not (JsonValueKind.String or JsonValueKind.Null)) throw new JsonException("Missing 4Hz transcript text.");
        return new() { Text = String(result, "text") ?? String(result, "translated_text") ?? String(result, "cleaned_text") ?? "",
            Language = String(result, "language_code"), Segments = [], DurationInSeconds = duration,
            Usage = Property(result, "usage") is { ValueKind: JsonValueKind.Object } usage ? usage : duration is null ? null : sync
                ? JsonSerializer.SerializeToElement(new { audio_duration_ms = Property(result, "audio_duration_ms") })
                : JsonSerializer.SerializeToElement(new { audio_duration = Property(result, "audio_duration") }),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, result), Response = new() { ModelId = model, Timestamp = DateTime.UtcNow, Body = result } };
    }

    private static void Normalize(Dictionary<string, JsonElement> fields, bool sync, bool focus)
    {
        void Rename(string from, string to)
        {
            if (from != to && fields.Remove(from, out var value)) fields.TryAdd(to, value);
        }
        foreach (var name in new[] { "cleanup_level", "translate_mode", "target_language", "hotword_pool_id", "text_emotion" })
            Rename("fourhz_" + name, name);
        Rename("cleanup_text_emotion", "text_emotion");
        if (!sync) Rename("text_emotion", "cleanup_text_emotion");
        if (fields.GetValueOrDefault("translate_mode").ValueKind != JsonValueKind.True) fields.Remove("target_language");
        if (sync && focus)
            foreach (var name in new[] { "cleanup_level", "translate_mode", "target_language", "hotword_pool_id", "text_emotion" })
                Rename(name, "fourhz_" + name);
        Rename("language_codes", "language_code");
        if (fields.Remove("language_code", out var code))
        {
            var codes = code.ValueKind == JsonValueKind.Array ? code.Deserialize<string[]>()! : [code.GetString()!];
            if (codes.Length > 0) fields[sync ? "language_codes" : "language_code"] = sync && !focus
                ? JsonSerializer.SerializeToElement(codes) : JsonSerializer.SerializeToElement(codes[0]);
        }
        Rename("word_boost", "keyterms_prompt");
        if (fields.TryGetValue("keyterms_prompt", out var terms))
        {
            if (focus && sync && terms.ValueKind == JsonValueKind.Array)
                NativeMediaOptions.Set(fields, "keyterms_prompt", string.Join(',', terms.Deserialize<string[]>()!));
            else if (!(focus && sync) && terms.ValueKind == JsonValueKind.String)
                NativeMediaOptions.Set(fields, "keyterms_prompt", terms.GetString()!.Split([',', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        }
    }

    private static double Duration(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 12 && data.StartsWith("RIFF"u8) && data[8..].StartsWith("WAVE"u8))
        {
            uint rate = 0;
            for (var p = 12; p <= data.Length - 8;)
            {
                var length = BinaryPrimitives.ReadInt32LittleEndian(data[(p + 4)..]);
                if (length < 0 || length > data.Length - p - 8) break;
                if (data[p..].StartsWith("fmt "u8) && length >= 16) rate = BinaryPrimitives.ReadUInt32LittleEndian(data[(p + 16)..]);
                if (data[p..].StartsWith("data"u8) && rate > 0) return length / (double)rate;
                p += 8 + length + (length & 1);
            }
        }
        // Opus granule positions use a 48 kHz clock, regardless of capture rate.
        if (data.StartsWith("OggS"u8))
        {
            var skip = -1;
            long samples = 0;
            while (data.Length >= 27 && data.StartsWith("OggS"u8))
            {
                var start = 27 + data[26];
                if (data.Length < start) break;
                var length = start;
                foreach (var n in data[27..start]) length += n;
                if (length > data.Length) break;
                if (length >= start + 12 && data[start..].StartsWith("OpusHead"u8)) skip = BinaryPrimitives.ReadUInt16LittleEndian(data[(start + 10)..]);
                if ((data[5] & 4) != 0 && skip >= 0)
                {
                    samples += BinaryPrimitives.ReadInt64LittleEndian(data[6..]) - skip;
                    skip = -1;
                }
                data = data[length..];
            }
            if (data.IsEmpty && samples > 0 && skip < 0) return samples / 48000d;
        }
        throw new ProviderRequestException("Expected a complete WAV or Ogg Opus recording.", 415);
    }
}
