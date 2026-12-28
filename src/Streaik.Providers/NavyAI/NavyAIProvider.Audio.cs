using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class NavyAIProvider
{
    protected override bool AdaptBatchTranscriptToStream => true;

    protected override void PrepareSpeech(AudioSpeechRequest request, Dictionary<string, JsonElement> body)
    {
        if (string.IsNullOrWhiteSpace(NativeMediaOptions.StringOption(body, "voice")))
            throw new ProviderRequestException("NavyAI speech requires a voice.");
        foreach (var name in body.Keys.Where(name => name.Equals("stream", StringComparison.OrdinalIgnoreCase)
            || name.Equals("streaming", StringComparison.OrdinalIgnoreCase)).ToArray()) body.Remove(name);
        NativeVideoMedia.Default(body, "response_format", "mp3");
    }

    public override async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var response = await base.SpeakAsync(request, headers, ct);
        var key = ApiKey();
        var safeHeaders = SafeHeaders(response, key);
        var content = response.Content;
        var mime = content.Headers.ContentType?.MediaType;
        if (mime?.Contains("json", StringComparison.OrdinalIgnoreCase) == true)
        {
            var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
            var value = String(raw, "audio_base64") ?? String(raw, "audio");
            if (string.IsNullOrWhiteSpace(value)) throw new JsonException("NavyAI speech returned no audio.");
            var encoded = StripDataUrl(value, "audio", out var declaredMime);
            var safe = NativeMediaOptions.SafeMediaResult(raw, key, [value]);
            content = new ByteArrayContent(DecodeInline(encoded, 25 * 1024 * 1024));
            content.Headers.ContentType = new(declaredMime ?? "audio/mpeg");
            return new SpeechProviderResponse(content, NativeMediaOptions.Metadata(Id, safe)) { ResponseBody = safe, ResponseHeaders = safeHeaders };
        }
        if (mime is null or "application/octet-stream")
        {
            var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, new HashSet<string>(), legacyMetadata: true);
            content.Headers.ContentType = new(SpeechWire.Format(request.ResponseFormat ?? NativeMediaOptions.StringOption(options, "response_format")) switch
            {
                "mp3" => "audio/mpeg", "wav" => "audio/wav", "aac" => "audio/aac", "opus" => "audio/opus",
                "flac" => "audio/flac", "pcm" => "audio/pcm", _ => "application/octet-stream"
            });
        }
        var result = new SpeechProviderResponse(content, NativeMediaOptions.Metadata(Id, new
        { contentType = content.Headers.ContentType?.MediaType, contentLength = content.Headers.ContentLength, headers = safeHeaders }))
        { ResponseHeaders = safeHeaders };
        response.Content = null;
        return result;
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeechWire.CompletedAsync(token => SpeakAsync(request, headers, token), ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("NavyAI supports completed speech and OpenAI speech SSE only.", 422);

    // Both streaming contracts frame the completed upstream transcription; no streaming flag goes upstream.
    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => Transcriptions.StreamAsync(request, headers, ct, emulateStreaming: true);
}
