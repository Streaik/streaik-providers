using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class AppNZProvider
{
    private const int MediaLimit = 25 * 1024 * 1024;
    private static readonly HashSet<string> SoundControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "prompt", "stream", "stream_format", "file" };

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true);
        payload.Remove("stream");
        payload.Remove("partial_images");
        NativeMediaOptions.Set(payload, "response_format", request.Stream == true ? "b64_json" : request.ResponseFormat ?? "b64_json");
        var key = ApiKey();
        using var client = CreateClient();
        var raw = await SendJsonAsync(client, key, HttpMethod.Post, "v1/images/generations", payload, headers, ct);
        var result = CompatibleImageGeneration.ReadResult(raw, Id, request.OutputFormat ?? "png", wrapProviderMetadata: true);
        if (request.ResponseFormat != "url" || request.Stream == true)
        {
            using var delivery = CreateClient(Assets);
            await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
        }
        return result;
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw UnsupportedImageEdit();

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        request.Stream = true;
        var result = await GenerateImageAsync(request, headers, ct);
        foreach (var item in result.Data ?? [])
        {
            ct.ThrowIfCancellationRequested();
            yield return NativeMediaOptions.CompletedImage(new OpenAIImagesResponse { Data = [item], OutputFormat = result.OutputFormat,
                Created = result.Created, Usage = result.Usage, Quality = result.Quality ?? request.Quality, Size = result.Size ?? request.Size,
                Background = result.Background, AdditionalProperties = result.AdditionalProperties }, edit: false);
        }
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw UnsupportedImageEdit();

    private static ProviderRequestException UnsupportedImageEdit() => new("AppNZ does not expose image editing.", 422);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("AppNZ requires audio input text.");
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, SoundControls);
        var kind = TakeKind(options) ?? AudioKind(request.Model);
        var key = ApiKey();
        if (kind is not null)
        {
            var endpoint = kind switch
            {
                "music" => "v1/music/generations", "sfx" => "v1/audio/generations",
                _ => throw new ProviderRequestException("AppNZ audio generationType must be music or sfx.", 422)
            };
            NativeMediaOptions.Set(options, "model", request.Model);
            NativeMediaOptions.Set(options, "prompt", request.Input);
            return await GenerateSoundAsync(key, endpoint, options, headers, ct);
        }

        var payload = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true);
        payload.Remove("stream_format"); // The gateway frames binary audio for SSE clients.
        payload.Remove("stream");
        using var client = CreateClient();
        return await SendAsync(client, HttpMethod.Post, "v1/audio/speech", JsonContent.Create(payload, options: Json), "Bearer", key, headers, ct);
    }

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    private async Task<HttpResponseMessage> GenerateSoundAsync(string key, string endpoint, Dictionary<string, JsonElement> payload,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var monitoring = CancellationTokenSource.CreateLinkedTokenSource(ct);
        monitoring.CancelAfter(TimeSpan.FromMinutes(30));
        using var client = CreateClient();
        var raw = await SendJsonAsync(client, key, HttpMethod.Post, endpoint, payload, headers, monitoring.Token);
        var url = MediaUrl(raw, "audio");
        if (url is null && !JobTerminal(raw))
        {
            var id = JobId(raw);
            if (!ValidReference(id)) throw new JsonException("AppNZ returned no audio URL or valid job ID.");
            var path = endpoint + "/" + Uri.EscapeDataString(id!);
            do
            {
                await Task.Delay(TimeSpan.FromMilliseconds(2500), monitoring.Token);
                raw = await SendJsonAsync(client, key, HttpMethod.Get, path, null, headers, monitoring.Token);
                if (JobId(raw) is { } returned && returned != id) throw new JsonException("AppNZ returned a different audio job.");
                url = MediaUrl(raw, "audio");
            } while (url is null && !JobTerminal(raw));
        }
        if (JobFailed(raw)) throw new IOException("AppNZ audio generation failed.");
        if (url is null) throw new JsonException("AppNZ audio generation returned no downloadable audio.");
        var (data, mime) = await DownloadAsync(url, "audio", monitoring.Token);
        var content = new ByteArrayContent(Convert.FromBase64String(data));
        content.Headers.ContentType = new(mime);
        return new SpeechProviderResponse(content, MediaMetadata(raw, key, url));
    }

    private static string? AudioKind(string model) => model.Contains("music", StringComparison.OrdinalIgnoreCase) ? "music"
        : model.Contains("sound-effects", StringComparison.OrdinalIgnoreCase) ? "sfx" : null;

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcription.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcription.NativeAsync(model, request, headers, ct);

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => transcription.StreamAsync(request, headers, ct);

    private async Task<(string Data, string Mime)> DownloadAsync(string url, string kind, CancellationToken ct)
    {
        using var delivery = CreateClient(Assets);
        var uri = PublicMediaDelivery.RequirePublicHttpsUri(url);
        var fallback = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() switch
        {
            ".webm" => "video/webm", ".mov" => "video/quicktime", ".mp4" when kind == "video" => "video/mp4",
            ".wav" => "audio/wav", ".ogg" => "audio/ogg", ".m4a" or ".mp4" => "audio/mp4", ".flac" => "audio/flac",
            ".opus" => "audio/opus", ".mp3" => "audio/mpeg", _ => kind == "audio" ? "audio/mpeg" : "video/mp4"
        };
        if (!fallback.StartsWith(kind + "/", StringComparison.Ordinal)) throw new IOException("Unexpected AppNZ media type.");
        return await PublicMediaDelivery.DownloadAsync(delivery, url, fallback, MediaLimit, ct);
    }

    private static string? TakeKind(Dictionary<string, JsonElement> options)
    {
        string? result = null;
        foreach (var field in options.Keys.Where(key => key.Equals("generationType", StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            var kind = options[field];
            if (kind.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(kind.GetString()))
                throw new ProviderRequestException("AppNZ generationType must be a nonempty string.");
            result = kind.GetString()!.ToLowerInvariant();
            options.Remove(field);
        }
        return result;
    }

    private static Dictionary<string, JsonElement> MediaMetadata(JsonElement raw, string key, string? url)
        => RawMetadata(NativeMediaOptions.SafeResult(raw, key, url));

    private static JsonElement Prediction(JsonElement raw) => Property(raw, "prediction") is { ValueKind: JsonValueKind.Object } prediction ? prediction : raw;
    private static string? JobId(JsonElement raw) => String(Prediction(raw), "id") ?? String(raw, "id") ?? String(raw, "request_id");
    private static string? JobStatus(JsonElement raw) => String(Prediction(raw), "status")?.ToLowerInvariant();
    private static bool JobFailed(JsonElement raw) => JobStatus(raw) is "failed" or "expired" or "cancelled" or "canceled";
    private static bool JobTerminal(JsonElement raw) => JobFailed(raw) || JobStatus(raw) is "completed" or "succeeded";

    private static string? MediaUrl(JsonElement raw, string kind)
    {
        var root = Prediction(raw);
        var url = String(root, kind + "_url") ?? String(root, "url") ?? String(Property(root, kind), "url");
        if (url is not null) return url;
        foreach (var name in new[] { "output", "result", "data", "videos", "audio" })
            if (FindOutputUrl(Property(root, name), kind) is { } output) return output;
        return null;
    }

    private static string? FindOutputUrl(JsonElement item, string kind)
    {
        if (item.ValueKind == JsonValueKind.String)
            return Uri.TryCreate(item.GetString(), UriKind.Absolute, out var uri) && uri.Scheme == "https" ? item.GetString() : null;
        if (item.ValueKind == JsonValueKind.Array)
        {
            foreach (var element in item.EnumerateArray())
                if (FindOutputUrl(element, kind) is { } output) return output;
        }
        else if (item.ValueKind == JsonValueKind.Object)
        {
            if ((String(item, kind + "_url") ?? String(item, "url")) is { } direct) return direct;
            foreach (var name in new[] { kind, "output", "result", "data" })
                if (FindOutputUrl(Property(item, name), kind) is { } output) return output;
        }
        return null;
    }
}
