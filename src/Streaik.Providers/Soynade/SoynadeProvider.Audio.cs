using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class SoynadeProvider
{
    private const string Asr = "v1/audio/transcriptions", TranslateSpeech = "v1/audio/translations";
    private readonly CompatibleTranscriptionEndpoints asr = new(clients, credentials, Id, path: Asr, omitModel: true,
        legacyMetadata: true, acceptPlainText: true, batchResponseFormat: "json", includeResponseMetadata: true,
        sanitizeResponseMetadata: true, maxMultipartBytes: AudioLimit, prepareFields: PrepareAudio);
    private readonly CompatibleTranscriptionEndpoints translation = new(clients, credentials, Id, path: TranslateSpeech, omitModel: true,
        legacyMetadata: true, acceptPlainText: true, batchResponseFormat: "json", includeResponseMetadata: true,
        sanitizeResponseMetadata: true, maxMultipartBytes: AudioLimit, prepareFields: PrepareAudio);

    private static void PrepareAudio(Dictionary<string, JsonElement> fields)
    {
        if (Translation(fields) && fields.Remove("language", out var source)) fields.TryAdd("source_language", source);
        if (StringOption(fields, "response_format") is not (null or "json" or "text"))
            throw new ProviderRequestException("Soynade transcripts support JSON or text.", 422);
        if (fields.Keys.Any(k => k is not ("language" or "source_language" or "target_language" or "temperature" or "response_format")))
            throw new ProviderRequestException("Unsupported Soynade audio option.", 422);
    }

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (model != Oolel || request.Files.Count != 1 || request.Files.GetFile("file") is not { Length: > 0 and <= AudioLimit } || request["stream"] == "true")
            throw new ProviderRequestException("Select Oolel Speech V1 and one non-streamed recording up to 50 MB.", 422);
        var translate = request.ContainsKey("target_language") || request.ContainsKey("source_language");
        foreach (var name in new[] { Id, "providerOptions", "providerMetadata" })
        {
            if (!request.TryGetValue(name, out var value)) continue;
            JsonElement options;
            try { options = JsonSerializer.Deserialize<JsonElement>(value.ToString()); }
            catch (JsonException) { throw new ProviderRequestException("Invalid Soynade audio options."); }
            if (name != Id) options = Property(options, Id);
            translate |= options.ValueKind == JsonValueKind.Object && (options.TryGetProperty("source_language", out _) || options.TryGetProperty("target_language", out _));
        }
        return (translate ? translation : asr).NativeAsync(model, request, headers, ct);
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (model != Oolel) throw new ProviderRequestException("Select Oolel Speech V1.");
        var fields = Read(Id, options, new HashSet<string> { "model", "file" }, true);
        var translate = Translation(fields);
        if (!fields.Remove("audio_url", out var hosted))
        {
            if (audio.CanSeek && audio.Length > AudioLimit) throw new ProviderRequestException("Soynade audio exceeds 50 MB.", 413);
            return await (translate ? translation : asr).TranscribeAsync(model, audio, mediaType, fileName, language, fields, headers, ct);
        }
        if (hosted.ValueKind != JsonValueKind.String || audio.CanSeek && audio.Length != 0)
            throw new ProviderRequestException("Supply a single Soynade audio source.");
        RequireAudioUrl(hosted.GetString()!);
        if (!string.IsNullOrEmpty(language)) Set(fields, "language", language);
        PrepareAudio(fields);
        fields["audio_url"] = hosted;
        using var client = CreateClient();
        using var post = NativeHttp.Post(translate ? TranslateSpeech : Asr, fields, ChatAuth(), headers, Json, "*/*");
        using var upstream = await NativeHttp.SendAsync(client, post, ct);
        var raw = StringOption(fields, "response_format") == "text" ? JsonSerializer.SerializeToElement(await upstream.Content.ReadAsStringAsync(ct))
            : await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        var safe = SafeResult(raw, ApiKey(), hosted.GetString());
        return new() { Text = raw.ValueKind == JsonValueKind.String ? raw.GetString()! : String(raw, "text") ?? throw new JsonException("Missing transcript."),
            ProviderMetadata = Metadata(Id, safe), Response = new() { ModelId = model, Body = safe, Timestamp = DateTime.UtcNow,
                Headers = NativeHttp.SafeResponseMetadataHeaders(upstream) } };
    }

    private static readonly string[] WestAfrican = ["female-1", "fatima", "pape", "modou", "bintou", "rokia", "sory", "sekou", "bakary"];
    private static readonly Dictionary<string, string[]> Speakers = new()
    {
        ["wo"] = WestAfrican, ["bm"] = WestAfrican,
        ["fr"] = ["nadia", "camille", "samba", "ibrahima", "leo", "maya"],
        ["en"] = ["clara", "zainab", "chloe", "david", "lamine"]
    };
    internal const string SeedHeader = "X-Generation-Seed";

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeechAsync(request, headers, false, ct);
    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeechAsync(request, headers, true, ct);

    private async Task<HttpResponseMessage> SpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, bool stream, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model) || string.IsNullOrWhiteSpace(request.Input) || request.Input.EnumerateRunes().Count() > 300)
            throw new ProviderRequestException("Oolel Voices V3 requires 1–300 characters.", 422);
        var fields = Read(Id, request.AdditionalProperties, new HashSet<string>(), true);
        var language = StringOption(fields, "language") ?? "wo";
        var voice = StringOption(fields, "reference_voice") ?? request.Voice ?? StringOption(fields, "voice") ?? "default";
        var format = StringOption(fields, "output_format") ?? request.ResponseFormat ?? StringOption(fields, "response_format") ?? "wav";
        if (!Speakers.TryGetValue(language, out var available) || voice != "default" && !available.Contains(voice) || format is not ("wav" or "mp3"))
            throw new ProviderRequestException("Select a built-in voice for this language and WAV or MP3.", 422);
        var body = new Dictionary<string, JsonElement>();
        foreach (var (name, value) in fields)
        {
            if (name is "voice" or "language" or "reference_voice" or "response_format" or "output_format" or "stream_format" or "stream") continue;
            var valid = name switch
            {
                "seed" => value.ValueKind == JsonValueKind.Null || value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n) && n >= 0
                    || value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } digits && digits.All(char.IsAsciiDigit) && long.TryParse(digits, out _),
                "exaggeration" or "temperature" or "cfg_weight" or "min_p" or "top_p" => value.ValueKind == JsonValueKind.Null ||
                    value.ValueKind == JsonValueKind.Number && value.GetDouble() is >= 0 and <= 1,
                "max_tokens" => value.ValueKind == JsonValueKind.Null || value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var max) && max is >= 1 and <= 1500,
                "repetition_penalty" => value.ValueKind is JsonValueKind.Null or JsonValueKind.Number,
                _ => false
            };
            if (!valid) throw new ProviderRequestException("Invalid or unsupported Soynade speech control.", 422);
            body[name] = value;
        }
        Set(body, "text", request.Input);
        Set(body, "model", request.Model);
        Set(body, "language", language);
        Set(body, "reference_voice", voice);
        Set(body, "output_format", format);
        Set(body, "stream", stream || fields.GetValueOrDefault("stream").ValueKind == JsonValueKind.True);
        using var client = CreateClient();
        using var post = NativeHttp.Post("v1/text-to-speech", body, ChatAuth(), headers, Json, "audio/*");
        using var upstream = await NativeHttp.SendAsync(client, post, ct);
        if (upstream.Content.Headers.ContentLength == 0) throw new IOException("Soynade returned no audio.");
        var responseHeaders = HttpSpeechAudio.Headers(upstream, ApiKey(), SeedHeader);
        return HttpSpeechAudio.Take(upstream, Id, responseHeaders, format, 24000);
    }
}
