using System.Text;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class PerplexityProvider
{
    private const string VideoPath = OrchestratorApi + "videos/generations";
    private const int VideoBase64Limit = 128 * 1024 * 1024;
    private static readonly HashSet<string> VideoFields = new(StringComparer.OrdinalIgnoreCase) { "model", "prompt" };

    public Task<bool> IsImageModelAsync(string model, CancellationToken ct) => Task.FromResult(!IsAgent(model) && ImageModel(Upstream(model)));

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var model = Upstream(request.Model);
        if (IsAgent(request.Model) || !ImageModel(model)) throw new ProviderRequestException("Select a Perplexity Orchestrator image model.", 422);
        var body = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        body["model"] = Value(model);
        if (body.GetValueOrDefault("stream").ValueKind == JsonValueKind.True && Integer(Value(body), "n") is > 1)
            throw new ProviderRequestException("The image streaming contract requires a single image.", 422);
        body.Remove("stream"); // The Gateway can wrap the single JSON result in a completion event.
        var raw = await SendAsync(OrchestratorApi + "images/generations", body, headers, ct);
        var format = String(raw, "output_format") ?? NativeMediaOptions.StringOption(body, "output_format")
            ?? (model == "bytedance/seedream-5" || model.StartsWith("google/", StringComparison.Ordinal) ? "jpeg" : "png");
        var response = CompatibleImageGeneration.ReadResult(raw, Id, format);
        if (response.Data?.Any() != true || response.Data.Any(image => string.IsNullOrEmpty(image.B64Json)))
            throw new JsonException("Perplexity did not return inline image data.");
        if (Property(raw, "usage") is { ValueKind: JsonValueKind.Object } usage)
            (response.AdditionalProperties ??= new())["providerMetadata"] = Value(NativeMediaOptions.Metadata(Id, new { usage }));
        return response;
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Perplexity Orchestrator supports text-to-image generation, not image editing.", 422);

    internal async Task<(string Id, VideoOperationCompletedResult Result)> GenerateVideoAsync(VideoRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (IsAgent(request.Model) || !VideoModel(request.Model)) throw new ProviderRequestException("Select a Perplexity Orchestrator video model.", 422);
        if (string.IsNullOrWhiteSpace(request.Prompt) || request.N is not (null or 1) || request.Fps is not null || request.Seed is not null
            || request.InputReferences?.Any() == true)
            throw new ProviderRequestException("Perplexity video requires a prompt, generates one video, and does not accept FPS, seed, or input references.", 422);
        var frames = request.FrameImages?.Take(2).ToArray() ?? [];
        if (frames.Length > 1 || frames.Any(frame => frame?.FrameType != "first_frame" || frame.Image is null)
            || frames.Length == 1 && request.Image is not null)
            throw new ProviderRequestException("Supply at most one Perplexity first-frame image.", 422);
        var body = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, VideoFields);
        var model = Upstream(request.Model);
        body["model"] = Value(model);
        body["prompt"] = Value(request.Prompt);
        if (request.N is not null) NativeMediaOptions.Set(body, "n", 1);
        if (request.AspectRatio is { } aspectRatio) NativeMediaOptions.Set(body, "aspect_ratio", aspectRatio);
        if (request.GenerateAudio is { } audio) NativeMediaOptions.Set(body, "generate_audio", audio);
        if (request.Duration is { } seconds) NativeMediaOptions.Set(body, "duration", seconds);
        if (request.Resolution is { } resolution)
            NativeMediaOptions.Set(body, "resolution", resolution is "1280x720" or "720x1280" ? "720p" : resolution is "1920x1080" or "1080x1920" ? "1080p" : resolution);
        var wire = Value(body);
        var duration = body.ContainsKey("duration") ? Integer(wire, "duration") : 4;
        var size = body.ContainsKey("resolution") ? String(wire, "resolution") : "720p";
        if (duration is not (4 or 6 or 8 or 12 or 30) || size is not ("720p" or "1080p"))
            throw new ProviderRequestException("Perplexity video duration must be 4, 6, 8, 12, or 30 seconds; resolution must be 720p or 1080p.");
        if ((request.Image ?? frames.FirstOrDefault()?.Image) is { } first)
        {
            if (body.ContainsKey("image")) throw new ProviderRequestException("Supply the starting image once.");
            if (first is VideoFileUrl || first.Data is not { Length: > 0 } data) throw new ProviderRequestException("Perplexity requires inline starting image bytes.");
            body["image"] = Value(data.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? data : $"data:{first.MediaType};base64,{data}");
        }
        if (body.TryGetValue("image", out var image) && (image.ValueKind != JsonValueKind.String || !InlineImage(image.GetString(), true)))
            throw new ProviderRequestException("Perplexity requires an inline PNG, JPEG, WebP or GIF starting image.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        JsonElement result;
        string encoded;
        if (body.GetValueOrDefault("stream").ValueKind == JsonValueKind.True)
            (result, encoded) = await ReadVideoStreamAsync(body, headers, deadline.Token);
        else
        {
            var raw = await SendAsync(VideoPath, body, headers, deadline.Token);
            var file = Array(Property(raw, "data")).SingleOrDefault();
            encoded = String(file, "b64_json") ?? throw new JsonException("Missing Perplexity video bytes.");
            var metadata = Fields(raw);
            metadata.Remove("data");
            result = Value(metadata);
        }
        if (encoded.Length is 0 or > VideoBase64Limit || encoded.Length % 4 != 0 || !System.Buffers.Text.Base64.IsValid(encoded))
            throw new JsonException("Invalid or oversized Perplexity video result.");
        var rate = (model, size) switch
        {
            ("bytedance/seedance-2-6", "1080p") => .622m,
            ("bytedance/seedance-2-6", _) => .2528m,
            (_, "1080p") => .5686m,
            _ => .2312m
        };
        var metadataFields = Fields(result);
        metadataFields["usage"] = Value(new { generated_videos = 1, duration_seconds = duration, resolution = size,
            cost = new { total_cost = duration * rate, currency = "USD" } });
        var providerMetadata = NativeMediaOptions.Metadata(Id, metadataFields);
        return (String(result, "id") ?? throw new JsonException("Missing Perplexity video ID."),
            new() { Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow }, ProviderMetadata = providerMetadata,
                Videos = [new() { Type = "base64", Data = encoded, MediaType = "video/mp4" }] });
    }

    private async Task<(JsonElement Result, string Encoded)> ReadVideoStreamAsync(Dictionary<string, JsonElement> body,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var buffer = new StringBuilder();
        JsonElement result = default;
        await foreach (var (name, data) in FramesAsync(VideoPath, body, headers, ct))
        {
            if (data == "[DONE]")
            {
                if (result.ValueKind != JsonValueKind.Object) throw new IOException("Perplexity video ended without completion.");
                return (result, buffer.ToString());
            }
            var frame = Frame(data);
            if (name == "error" || HasError(frame)) throw StreamFailure(frame);
            if (name == "video.completed") result = frame;
            if (name != "video.delta") continue;
            if (result.ValueKind == JsonValueKind.Object || String(frame, "b64_chunk") is not { Length: > 0 } chunk
                || chunk.Length > VideoBase64Limit - buffer.Length) throw new IOException("Invalid or oversized Perplexity video stream.");
            buffer.Append(chunk);
        }
        throw new IOException("Perplexity video ended without its terminal marker.");
    }

}
