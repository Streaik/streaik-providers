using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class FluenceProvider
{
    private static void TranscriptFields(Dictionary<string, JsonElement> fields)
    {
        fields.Remove("stream");
        if (fields.Remove("timestamp_granularities", out var times)) fields.TryAdd("timestamp_granularities[]", times);
        if (fields.ContainsKey("timestamp_granularities[]")) fields.TryAdd("response_format", JsonSerializer.SerializeToElement("verbose_json"));
    }

    public override async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.StreamFormat is not (null or "" or "audio")) throw new ProviderRequestException("Fluence returns binary speech.", 422);
        if (request.Model.Count(c => c == '/') >= 2 && (await Catalog(ct)).FirstOrDefault(e => e.Model.Id == request.Model) is { Voice: { } voice, Parent: { } parent })
        {
            request.Model = parent;
            request.Voice = voice;
        }
        using var audio = await base.SpeakAsync(request, headers, ct);
        var metadata = ReportedProviderCost.Attach(Metadata(Id, NativeHttp.SafeResponseMetadataHeaders(audio)), HeaderCost(audio));
        return SpeechProviderResponse.TakeAudio(audio, request, metadata);
    }
    protected override void PrepareSpeech(AudioSpeechRequest request, Dictionary<string, JsonElement> body)
    {
        body.Remove("stream");
        body.Remove("language");
        if (request.Voice != null) Set(body, "voice", request.Voice);
    }
    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImagesAsync("images/generations", NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true), headers, ct);

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        if (request.ImageFiles is { Length: > 0 } files)
        {
            var images = new List<OpenAIImageReference>(request.Images ?? []);
            foreach (var file in files) images.Add(new() { ImageUrl = await CompatibleImageGeneration.DataImageAsync(file, ct) });
            Set(body, "images", images);
        }
        if (request.MaskFile is { } mask) Set(body, "mask", new { image_url = await CompatibleImageGeneration.DataImageAsync(mask, ct) });
        return await ImagesAsync("images/edits", body, headers, ct);
    }

    private async Task<OpenAIImagesResponse> ImagesAsync(string path, Dictionary<string, JsonElement> fields, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        fields.Remove("stream");
        fields.Remove("partial_images");
        using var client = CreateClient();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, path, fields, NativeHttp.Bearer(ApiKey()), headers, Json, ct);
        var body = SafeResult(raw, ApiKey());
        var result = CompatibleImageGeneration.ReadResult(body, Id, String(body, "output_format") ?? StringOption(fields, "output_format") ?? "png", true);
        var metadata = result.AdditionalProperties!["providerMetadata"].Deserialize<Dictionary<string, JsonElement>>();
        result.AdditionalProperties["providerMetadata"] = JsonSerializer.SerializeToElement(ReportedProviderCost.Attach(metadata, Cost(body, upstream)));
        if (StringOption(fields, "response_format") != "url")
        {
            using var delivery = CreateClient("fluence-delivery");
            await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
        }
        return result;
    }

    internal async Task<(List<object> Audio, Dictionary<string, JsonElement> Metadata)> MusicAsync(string model, string prompt,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = ReadScoped(Id, options, new HashSet<string> { "model", "prompt" });
        Set(fields, "model", model);
        Set(fields, "prompt", prompt);
        using var client = CreateClient();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "audio/music", fields, NativeHttp.Bearer(ApiKey()), headers, Json, ct);
        var body = SafeResult(raw, ApiKey());
        var native = ToObject(body);
        var audio = new List<object>();
        foreach (var song in native["data"]!.AsArray())
        {
            var data = song!["b64_json"]?.GetValue<string>();
            var mime = song["media_type"]?.GetValue<string>();
            if (string.IsNullOrEmpty(data) || mime?.StartsWith("audio/", StringComparison.Ordinal) != true) throw new JsonException("Invalid Fluence song.");
            audio.Add(new { type = "audio", data, mimeType = mime });
            song.AsObject().Remove("b64_json");
        }
        if (audio.Count == 0) throw new JsonException("Missing Fluence songs.");
        return (audio, ReportedProviderCost.Attach(Metadata(Id, native), Cost(body, upstream))!);
    }

    private static string Reference(VideoFile image) => image switch
    {
        VideoFileUrl { Url.Length: > 0 } url => url.Url,
        { Data.Length: > 0 } file => file.Data.StartsWith("data:", StringComparison.Ordinal) || file.Data.StartsWith("https://", StringComparison.Ordinal)
            ? file.Data : $"data:{file.MediaType ?? "image/png"};base64,{file.Data}",
        _ => throw new ProviderRequestException("Missing Fluence video frame.")
    };

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = ReadScoped(Id, request.ProviderOptions, new HashSet<string> { "model", "prompt" });
        Set(body, "model", request.Model);
        if (!string.IsNullOrWhiteSpace(request.Prompt)) Set(body, "prompt", request.Prompt);
        if (request.Duration is { } duration && !body.ContainsKey("duration")) NativeVideoMedia.Default(body, "seconds", duration);
        if (request.Resolution is { } size && !body.ContainsKey("resolution") && !body.ContainsKey("size")) Set(body, size.Contains('x') ? "size" : "resolution", size);
        if (request.AspectRatio is { } ratio && !body.ContainsKey("size")) NativeVideoMedia.Default(body, "aspect_ratio", ratio);
        if (request.GenerateAudio is { } generate && !body.ContainsKey("audio")) NativeVideoMedia.Default(body, "generate_audio", generate);
        if (request.Seed is { } seed) NativeVideoMedia.Default(body, "seed", seed);
        if ((request.Image ?? request.InputReferences?.FirstOrDefault()) is { } image) NativeVideoMedia.Default(body, "input_reference", new { image_url = Reference(image) });
        if (request.FrameImages?.Any() == true) NativeVideoMedia.Default(body, "frame_images", request.FrameImages.Select(f => new { frame_type = f.FrameType, image_url = Reference(f.Image) }));
        using var client = CreateClient();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "videos", body, NativeHttp.Bearer(ApiKey()), headers, Json, ct);
        if (String(raw, "id") is not { } id || !NativeVideoMedia.ValidId(id)) throw new JsonException("Invalid Fluence video ID.");
        return new() { Operation = id, Warnings = [], ProviderMetadata = Metadata(Id, SafeResult(raw, ApiKey())),
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(upstream)
                .Where(h => h.Value != null).ToDictionary(h => h.Key, h => h.Value!) } };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!NativeVideoMedia.ValidId(operation)) throw new ProviderRequestException("Invalid Fluence video ID.");
        var path = "videos/" + Uri.EscapeDataString(operation);
        using var client = CreateClient();
        var key = ApiKey();
        var raw = SafeResult(await NativeHttp.GetAsync<JsonElement>(client, path, NativeHttp.Bearer(key), ct), key);
        if (String(raw, "id") != operation) throw new JsonException("Fluence video ID mismatch.");
        VideoOperationStatusResult result = String(raw, "status") switch
        {
            "queued" or "in_progress" => new VideoOperationPendingResult(),
            "completed" => await DownloadAsync(),
            "failed" or "cancelled" => new VideoOperationErrorResult { Error = NativeVideoMedia.Failure(raw, key, "Fluence video generation failed.") },
            _ => throw new JsonException("Invalid Fluence video status.")
        };
        result.ProviderMetadata = ReportedProviderCost.Attach(Metadata(Id, raw), result is VideoOperationPendingResult ? null : Cost(raw, new Dictionary<string, string?>()));
        result.Response = new() { ModelId = String(raw, "model") ?? "", Timestamp = DateTime.UtcNow, Headers = new Dictionary<string, string>() };
        return result;

        async Task<VideoOperationCompletedResult> DownloadAsync()
        {
            using var get = new HttpRequestMessage(HttpMethod.Get, path + "/content");
            get.Headers.Authorization = new("Bearer", key);
            using var redirect = await client.SendAsync(get, HttpCompletionOption.ResponseHeadersRead, ct);
            if (redirect.StatusCode != System.Net.HttpStatusCode.Found || redirect.Headers.Location is not { IsAbsoluteUri: true } link)
                throw new IOException("Missing Fluence video download redirect.");
            using var delivery = CreateClient("fluence-delivery");
            return await NativeVideoMedia.DownloadAsync(delivery, link.AbsoluteUri, null, ct);
        }
    }
}
