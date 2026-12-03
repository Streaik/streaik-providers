using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class AimlProvider
{
    private const int AudioLimit = 25 * 1024 * 1024;

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("AIML requires speech input.");
        var native = Native(request.AdditionalProperties, "model", "input", "text", "stream", "stream_format");
        Set(native, "model", request.Model);
        Set(native, "text", request.Input);
        if (!string.IsNullOrWhiteSpace(request.Voice)) Set(native, "voice", request.Voice.Trim());
        string[] formatFields = ["response_format", "output_format", "format"];
        if (!string.IsNullOrWhiteSpace(request.ResponseFormat))
        {
            var existing = formatFields.Where(format => native.Keys.Any(key => key.Equals(format, StringComparison.OrdinalIgnoreCase))).ToArray();
            foreach (var format in existing.Length == 0 ? ["format"] : existing) Set(native, format, request.ResponseFormat.Trim());
        }

        var key = ApiKey();
        using var client = CreateClient();
        var response = await SendAsync(client, HttpMethod.Post, "v1/tts", JsonContent.Create(native, options: Json), "Bearer", key, headers, ct);
        if (response.Content.Headers.ContentType?.MediaType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true)
            return response;

        using (response)
        {
            var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
            var audio = Property(raw, "audio");
            var url = (audio.ValueKind == JsonValueKind.String ? audio.GetString() : String(audio, "url")) ?? String(raw, "url");
            if (string.IsNullOrWhiteSpace(url)) throw new JsonException("AIML did not return audio.");
            var uri = PublicMediaDelivery.RequirePublicHttpsUri(url);
            var format = String(audio, "format") ?? Path.GetExtension(uri.AbsolutePath).TrimStart('.');
            if (format.Length == 0)
                format = formatFields.Select(field => native.TryGetValue(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null)
                    .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "mp3";
            var fallbackMime = format.ToLowerInvariant().Split('_')[0] switch
            {
                "wav" => "audio/wav", "ogg" or "opus" => "audio/ogg", "flac" => "audio/flac", "aac" => "audio/aac",
                "mp4" or "m4a" => "audio/mp4", "pcm" or "linear16" or "mulaw" or "alaw" => "audio/pcm", _ => "audio/mpeg"
            };
            var (data, mime) = await DownloadAsync(url, fallbackMime, AudioLimit, ct);
            var content = new ByteArrayContent(Convert.FromBase64String(data));
            content.Headers.ContentType = MediaTypeHeaderValue.Parse(mime);
            return new SpeechProviderResponse(content, MediaMetadata(SafeBody(raw, key, [url])));
        }
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var native = Native(options, "audio", "file", "model", "response_format", "stream", "timestamp_granularities", "timestamp_granularities[]");
        using var form = new MultipartFormDataContent();
        AddFile(form, "audio", audio, mediaType, fileName);
        AddFields(form, ToObject(native));
        form.Add(new StringContent(model), "model");

        var key = ApiKey();
        using var client = CreateClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        var token = timeout.Token;
        try
        {
            var created = await JsonAsync<JsonElement>(client, HttpMethod.Post, "v1/stt/create", form, "Bearer", key, headers, token);
            var generationId = String(created, "generation_id");
            if (string.IsNullOrWhiteSpace(generationId) || generationId is "." or "..")
                throw new JsonException("AIML STT returned no valid generation_id.");
            var endpoint = $"v1/stt/{Uri.EscapeDataString(generationId)}";
            while (true)
            {
                using var response = await SendAsync(client, HttpMethod.Get, endpoint, null, "Bearer", key, headers, token);
                var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, token);
                var status = String(raw, "status")?.ToLowerInvariant();
                if (status is "waiting" or "active" or "queued" or "pending" or "processing" or "in_progress")
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), token);
                    continue;
                }
                var result = Property(raw, "result");
                var alternative = Array(Property(Array(Property(Property(result, "results"), "channels")).FirstOrDefault(), "alternatives")).FirstOrDefault();
                if (status is "failed" or "error" or "cancelled" or "canceled") throw new IOException("AIML transcription failed.");
                var text = String(alternative, "transcript") ?? throw new JsonException("AIML did not return a transcript.");
                var safe = SafeBody(raw, key);
                return new()
                {
                    Text = text,
                    Segments = Array(Property(alternative, "words")).Select(word => new TranscriptionSegment
                    {
                        Text = String(word, "word") ?? "", StartSecond = Number(word, "start") ?? 0, EndSecond = Number(word, "end") ?? 0
                    }).ToArray(),
                    DurationInSeconds = Number(Property(result, "metadata"), "duration"), ProviderMetadata = MediaMetadata(safe),
                    Warnings = language is null ? [] : [Unsupported("language")],
                    Response = new() { ModelId = model, Timestamp = DateTime.UtcNow, Body = safe, Headers = NativeHttp.SafeResponseMetadataHeaders(response) }
                };
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new ProviderRequestException("AIML transcription timed out.", 504);
        }
    }

    private static double? Number(JsonElement body, string field)
        => Property(body, field) is { ValueKind: JsonValueKind.Number } number && number.TryGetDouble(out var value) && double.IsFinite(value) ? value : null;

    private static object Unsupported(string feature) => new { type = "unsupported", feature };
}
