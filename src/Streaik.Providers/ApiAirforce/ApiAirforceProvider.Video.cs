using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class ApiAirforceProvider : IVideoProvider
{
    private static readonly HashSet<string> VideoControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "mode", "duration_seconds", "aspect_ratio", "quality", "input_images" };

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("ApiAirforce video requires a prompt.");
        var inputs = new List<Dictionary<string, string>>();
        if (request.Image is { } image) inputs.Add(VideoInput(image));
        foreach (var reference in request.InputReferences ?? []) inputs.Add(VideoInput(reference));
        foreach (var frame in request.FrameImages ?? []) inputs.Add(VideoInput(frame.Image));

        var payload = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, VideoControls);
        NativeMediaOptions.Set(payload, "model", request.Model);
        NativeMediaOptions.Set(payload, "prompt", request.Prompt);
        NativeMediaOptions.Set(payload, "mode", inputs.Count == 0 ? "text" : request.InputReferences?.Any() == true ? "reference" : "image");
        if (request.Duration is { } duration) NativeMediaOptions.Set(payload, "duration_seconds", duration);
        if (request.AspectRatio is { } aspect) NativeMediaOptions.Set(payload, "aspect_ratio", aspect);
        if (request.Resolution is { } quality) NativeMediaOptions.Set(payload, "quality", quality);
        if (inputs.Count != 0) NativeMediaOptions.Set(payload, "input_images", inputs);
        if (request.GenerateAudio is { } sound) NativeMediaOptions.Set(payload, "sound", sound);
        if (request.Seed is { } seed) NativeMediaOptions.Set(payload, "seed", seed);

        using var client = CreateClient();
        var (body, responseHeaders) = await NativeHttp.PostJsonAsync(client, "video/generations", payload, ChatAuth(), headers, Json, ct);
        var task = String(body, "task_id");
        if (!ValidTask(task)) throw new JsonException("ApiAirforce returned no valid video task ID.");
        var warnings = new List<object>();
        if (request.Fps is not null) warnings.Add(new { type = "unsupported", feature = "fps" });
        if (request.N is > 1) warnings.Add(new { type = "unsupported", feature = "n" });
        return new()
        {
            Operation = task!, ProviderMetadata = NativeMediaOptions.Metadata(Id, body), Warnings = warnings,
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow,
                Headers = NativeHttp.SafeResponseMetadataHeaders(responseHeaders).ToDictionary(header => header.Key, header => header.Value!) }
        };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!ValidTask(operation)) throw new ProviderRequestException("Invalid ApiAirforce video operation.");
        using var client = CreateClient();
        using var outbound = new HttpRequestMessage(HttpMethod.Get, "video/tasks/" + Uri.EscapeDataString(operation));
        ChatAuth()(outbound.Headers);
        NativeHttp.ApplyHeaders(outbound, headers);
        using var upstream = await NativeHttp.SendAsync(client, outbound, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        var metadata = NativeMediaOptions.Metadata(Id, body);
        var response = new HeaderResponseData { ModelId = String(body, "model") ?? Id, Timestamp = DateTime.UtcNow,
            Headers = NativeHttp.SafeResponseMetadataHeaders(upstream) };
        var status = String(body, "status")?.ToLowerInvariant();
        if (status is "failed" or "expired" or "canceled" or "cancelled")
            return Error(String(Property(body, "error"), "message") ?? String(body, "error") ?? $"ApiAirforce video task {status}.");
        if (status != "completed") return new VideoOperationPendingResult { ProviderMetadata = metadata, Response = response };
        if (String(body, "result_url") is not { Length: > 0 } url) return Error("ApiAirforce completed the task without a video URL.");

        using var assets = CreateClient(Assets);
        try
        {
            var (data, mime) = await PublicMediaDelivery.DownloadAsync(assets, url, "video/mp4", 64 * 1024 * 1024, ct);
            if (data.Length == 0) return Error("ApiAirforce returned an empty video.");
            return new VideoOperationCompletedResult { Videos = [new() { Type = "base64", Data = data, MediaType = mime }],
                ProviderMetadata = metadata, Response = response };
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return Error("The ApiAirforce video could not be downloaded.");
        }

        VideoOperationErrorResult Error(string message) => new() { Error = message, ProviderMetadata = metadata, Response = response };
    }

    private static bool ValidTask(string? task) => task is { Length: > 0 and <= 256 } && !string.IsNullOrWhiteSpace(task)
        && task is not ("." or "..") && !task.Any(ch => char.IsControl(ch) || ch is '/' or '\\');

    private static Dictionary<string, string> VideoInput(VideoFile file) => file switch
    {
        VideoFileUrl url => ImageInput(url.Url),
        { Data: { } data } when data.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) => ImageInput(data),
        { Data: { Length: > 0 } data, MediaType: { } mime } when mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
            => new() { ["b64_json"] = data },
        _ => throw new ProviderRequestException("ApiAirforce video references must be images.")
    };
}
