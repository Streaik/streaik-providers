using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class NRouterProvider : IImageModelRoutingProvider, INativeAudioSpeechProvider,
    ITranscriptionProvider, IRawAudioTranscriptionProvider, IVideoProvider
{
    private readonly CompatibleTranscriptionEndpoints transcription = new(clients, credentials, Id, "audio/transcriptions",
        includeResponseMetadata: true, batchResponseFormat: null, translationPath: "audio/translations", sanitizeResponseMetadata: true,
        acceptPlainText: true, acceptSubtitles: true, legacyMetadata: true, billedCost: MediaCost, responseHeaders: MediaHeaders, errorCode: ErrorCode);

    internal static decimal? MediaCost(HttpResponseMessage response) => ExactCost(Telemetry(response));

    private static Dictionary<string, string> MediaHeaders(HttpResponseMessage response)
    {
        var headers = NativeHttp.SafeResponseMetadataHeaders(response);
        foreach (var (name, value) in Telemetry(response)) if (value is not null) headers[name] = value;
        return headers;
    }

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct)
        => (await ResolveAsync(model, ct)).Types().FirstOrDefault() == "image";

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("nRouter supports generation, not image editing.", 422);

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        if (body.GetValueOrDefault("stream").ValueKind == JsonValueKind.True) throw new ProviderRequestException("Expected a buffered image request.", 422);
        body.Remove("stream");
        body.TryAdd("response_format", JsonSerializer.SerializeToElement("b64_json"));
        using var client = CreateClient();
        using var content = JsonContent.Create(body, options: Json);
        using var response = await SendAsync(client, HttpMethod.Post, "images/generations", content, "Bearer", ApiKey(), headers, ct, ErrorCode);
        var raw = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), ApiKey());
        var result = CompatibleImageGeneration.ReadResult(raw, Id, request.OutputFormat ?? "png", wrapProviderMetadata: true);
        if (body["response_format"].ToString() != "url")
        {
            using var delivery = CreateClient(Assets);
            await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
        }
        var metadata = result.AdditionalProperties!["providerMetadata"].Deserialize<Dictionary<string, JsonElement>>()!;
        result.AdditionalProperties["providerMetadata"] = JsonSerializer.SerializeToElement(ReportedProviderCost.Attach(metadata, MediaCost(response)));
        return ImageProviderUsage.Capture(result, metadata[Id], MediaHeaders(response), Property(raw, "usage"));
    }

    public Task<HttpResponseMessage> SpeakNativeAsync(string model, JsonElement request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var speech = request.Deserialize<AudioSpeechRequest>(Json) ?? throw new JsonException("Missing speech request.");
        speech.Model = model;
        return SpeakAsync(speech, headers, ct);
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        using var client = CreateClient();
        using var content = JsonContent.Create(body, options: Json);
        using var response = await SendAsync(client, HttpMethod.Post, "audio/speech", content, "Bearer", ApiKey(), headers, ct, ErrorCode);
        await response.Content.LoadIntoBufferAsync(64 * 1024 * 1024, ct);
        var telemetry = Telemetry(response);
        return SpeechProviderResponse.TakeAudio(response, body, ReportedProviderCost.Attach(NativeMediaOptions.Metadata(Id, telemetry), ExactCost(telemetry)));
    }

    private async Task<string> AudioModelAsync(string model, CancellationToken ct)
    {
        if (model.EndsWith("/translate", StringComparison.Ordinal)) return model;
        var offer = await ResolveAsync(model, ct);
        return offer.Translation && !offer.Transcription ? model + "/translate" : model;
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        model = await AudioModelAsync(model, ct);
        return await transcription.TranscribeAsync(model, audio, mediaType, fileName,
            model.EndsWith("/translate", StringComparison.Ordinal) ? null : language, options, headers, ct);
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => await transcription.NativeAsync(await AudioModelAsync(model, ct), request, headers, ct, bracketArrays: true);

    private static string JobId(string? id) => !string.IsNullOrWhiteSpace(id) && id is not ("." or "..") && !id.Any(char.IsControl)
        ? id : throw new JsonException("Invalid nRouter video ID.");

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.N is not (null or 1) || request.Fps.HasValue || request.GenerateAudio.HasValue || request.Image is not null
            || request.InputReferences?.Any() == true || request.FrameImages?.Any() == true || string.IsNullOrWhiteSpace(request.Prompt))
            throw new ProviderRequestException("nRouter requires one video from a text prompt.", 422);
        var fields = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "model", "prompt" });
        NativeMediaOptions.Set(fields, "model", request.Model);
        NativeMediaOptions.Set(fields, "prompt", request.Prompt);
        if (request.Duration is { } seconds)
        {
            if (seconds is <= 0 or > int.MaxValue || seconds != Math.Truncate(seconds)) throw new ProviderRequestException("Expected whole video seconds.");
            NativeMediaOptions.Set(fields, "seconds", (int)seconds);
        }
        if (request.Resolution is { } resolution) NativeMediaOptions.Set(fields, resolution.Contains('x') ? "size" : "resolution", resolution);
        if (request.AspectRatio is { } ratio) NativeMediaOptions.Set(fields, "aspect_ratio", ratio);
        if (request.Seed is { } seed) NativeMediaOptions.Set(fields, "seed", seed);
        using var client = CreateClient();
        using var content = JsonContent.Create(fields, options: Json);
        using var response = await SendAsync(client, HttpMethod.Post, "videos", content, "Bearer", ApiKey(), headers, ct, ErrorCode);
        var raw = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), ApiKey());
        return new() { Operation = JobId(String(raw, "id")), ProviderMetadata = ReportedProviderCost.Attach(NativeMediaOptions.Metadata(Id, raw), MediaCost(response)),
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow, Headers = MediaHeaders(response) } };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var path = "videos/" + Uri.EscapeDataString(JobId(operation));
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Get, path, null, "Bearer", ApiKey(), headers, ct, ErrorCode);
        var raw = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), ApiKey());
        if (String(raw, "id") != operation) throw new JsonException("Mismatched nRouter video ID.");
        VideoOperationStatusResult result = String(raw, "status") switch
        {
            "queued" or "processing" => new VideoOperationPendingResult(),
            "failed" => new VideoOperationErrorResult { Error = String(Property(raw, "error"), "message") ?? "Video generation failed." },
            "completed" => await DownloadAsync(),
            _ => throw new JsonException("Unknown nRouter video status.")
        };
        result.ProviderMetadata = NativeMediaOptions.Metadata(Id, raw);
        result.Response = new() { ModelId = String(raw, "model")!, Timestamp = DateTime.UtcNow, Headers = MediaHeaders(response) };
        return result;

        async Task<VideoOperationCompletedResult> DownloadAsync()
        {
            using var download = await SendAsync(client, HttpMethod.Get, path + "/content", null, "Bearer", ApiKey(), headers, ct, ErrorCode);
            await using var stream = await download.Content.ReadAsStreamAsync(ct);
            var data = await BoundedBase64Async(stream, 64 * 1024 * 1024, ct);
            if (data.Length == 0 || download.Content.Headers.ContentType?.MediaType != "video/mp4") throw new IOException("Expected a nonempty MP4.");
            return new() { Videos = [new() { Type = "base64", Data = data, MediaType = "video/mp4" }] };
        }
    }
}
