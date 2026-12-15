using System.Net;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class GetimgProvider
{
    private const string VideoEndpoint = "videos/generations";
    private static readonly HashSet<string> VideoControls = new(StringComparer.OrdinalIgnoreCase) { "model", "prompt", "operation", "stream" };

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = BuildPayload(request.Model, request.Prompt, NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, VideoControls));
        var warnings = new List<object>();
        if (request.AspectRatio is { } ratio) NativeMediaOptions.Set(fields, "aspect_ratio", ratio);
        if (request.Resolution is { } resolution) NativeMediaOptions.Set(fields, "resolution", resolution);
        if (request.Duration is { } duration) NativeMediaOptions.Set(fields, "duration", duration);
        if (request.GenerateAudio is { } sound) NativeMediaOptions.Set(fields, "sound", sound);
        if (request.Fps is not null) warnings.Add(Unsupported("fps"));
        if (request.Seed is not null) warnings.Add(Unsupported("seed"));
        if (request.N is > 1) warnings.Add(Unsupported("n"));
        var references = new List<object>();
        if (request.Image is { } image) references.Add(new { url = Input(image), role = "first_frame" });
        foreach (var frame in request.FrameImages ?? [])
            if (frame.Image is { } file) references.Add(new { url = Input(file), role = frame.FrameType });
        foreach (var item in request.InputReferences ?? []) references.Add(new { url = Input(item), role = "reference_image" });
        AddReferences(fields, references.ToArray(), warnings);

        using var client = clients.CreateClient(Id);
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, VideoEndpoint, fields, Auth(), headers, Json, ct);
        if (Failed(body)) throw new IOException(Error(body));
        var operation = String(body, "id");
        if (!ValidOperation(operation)) throw new JsonException("Getimg returned no valid video operation ID.");
        var responseHeaders = upstream.Where(header => header.Value is not null)
            .ToDictionary(header => header.Key, header => header.Value!, StringComparer.OrdinalIgnoreCase);
        return new() { Operation = operation!, Warnings = warnings, ProviderMetadata = Metadata(body), Response = Response(request.Model, responseHeaders) };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!ValidOperation(operation)) throw new ProviderRequestException("Invalid Getimg video operation ID.");
        using var client = clients.CreateClient(Id);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{VideoEndpoint}/{Uri.EscapeDataString(operation)}");
        Auth()(request.Headers);
        NativeHttp.ApplyHeaders(request, headers);
        using var upstream = await NativeHttp.SendAsync(client, request, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        var response = Response(String(body, "model") ?? Id, NativeHttp.SafeResponseMetadataHeaders(upstream));
        var metadata = Metadata(body);
        if (Failed(body)) return new VideoOperationErrorResult { Error = Error(body), ProviderMetadata = metadata, Response = response };
        if (Status(body) != "completed") return new VideoOperationPendingResult { ProviderMetadata = metadata, Response = response };
        var videos = new List<VideoOperationVideoData>();
        foreach (var item in Outputs(body))
            if (String(item, "url") is { Length: > 0 } url)
            {
                var (data, mime) = await AssetAsync(client, url, OutputMime(item, "video/mp4"), VideoLimit, ct);
                videos.Add(new() { Type = "base64", Data = data, MediaType = mime });
            }
        if (videos.Count == 0) return new VideoOperationErrorResult { Error = "Getimg completed without a video URL.", ProviderMetadata = metadata, Response = response };
        return new VideoOperationCompletedResult { Videos = videos, ProviderMetadata = metadata, Response = response };
    }

    private static HeaderResponseData Response(string model, Dictionary<string, string> headers) => new()
    {
        Timestamp = DateTime.UtcNow, ModelId = model, Headers = headers
    };

    private static bool ValidOperation(string? id) => id is { Length: > 0 and <= 256 } && id is not ("." or "..")
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static string Input(VideoFile file)
    {
        if (file is VideoFileUrl url && !string.IsNullOrWhiteSpace(url.Url)) return url.Url;
        if (string.IsNullOrWhiteSpace(file.Data)) throw new ProviderRequestException("Getimg requires an image URL or inline image data.");
        return file.Data.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? file.Data : $"data:{file.MediaType ?? "image/png"};base64,{file.Data}";
    }
}
