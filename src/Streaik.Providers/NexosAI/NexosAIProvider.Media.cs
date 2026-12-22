using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class NexosAIProvider : IImageProvider, IStreamingImagesProvider, IStreamingSpeechProvider, ITranscriptionProvider,
    IStreamingTranscriptionProvider
{
    private static readonly HashSet<string> ImageOverrides = new(StringComparer.Ordinal) { "quality", "style", "output_format" };
    private static readonly HashSet<string> SpeechOverrides = new(StringComparer.Ordinal) { "voice", "speed", "response_format" };
    private static readonly HashSet<string> TranscriptionControls = new(StringComparer.OrdinalIgnoreCase) { "model", "audio", "file", "stream" };

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.N is < 1 or > 10) throw new ProviderRequestException("NexosAI image count must be between 1 and 10.");
        using var client = CreateClient();
        using var delivery = CreateClient(Assets);
        return await CompatibleImageGeneration.GenerateInlineByDefaultAsync(client, delivery, Id, ApiKey(), request, headers, ct,
            scopedOverrides: ImageOverrides);
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), false, ct);

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("NexosAI does not support image edits.", 422);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("NexosAI does not support image edits.", 422);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input) || request.Input.Length > 4096)
            throw new ProviderRequestException("NexosAI speech input must contain between 1 and 4096 characters.");
        var body = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true, scopedOverrides: SpeechOverrides);
        if (string.IsNullOrWhiteSpace(StringField(body, "voice"))) throw new ProviderRequestException("NexosAI speech requires a voice.");
        if (body.TryGetValue("speed", out var speed) && speed.ValueKind != JsonValueKind.Null
            && (speed.ValueKind != JsonValueKind.Number || !speed.TryGetDouble(out var rate) || rate is < 0.25 or > 4))
            throw new ProviderRequestException("NexosAI speech speed must be between 0.25 and 4.");
        var format = StringField(body, "response_format") ?? "mp3";
        NativeMediaOptions.Set(body, "response_format", format);
        foreach (var name in body.Keys.Where(name => name.Equals("stream_format", StringComparison.OrdinalIgnoreCase)
            || name.Equals("stream", StringComparison.OrdinalIgnoreCase)).ToArray()) body.Remove(name);

        var key = ApiKey();
        using var client = CreateClient();
        using var content = JsonContent.Create(body, options: Json);
        using var upstream = await SendAsync(client, HttpMethod.Post, "audio/speech", content, "Bearer", key, headers, ct);
        if (upstream.Content.Headers.ContentType is null)
            upstream.Content.Headers.ContentType = new MediaTypeHeaderValue(format switch
            {
                "opus" or "aac" or "flac" or "wav" or "pcm" => "audio/" + format,
                _ => "audio/mpeg"
            });
        if (upstream.Content.Headers.ContentLength == 0) throw new IOException("NexosAI returned empty audio.");
        return HttpSpeechAudio.Take(upstream, Id, HttpSpeechAudio.Headers(upstream, key), format);
    }

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct); // The gateway frames the binary audio; there is no upstream speech SSE.

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => TranscribeUploadAsync(model, audio, mediaType, fileName, language, options, null, headers, ct);

    internal async Task<TranscriptionResponse> TranscribeUploadAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, string? format,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = NativeMediaOptions.Read(Id, options, TranscriptionControls, legacyMetadata: true);
        NativeMediaOptions.Set(fields, "model", model);
        if (!string.IsNullOrWhiteSpace(language)) NativeMediaOptions.Set(fields, "language", language);
        NativeMediaOptions.Set(fields, "response_format", format ?? StringField(fields, "response_format") ?? "verbose_json");
        using var form = new MultipartFormDataContent();
        foreach (var (name, value) in fields)
        {
            if (name is "timestamp_granularities" or "timestamp_granularities[]")
            {
                var values = value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToArray() : [value];
                foreach (var entry in values)
                {
                    if (entry.ValueKind != JsonValueKind.String) throw new ProviderRequestException("Timestamp granularities must be strings.");
                    form.Add(new StringContent(entry.GetString()!), "timestamp_granularities[]");
                }
            }
            else if (value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
        }
        AddFile(form, "file", audio, mediaType, fileName);
        var key = ApiKey();
        using var client = CreateClient();
        using var upstream = await SendAsync(client, HttpMethod.Post, "audio/transcriptions", form, "Bearer", key, headers, ct);
        var raw = upstream.Content.Headers.ContentType?.MediaType == "text/plain"
            ? JsonSerializer.SerializeToElement(new { text = await upstream.Content.ReadAsStringAsync(ct) })
            : await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        if (raw.ValueKind == JsonValueKind.String) raw = JsonSerializer.SerializeToElement(new { text = raw.GetString() });
        raw = NativeMediaOptions.SafeResult(raw, key);
        var responseHeaders = HttpSpeechAudio.Headers(upstream, key);
        return new()
        {
            Text = String(raw, "text") ?? throw new JsonException("NexosAI returned no transcript."),
            Language = String(raw, "language") ?? language, DurationInSeconds = Number(raw, "duration"),
            Segments = Array(Property(raw, "segments")).Where(item => Number(item, "start") is not null && Number(item, "end") is not null)
                .Select(item => new TranscriptionSegment { Text = String(item, "text") ?? "", StartSecond = Number(item, "start")!.Value,
                    EndSecond = Number(item, "end")!.Value }).ToArray(),
            ProviderMetadata = HttpFileTranscription.Metadata(Id, raw, responseHeaders),
            Response = new() { ModelId = String(raw, "model") ?? model, Body = raw, Headers = responseHeaders, Timestamp = DateTime.UtcNow }
        };
    }

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => HttpFileTranscription.StreamAsync(this, request, headers, ct);

    private static string? StringField(IReadOnlyDictionary<string, JsonElement> body, string field)
        => body.GetValueOrDefault(field) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static double? Number(JsonElement item, string field)
        => Property(item, field) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var number) ? number : null;
}
