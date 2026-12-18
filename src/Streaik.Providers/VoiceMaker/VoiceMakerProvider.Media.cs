using System.Net.Http.Json;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class VoiceMakerProvider
{
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "stream", "stream_format", "text", "input", "voice", "response_format", "instructions" };
    private static readonly HashSet<string> TranscriptionControls = new(StringComparer.OrdinalIgnoreCase)
        { "audio", "model", "file", "stream", "response_format" };
    private static readonly HashSet<string> VideoControls = new(NativeVideoMedia.Controls, StringComparer.OrdinalIgnoreCase) { "prompt", "operation" };

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Unknown VoiceMaker speech model.");
        var body = Read(Id, request.AdditionalProperties, SpeechControls);
        Set(body, "text", request.Input);
        NativeVideoMedia.Default(body, "voice_id", string.IsNullOrWhiteSpace(request.Voice) ? "aisha" : request.Voice);
        if (request.Speed is { } speed) NativeVideoMedia.Default(body, "speed", speed);
        if (request.ResponseFormat is { Length: > 0 } format) NativeVideoMedia.Default(body, "output_format", format == "opus" ? "ogg" : format);
        var key = Key();
        using var client = clients.CreateClient(Id);
        var raw = await NativeHttp.PostAsync<object, JsonElement>(client, "tts/generate", body, Bearer(key), headers, Json, ct);
        if (String(raw, "status") is not null) raw = await WaitForJobAsync(client, raw, "tts", "id", key, headers, ct);
        var url = String(raw, "audio_url") ?? throw new JsonException("VoiceMaker returned no speech URL.");
        var mime = (String(raw, "output_format") ?? StringOption(body, "output_format")) switch { "mp3" => "audio/mpeg", "ogg" => "audio/ogg", _ => "audio/wav" };
        using var delivery = clients.CreateClient(Assets);
        var (data, mediaType) = await PublicMediaDelivery.DownloadAsync(delivery, url, mime, 32 * 1024 * 1024, ct);
        var content = new ByteArrayContent(Convert.FromBase64String(data));
        content.Headers.ContentType = new(mediaType);
        return new SpeechProviderResponse(content, Metadata(Id, SafeResult(raw, key, url)));
    }

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = TranscriptionFields(language, options);
        var form = new MultipartFormDataContent();
        var file = new StreamContent(audio);
        if (System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(mediaType, out var type)) file.Headers.ContentType = type;
        form.Add(file, "audio", fileName);
        foreach (var (name, value) in fields)
        {
            if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) continue;
            form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()),
                name == "webhookUrl" ? "webhook_url" : name);
        }
        return TranscribeCoreAsync(model, form, null, headers, ct);
    }

    internal Task<TranscriptionResponse> TranscribeUrlAsync(string model, string url, string? language, IReadOnlyDictionary<string, JsonElement>? options,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = TranscriptionFields(language, options);
        Set(body, "audio", RequireUrl(url, "audio"));
        if (body.Remove("webhook_url", out var webhook)) body.TryAdd("webhookUrl", webhook);
        return TranscribeCoreAsync(model, JsonContent.Create(body, options: Json), url, headers, ct);
    }

    private static Dictionary<string, JsonElement> TranscriptionFields(string? language, IReadOnlyDictionary<string, JsonElement>? options)
    {
        var fields = Read(Id, options, TranscriptionControls);
        if (!string.IsNullOrWhiteSpace(language)) NativeVideoMedia.Default(fields, "language", language);
        return fields;
    }

    private async Task<TranscriptionResponse> TranscribeCoreAsync(string model, HttpContent content, string? source,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var upload = content;
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Unknown VoiceMaker transcription model.");
        var key = Key();
        using var client = clients.CreateClient(Id);
        using var response = await SendAsync(client, HttpMethod.Post, "transcribe", content, "Bearer", key, headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var result = await WaitForJobAsync(client, raw, "transcribe", "job_id", key, headers, ct);
        var safe = SafeResult(result, key, source);
        return new() { Text = String(result, "text") ?? throw new JsonException("VoiceMaker returned no transcript."),
            Language = String(result, "detected_language") ?? String(result, "language"), DurationInSeconds = Number(result, "duration_seconds"),
            Segments = Array(Property(result, "segments")).Select(segment => new TranscriptionSegment
                { Text = String(segment, "text") ?? "", StartSecond = Number(segment, "start") ?? 0, EndSecond = Number(segment, "end") ?? 0 }).ToList(),
            ProviderMetadata = Metadata(Id, safe), Response = new() { ModelId = model, Timestamp = DateTime.UtcNow, Body = safe,
                Headers = NativeHttp.SafeResponseMetadataHeaders(response) } };
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Model != Animate) throw new ProviderRequestException("Unknown VoiceMaker video model.");
        var body = ReadScoped(Id, request.ProviderOptions, VideoControls);
        var references = request.InputReferences?.ToArray() ?? [];
        var image = request.Image ?? references.FirstOrDefault(file => NativeVideoMedia.Family(file) == "image");
        var audio = references.FirstOrDefault(file => NativeVideoMedia.Family(file) == "audio");
        Set(body, "image_url", RequireUrl(StringOption(body, "image_url") ?? (image is null ? null : NativeVideoMedia.Input(image, "image", false)), "image_url"));
        Set(body, "audio_url", RequireUrl(StringOption(body, "audio_url") ?? (audio is null ? null : NativeVideoMedia.Input(audio, "audio", false)), "audio_url"));
        var key = Key();
        using var client = clients.CreateClient(Id);
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "animate/generate", body, Bearer(key), headers, Json, ct);
        var id = String(raw, "job_id");
        if (!NativeVideoMedia.ValidId(id)) throw new JsonException("VoiceMaker returned no valid animation job ID.");
        return new() { Operation = id!, ProviderMetadata = Metadata(Id, SafeResult(raw, key)),
            Response = new() { ModelId = Animate, Timestamp = DateTime.UtcNow,
                Headers = NativeHttp.SafeResponseMetadataHeaders(upstream).Where(header => header.Value is not null).ToDictionary(header => header.Key, header => header.Value!) } };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!NativeVideoMedia.ValidId(operation)) throw new ProviderRequestException("Invalid VoiceMaker animation job ID.");
        var key = Key();
        using var client = clients.CreateClient(Id);
        using var response = await SendAsync(client, HttpMethod.Get, "animate/" + Uri.EscapeDataString(operation), null, "Bearer", key, headers, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var url = String(body, "video_url");
        var metadata = Metadata(Id, SafeResult(body, key, url));
        var info = new HeaderResponseData { ModelId = Animate, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(response) };
        switch (String(body, "status"))
        {
            case "queued": case "processing": return new VideoOperationPendingResult { Response = info, ProviderMetadata = metadata };
            case "failed": return new VideoOperationErrorResult { Response = info, ProviderMetadata = metadata,
                Error = NativeVideoMedia.Failure(body, key, "VoiceMaker animation failed.") };
            case "completed":
                if (url is null) throw new JsonException("VoiceMaker returned no animation URL.");
                using (var delivery = clients.CreateClient(Assets))
                {
                    var result = await NativeVideoMedia.DownloadAsync(delivery, url, String(body, "output_format"), ct);
                    result.Response = info;
                    result.ProviderMetadata = metadata;
                    return result;
                }
            default: throw new JsonException("VoiceMaker returned an unknown animation status.");
        }
    }

    private static string RequireUrl(string? value, string field)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0
            ? value! : throw new ProviderRequestException($"VoiceMaker requires a public URL for {field}.", 422);
}
