using System.Buffers.Text;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.Core.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Blade;

internal sealed partial class BladeProvider : IStreamingSpeechProvider, ITranscriptionProvider, INativeAudioTranscriptionProvider,
    IStreamingTranscriptionProvider, IVideoProvider
{
    private const int AudioLimit = 25 * 1024 * 1024;
    private const int VideoLimit = 32 * 1024 * 1024;
    private const string VideoPath = "video/generations";
    private const string VideoOperationPrefix = "blade1_";
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase) { "model", "input", "stream", "stream_format" };
    private static readonly HashSet<string> VideoControls = new(StringComparer.OrdinalIgnoreCase) { "model", "prompt", "stream" };
    private readonly CompatibleTranscriptionEndpoints transcription = new(clients, credentials, Id, path: "audio/transcriptions",
        includeResponseMetadata: true, batchResponseFormat: null, sanitizeResponseMetadata: true);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input) || request.Input.Length > 4096)
            throw new ProviderRequestException("Blade speech requires between 1 and 4,096 characters.");
        var body = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechControls);
        NativeMediaOptions.Set(body, "model", request.Model);
        NativeMediaOptions.Set(body, "input", request.Input);
        if (!body.ContainsKey("voice")) NativeMediaOptions.Set(body, "voice", request.Voice ?? "tara");
        if (!body.ContainsKey("response_format") && request.ResponseFormat is { } format) NativeMediaOptions.Set(body, "response_format", format);
        if (!body.ContainsKey("instructions") && request.Instructions is { } instructions) NativeMediaOptions.Set(body, "instructions", instructions);
        if (!body.ContainsKey("speed") && request.Speed is { } speed) NativeMediaOptions.Set(body, "speed", speed);
        using var client = CreateClient();
        using var response = await MediaHttp.SendAsync(client, HttpMethod.Post, "audio/speech", JsonContent.Create(body, options: Json),
            "Bearer", ApiKey(), headers, ct);
        var audio = response.Content;
        audio.Headers.ContentType ??= new("audio/wav");
        var result = new SpeechProviderResponse(audio, NativeMediaOptions.Metadata(Id,
            new { contentType = audio.Headers.ContentType.ToString(), contentLength = audio.Headers.ContentLength,
                headers = NativeHttp.SafeResponseMetadataHeaders(response) }));
        response.Content = null; // Transfer ownership to the gateway, which can stream the body without buffering.
        return result;
    }

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Files.GetFile("file")?.Length > AudioLimit) throw new ProviderRequestException("Blade transcription files cannot exceed 25 MB.", 413);
        return transcription.NativeAsync(model, request, headers, ct, emulateStreaming: true);
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (mime, ext) = AudioFormat(mediaType);
        if (audio.CanSeek && audio.Length - audio.Position > AudioLimit)
            throw new ProviderRequestException("Blade transcription files cannot exceed 25 MB.", 413);
        return await transcription.TranscribeAsync(model, audio, mime, $"audio.{ext}", language, options, headers, ct);
    }

    public async IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var (mime, ext) = AudioFormat(request.InputAudioFormat.Type);
        var encoded = request.Audio;
        if (encoded.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && encoded.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase) is > 5 and var marker)
        {
            (mime, ext) = AudioFormat(encoded[5..marker]);
            encoded = encoded[(marker + ";base64,".Length)..];
        }
        if (encoded.Length > ((AudioLimit + 2) / 3) * 4) throw new ProviderRequestException("Blade transcription files cannot exceed 25 MB.", 413);
        byte[] bytes;
        try { bytes = Convert.FromBase64String(encoded); }
        catch (FormatException) { throw new ProviderRequestException("Invalid base64 audio."); }
        if (bytes.Length is 0 or > AudioLimit) throw new ProviderRequestException("Invalid Blade transcription audio length.", 413);
        await using var audio = new MemoryStream(bytes, writable: false);
        var result = await TranscribeAsync(request.Model, audio, mime, $"audio.{ext}", null,
            request.ProviderOptions?.TryGetValue(Id, out var native) == true ? new Dictionary<string, JsonElement> { [Id] = native } : null,
            headers, ct);
        yield return new TranscriptionStreamStartPart { Warnings = request.InputAudioFormat.Rate is null ? []
            : [new { type = "unsupported", feature = "inputAudioFormat.rate" }] };
        yield return new TranscriptionResponseMetadataPart { ModelId = request.Model, Timestamp = result.Response!.Timestamp,
            Body = result.Response.Body, Headers = result.Response.Headers };
        if (request.IncludeRawChunks == true) yield return new TranscriptionRawPart { RawValue = result.Response.Body };
        var i = 0;
        foreach (var segment in result.Segments)
        {
            ct.ThrowIfCancellationRequested();
            yield return new TranscriptionFinalPart { Id = $"segment_{i++}", Text = segment.Text,
                StartSecond = segment.StartSecond, EndSecond = segment.EndSecond };
        }
        if (result.Text.Length > 0) yield return new TranscriptionDeltaPart { Delta = result.Text, ProviderMetadata = result.ProviderMetadata };
        yield return new TranscriptionFinishPart { Text = result.Text, Segments = result.Segments, Language = result.Language,
            DurationInSeconds = result.DurationInSeconds, ProviderMetadata = result.ProviderMetadata };
    }

    private static (string Mime, string Ext) AudioFormat(string format) => format.Split(';', 2)[0].Trim().ToLowerInvariant() switch
    {
        "wav" or "wave" or "audio/wav" or "audio/x-wav" or "audio/wave" => ("audio/wav", "wav"),
        "mp3" or "mpeg" or "audio/mpeg" or "audio/mp3" => ("audio/mpeg", "mp3"),
        "m4a" or "mp4" or "audio/m4a" or "audio/x-m4a" or "audio/mp4" => ("audio/mp4", "m4a"),
        "flac" or "audio/flac" or "audio/x-flac" => ("audio/flac", "flac"),
        "ogg" or "opus" or "audio/ogg" or "audio/opus" => ("audio/ogg", "ogg"),
        _ => throw new ProviderRequestException("Blade requires WAV, MP3, M4A, FLAC or OGG audio.", 415)
    };

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt) || request.Prompt.Length > 2000)
            throw new ProviderRequestException("Blade video requires a prompt of 1 to 2,000 characters.");
        var body = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, VideoControls);
        NativeMediaOptions.Set(body, "model", request.Model);
        NativeMediaOptions.Set(body, "prompt", request.Prompt);
        if (request.Fps is { } fps) body.TryAdd("fps", JsonSerializer.SerializeToElement(fps));
        if (request.Seed is { } seed) body.TryAdd("seed", JsonSerializer.SerializeToElement(seed));
        var key = ApiKey();
        var (raw, responseHeaders) = await VideoJsonAsync(HttpMethod.Post, VideoPath, body, key, headers, ct);
        var job = String(raw, "id") ?? throw new JsonException("Blade video response did not contain a job id.");
        _ = BladeNativeClient.JobSegment(job);
        return new() { Operation = VideoOperationPrefix + Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new VideoJob(job, request.Model), Json)),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeResult(raw, key)), Response = VideoResponse(request.Model, responseHeaders) };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!operation.StartsWith(VideoOperationPrefix, StringComparison.Ordinal) || operation.Length > 4096)
            throw new ProviderRequestException("Invalid Blade video operation.");
        VideoJob job;
        try { job = JsonSerializer.Deserialize<VideoJob>(Base64Url.DecodeFromChars(operation.AsSpan(VideoOperationPrefix.Length)), Json) ?? throw new JsonException(); }
        catch (Exception ex) when (ex is FormatException or JsonException) { throw new ProviderRequestException("Invalid Blade video operation."); }
        if (string.IsNullOrWhiteSpace(job.Model)) throw new ProviderRequestException("Invalid Blade video operation model.");
        var key = ApiKey();
        var (raw, responseHeaders) = await VideoJsonAsync(HttpMethod.Get, $"{VideoPath}/{BladeNativeClient.JobSegment(job.JobId)}", null, key, headers, ct);
        var url = VideoUrl(raw);
        var safe = NativeMediaOptions.SafeResult(raw, key, url);
        var metadata = NativeMediaOptions.Metadata(Id, safe);
        var response = VideoResponse(job.Model, responseHeaders);
        var status = (String(raw, "status") ?? String(raw, "state"))?.ToLowerInvariant();
        if (status is "queued" or "pending" or "processing" or "running" or "in_progress")
            return new VideoOperationPendingResult { ProviderMetadata = metadata, Response = response };
        var completed = status is "completed" or "succeeded" or "success";
        if (!completed || url is null)
            return new VideoOperationErrorResult { ProviderMetadata = metadata, Response = response,
                Error = String(safe, "error") ?? (completed
                    ? "Blade video completed without an asset URL." : $"Blade video ended with status '{String(safe, "status") ?? String(safe, "state") ?? "unknown"}'.") };
        using var delivery = CreateClient(Delivery);
        var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url, "video/mp4", VideoLimit, ct);
        return new VideoOperationCompletedResult { ProviderMetadata = metadata, Response = response,
            Videos = [new() { Type = "base64", MediaType = mime, Data = data }] };
    }

    private async Task<(JsonElement, Dictionary<string, string>)> VideoJsonAsync(HttpMethod method, string path, object? body, string key,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        using var response = await MediaHttp.SendAsync(client, method, path, body is null ? null : JsonContent.Create(body, options: Json), "Bearer", key, headers, ct);
        return (await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), NativeHttp.SafeResponseMetadataHeaders(response));
    }

    private static HeaderResponseData VideoResponse(string model, Dictionary<string, string> headers)
        => new() { ModelId = $"{Id}/{model}", Timestamp = DateTime.UtcNow, Headers = headers };

    private static string? VideoUrl(JsonElement raw)
        => raw.ValueKind == JsonValueKind.Array ? Array(raw).Select(VideoUrl).FirstOrDefault(url => url is not null)
            : new[] { "video_url", "download_url", "url", "output_url" }.Select(name => String(raw, name)).FirstOrDefault(url => !string.IsNullOrWhiteSpace(url))
                ?? (raw.ValueKind == JsonValueKind.Object ? new[] { "output", "outputs", "result", "video", "data" }
                    .Select(name => VideoUrl(Property(raw, name))).FirstOrDefault(url => url is not null) : null);

    private sealed record VideoJob(string JobId, string Model);
}
