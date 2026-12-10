using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Blink;

internal sealed partial class BlinkProvider
{
    private const int AudioLimit = 24 * 1024 * 1024;
    private const int VideoLimit = 64 * 1024 * 1024;
    private const string VideoPrefix = "blink_video_";
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
    { "text", "input", "model", "voice", "format", "response_format", "output_format", "stream_format", "stream", "speed", "instructions", "language" };
    private static readonly HashSet<string> VideoControls = new(StringComparer.OrdinalIgnoreCase)
    { "model", "prompt", "duration", "aspect_ratio", "image_url" };

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Blink speech requires input text.");
        var pieces = request.Model.Split('/', 2);
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Select Blink tts-1 or tts-1-hd.");
        var voice = pieces.Length == 2 ? pieces[1].Trim() : request.Voice?.Trim();
        if (voice is not null && !Voices.Contains(voice, StringComparer.OrdinalIgnoreCase)) throw new ProviderRequestException("Unsupported Blink speech voice.");
        var payload = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechControls);
        NativeMediaOptions.Set(payload, "model", pieces[0].ToLowerInvariant());
        NativeMediaOptions.Set(payload, "text", request.Input);
        if (voice is not null) NativeMediaOptions.Set(payload, "voice", voice.ToLowerInvariant());
        if (!string.IsNullOrWhiteSpace(request.ResponseFormat)) NativeMediaOptions.Set(payload, "format", request.ResponseFormat.Trim().ToLowerInvariant());
        if (request.Speed is > 0 and var speed) NativeMediaOptions.Set(payload, "speed", speed);

        var key = ApiKey();
        using var client = CreateClient();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "speech", payload, NativeHttp.Bearer(key), headers, Json, ct);
        var data = String(raw, "audio_base64") ?? String(raw, "audio");
        if (string.IsNullOrWhiteSpace(data) || data.Length > AudioLimit * 4 / 3 + 8) throw new JsonException("Blink returned invalid speech audio.");
        byte[] audio;
        try { audio = Convert.FromBase64String(data); }
        catch (FormatException ex) { throw new JsonException("Blink returned invalid base64 audio.", ex); }
        if (audio.Length is 0 or > AudioLimit) throw new JsonException("Blink returned an invalid audio size.");
        var format = (String(raw, "format") ?? request.ResponseFormat ?? "mp3").Trim().ToLowerInvariant();
        var content = new ByteArrayContent(audio);
        content.Headers.ContentType = new MediaTypeHeaderValue(format switch
        {
            "mp3" => "audio/mpeg", "opus" => "audio/opus", "aac" => "audio/aac", "flac" => "audio/flac",
            "wav" => "audio/wav", "pcm" => "audio/pcm", _ => "application/octet-stream"
        });
        var metadata = raw.EnumerateObject().Where(field => field.Name is not ("audio" or "audio_base64"))
            .ToDictionary(field => field.Name, field => field.Value);
        var result = new SpeechProviderResponse(content, NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(metadata, Json), key)));
        foreach (var (name, value) in NativeHttp.SafeResponseMetadataHeaders(upstream)) result.Headers.TryAddWithoutValidation(name, value);
        return result;
    }

    // Blink returns a completed payload; the gateway can frame the binary response when requested.
    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("Blink video requires a prompt.");
        var payload = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, VideoControls);
        NativeMediaOptions.Set(payload, "model", request.Model);
        NativeMediaOptions.Set(payload, "prompt", request.Prompt);
        if (request.Duration is > 0 and var duration) NativeMediaOptions.Set(payload, "duration", FormattableString.Invariant($"{duration}s"));
        if (!string.IsNullOrWhiteSpace(request.AspectRatio)) NativeMediaOptions.Set(payload, "aspect_ratio", request.AspectRatio);
        var warnings = new List<object>();
        Warn(request.N is > 1, "n"); Warn(request.Fps is not null, "fps"); Warn(request.Resolution is not null, "resolution");
        Warn(request.Seed is not null, "seed"); Warn(request.GenerateAudio is not null, "generateAudio");
        Warn(request.Image is not null || request.InputReferences?.Any() == true || request.FrameImages?.Any() == true, "image inputs");
        var key = ApiKey();
        using var client = CreateClient();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "video", payload, NativeHttp.Bearer(key), headers, Json, ct);
        var url = PublicMediaDelivery.RequirePublicHttpsUri(String(Property(raw, "result"), "url")).AbsoluteUri;
        var operation = VideoPrefix + Guid.NewGuid().ToString("N");
        var metadata = NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeResult(raw, key, String(Property(raw, "result"), "url")));
        // The upstream call is synchronous. Remember only the server-issued result URL, scoped to the caller's credential.
        cache.Set((Id, operation, CredentialScope(key)), new VideoResult(url, request.Model, metadata), TimeSpan.FromHours(1));
        return new() { Operation = operation, Warnings = warnings, ProviderMetadata = metadata,
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow,
                Headers = NativeHttp.SafeResponseMetadataHeaders(upstream).ToDictionary(header => header.Key, header => header.Value!) } };

        void Warn(bool unsupported, string feature) { if (unsupported) warnings.Add(new { type = "unsupported", feature }); }
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        if (!operation.StartsWith(VideoPrefix, StringComparison.Ordinal) || !Guid.TryParseExact(operation[VideoPrefix.Length..], "N", out _)
            || !cache.TryGetValue<VideoResult>((Id, operation, CredentialScope(key)), out var result) || result is null)
            throw new ProviderRequestException("Unknown or expired Blink video operation.", 404);
        var response = new HeaderResponseData { ModelId = result.Model, Timestamp = DateTime.UtcNow };
        using var assets = CreateClient(Assets);
        try
        {
            var uri = PublicMediaDelivery.RequirePublicHttpsUri(result.Url);
            var (data, mime) = await PublicMediaDelivery.DownloadAsync(assets, result.Url,
                uri.AbsolutePath.EndsWith(".webm", StringComparison.OrdinalIgnoreCase) ? "video/webm" : "video/mp4", VideoLimit, ct);
            return new VideoOperationCompletedResult { Videos = [new() { Type = "base64", Data = data, MediaType = mime }],
                ProviderMetadata = result.Metadata, Response = response };
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or JsonException)
        {
            return new VideoOperationErrorResult { Error = "Unable to download Blink video output.", ProviderMetadata = result.Metadata, Response = response };
        }
    }

    private sealed record VideoResult(string Url, string Model, Dictionary<string, JsonElement> Metadata);
}
