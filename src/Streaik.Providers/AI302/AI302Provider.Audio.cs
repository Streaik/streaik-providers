using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class AI302Provider
{
    private static readonly HashSet<string> SpeechFields = new(StringComparer.OrdinalIgnoreCase) { "model", "input", "stream", "key" };
    private readonly CompatibleTranscriptionEndpoints _transcription = new(clients, credentials, Id, "302/v1/audio/transcriptions", includeResponseMetadata: true);

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcription.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcription.NativeAsync(model, request, headers, ct, emulateStreaming: true, bracketArrays: true);

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, false, ct);

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, true, ct);

    private async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers,
        bool gatewayFramesAudio, CancellationToken ct)
    {
        var key = ApiKey();
        var body = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechFields);
        var options = JsonSerializer.SerializeToElement(body, Json);
        var voice = request.Voice ?? String(options, "voice");
        if (string.IsNullOrWhiteSpace(voice)) throw new ProviderRequestException("302.AI speech requires a voice.");
        var format = (request.ResponseFormat ?? String(options, "response_format") ?? "mp3").Trim().ToLowerInvariant();
        NativeMediaOptions.Set(body, "voice", voice.Trim());
        NativeMediaOptions.Set(body, "response_format", format);
        NativeMediaOptions.Set(body, "model", request.Model);
        NativeMediaOptions.Set(body, "input", request.Input);
        if (request.Speed is { } speed) NativeMediaOptions.Set(body, "speed", speed);
        if (request.Instructions is { } text) NativeMediaOptions.Set(body, "instructions", text);
        if (request.StreamFormat is { } stream && !gatewayFramesAudio) NativeMediaOptions.Set(body, "stream_format", stream);
        if (gatewayFramesAudio)
            foreach (var name in body.Keys.Where(name => name.Equals("stream_format", StringComparison.OrdinalIgnoreCase)).ToArray()) body.Remove(name);

        using var client = CreateClient();
        var response = await SendAsync(client, HttpMethod.Post, "302/audio/speech", JsonContent.Create(body, options: Json), "Bearer", key, headers, ct);
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (mediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) != true)
        {
            if (mediaType is null or "application/octet-stream") response.Content.Headers.ContentType = new MediaTypeHeaderValue(AudioMime(format));
            return response;
        }
        using (response)
        {
            var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
            if (String(raw, "audio_url") is not { Length: > 0 } url) throw new JsonException("302.AI speech did not return an audio URL.");
            using var assets = CreateClient(Assets);
            var (data, mime) = await PublicMediaDelivery.DownloadAsync(assets, url, AudioMime(String(raw, "format") ?? format), 32 * 1024 * 1024, ct);
            if (data.Length == 0 || !(mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) || mime == "application/octet-stream"))
                throw new IOException("302.AI returned no usable audio.");
            var content = new ByteArrayContent(Convert.FromBase64String(data));
            content.Headers.ContentType = new MediaTypeHeaderValue(mime);
            return new SpeechProviderResponse(content, Metadata(raw, key));
        }
    }

    private static string AudioMime(string format) => format switch
    {
        "mp3" => "audio/mpeg", "wav" => "audio/wav", "ogg" or "opus" => "audio/ogg", "aac" => "audio/aac",
        "flac" => "audio/flac", "m4a" => "audio/mp4", _ => "application/octet-stream"
    };
}
