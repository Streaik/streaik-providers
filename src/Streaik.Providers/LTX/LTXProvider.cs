using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.LTX;

public static class LTXProviderRegistration
{
    public static IServiceCollection AddLTX(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, LTXProvider.Id, "https://api.ltx.io/v2/");
        PublicMediaDelivery.AddClient(services, LTXProvider.Delivery);
        return services.AddProvider<LTXProvider>(LTXProvider.Id);
    }
}

internal sealed class LTXProvider(IHttpClientFactory clients, IProviderCredentials credentials) : IModelListingProvider, IVideoProvider
{
    internal const string Id = "ltx";
    internal const string Delivery = "ltx-delivery";
    private const int MediaLimit = 50 * 1024 * 1024;
    private const string Text = "text-to-video", Image = "image-to-video", Audio = "audio-to-video",
        Retake = "retake", Extend = "extend", Hdr = "video-to-video-hdr";
    private static readonly string[] Models = ["ltx-2-3-fast", "ltx-2-3-pro", Hdr];
    private static readonly string[] OutputKeys = ["video_url", "exr_frames_url", "output_url", "url", "hdr_video_url"];
    private static readonly HashSet<string> NoReservedOptions = [];
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
    {
        "operation", "preferred_result_key", "image_data", "image_media_type", "last_frame_data", "last_frame_media_type",
        "audio_data", "audio_media_type", "video_data", "video_media_type", "stream", "stream_format", "endpoint", "url",
        "model", "prompt", "duration", "resolution", "fps", "image_uri", "last_frame_uri", "audio_uri", "video_uri"
    };

    internal static bool IsVideoModel(string model) => Models.Contains(model, StringComparer.OrdinalIgnoreCase) || IsHdr(model);

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        foreach (var model in Models)
        {
            ct.ThrowIfCancellationRequested();
            yield return new() { Id = model, Name = model, Type = "video", OwnedBy = "LTX",
                Description = model == Hdr ? "Utility model for LTX SDR-to-HDR video conversion." : null };
        }
        await Task.CompletedTask;
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (endpoint, preferred, payload) = BuildPayload(request);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var response = await SendAsync(client, HttpMethod.Post, endpoint, JsonContent.Create(payload, options: Json), "Bearer", key, headers, ct);
        if (response.StatusCode != HttpStatusCode.Accepted) throw new JsonException("LTX did not accept the video job.");
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var job = String(body, "id");
        if (!ValidJob(job)) throw new JsonException("LTX returned no valid video job ID.");
        return new()
        {
            // The gateway protects this opaque state before returning it to callers.
            Operation = JsonSerializer.Serialize(new Operation(job!, endpoint, request.Model, preferred), Json), Warnings = [],
            ProviderMetadata = NativeMediaOptions.Metadata(Id, new { id = job, endpoint, status = "pending", submit = SafeBody(body) }),
            Response = ResponseData(response, body, request.Model)
        };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        Operation? state;
        try { state = JsonSerializer.Deserialize<Operation>(operation, Json); }
        catch (JsonException) { throw new ProviderRequestException("Invalid LTX video job reference."); }
        if (state is null || !ValidJob(state.Job) || !ValidEndpoint(state.Endpoint) || string.IsNullOrWhiteSpace(state.Model))
            throw new ProviderRequestException("Invalid LTX video job reference.");
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var response = await SendAsync(client, HttpMethod.Get, $"{state.Endpoint}/{Uri.EscapeDataString(state.Job)}", null, "Bearer", key, headers, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var status = String(body, "status") ?? "unknown";
        var info = ResponseData(response, body, state.Model);
        var metadata = NativeMediaOptions.Metadata(Id, new { id = state.Job, endpoint = state.Endpoint, status, job = SafeBody(body) });
        switch (status.ToLowerInvariant())
        {
            case "pending" or "processing":
                return new VideoOperationPendingResult { Response = info, ProviderMetadata = metadata };
            case "failed":
                var error = Property(body, "error");
                return Error(ProviderErrorText.Sanitize(String(error, "message") ?? String(body, "error") ?? "LTX video job failed.", [key])
                    ?? "LTX video job failed.");
            case "completed":
                var result = Property(body, "result");
                var selected = OutputKeys.Prepend(state.PreferredResultKey)
                    .Where(name => !string.IsNullOrWhiteSpace(name)).Select(name => (Key: name, Url: String(result, name!)))
                    .FirstOrDefault(item => !string.IsNullOrWhiteSpace(item.Url));
                if (selected.Url is not { } url) return Error("LTX completed the job without a result URL.");
                var path = PublicMediaDelivery.RequirePublicHttpsUri(url).AbsolutePath;
                var fallback = selected.Key == "exr_frames_url" || path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? "application/zip"
                    : path.EndsWith(".webm", StringComparison.OrdinalIgnoreCase) ? "video/webm"
                    : path.EndsWith(".mov", StringComparison.OrdinalIgnoreCase) ? "video/quicktime" : "video/mp4";
                using (var delivery = clients.CreateClient(Delivery))
                {
                    var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url, fallback, MediaLimit, ct);
                    return new VideoOperationCompletedResult { Response = info, ProviderMetadata = metadata,
                        Videos = [new() { Type = "base64", Data = data, MediaType = mime }] };
                }
            default:
                return Error("LTX returned an unknown video job status.");
        }

        VideoOperationErrorResult Error(string message) => new() { Error = message, Response = info, ProviderMetadata = metadata };
    }

    private sealed record Operation(string Job, string Endpoint, string Model, string? PreferredResultKey);

    private static JsonNode? SafeBody(JsonElement body)
    {
        var raw = Copy(body);
        if (raw is JsonObject document && document["result"] is JsonObject result)
            foreach (var (name, value) in result.ToArray())
                if (value is JsonValue scalar && scalar.TryGetValue<string>(out var text) && Uri.TryCreate(text, UriKind.Absolute, out var uri)
                    && uri.Scheme is "http" or "https" && (uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.UserInfo.Length > 0))
                    // Delivery URLs may contain signed credentials; keep the rest of the job response intact.
                    result.Remove(name);
        return raw;
    }

    private static (string Endpoint, string? Preferred, Dictionary<string, JsonElement> Payload) BuildPayload(VideoRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Model)) throw new ProviderRequestException("An LTX model is required.");
        var options = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, NoReservedOptions);
        var payload = options.Where(pair => !Controls.Contains(pair.Key)).ToDictionary();
        var references = request.InputReferences?.ToArray() ?? [];
        var image = request.Image ?? request.FrameImages?.FirstOrDefault(item => item.FrameType == "first_frame")?.Image ?? Reference("image/");
        var audio = Reference("audio/");
        var endpoint = ReadString("operation")?.ToLowerInvariant() switch
        {
            "t2v" or "text" or "text_to_video" => Text,
            "i2v" or "image" or "image_to_video" => Image,
            "a2v" or "audio" or "audio_to_video" => Audio,
            "edit" => Retake,
            "hdr" or "video_to_video_hdr" => Hdr,
            null => IsHdr(request.Model) ? Hdr : HasMedia("audio", audio) ? Audio : HasMedia("image", image) ? Image : Text,
            var selected => selected
        };
        if (!ValidEndpoint(endpoint)) throw new ProviderRequestException("Unsupported LTX video operation.", 422);
        var nativeModel = ReadString("model") ?? request.Model;
        if (nativeModel.StartsWith("ltx/", StringComparison.OrdinalIgnoreCase)) nativeModel = nativeModel[4..];
        if (endpoint != Hdr && !IsHdr(nativeModel)) Set("model", nativeModel);
        var prompt = ReadString("prompt") ?? request.Prompt;
        var resolution = ReadString("resolution") ?? request.Resolution;
        if (endpoint is Text or Image)
        {
            if (string.IsNullOrWhiteSpace(prompt) || string.IsNullOrWhiteSpace(resolution))
                throw new ProviderRequestException("LTX text-to-video and image-to-video require a prompt and resolution.");
            if (!payload.ContainsKey("generate_audio") && request.GenerateAudio is { } generateAudio) Set("generate_audio", generateAudio);
            if (options.TryGetValue("fps", out var fps)) payload["fps"] = fps;
            else if (request.Fps is { } rate) Set("fps", rate);
        }
        if (endpoint != Hdr && !string.IsNullOrWhiteSpace(prompt)) Set("prompt", prompt);
        if (endpoint is not (Extend or Hdr) && !string.IsNullOrWhiteSpace(resolution)) Set("resolution", resolution);
        if (endpoint is Text or Image or Retake or Extend)
        {
            var duration = options.TryGetValue("duration", out var nativeDuration) ? nativeDuration : JsonSerializer.SerializeToElement(request.Duration);
            if (duration.ValueKind != JsonValueKind.Number || !duration.TryGetDouble(out var seconds) || !double.IsFinite(seconds) || seconds <= 0)
                throw new ProviderRequestException("A positive duration is required for this LTX video operation.");
            if (endpoint is Text or Image)
            {
                if (seconds > int.MaxValue || Math.Truncate(seconds) != seconds)
                    throw new ProviderRequestException("LTX text-to-video and image-to-video require a whole-second duration.");
                Set("duration", (int)seconds);
            }
            else payload["duration"] = duration;
        }
        if (endpoint is Image or Audio)
        {
            var imageUri = Media("image", "image/png", image, required: endpoint == Image);
            if (imageUri is not null) Set("image_uri", imageUri);
            else if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("LTX audio-to-video requires a prompt or image.");
        }
        if (endpoint == Image && Media("last_frame", "image/png", request.FrameImages?.FirstOrDefault(item => item.FrameType == "last_frame")?.Image) is { } lastFrame)
            Set("last_frame_uri", lastFrame);
        if (endpoint == Audio) Set("audio_uri", Media("audio", "audio/wav", audio, required: true));
        if (endpoint is Retake or Extend or Hdr) Set("video_uri", Media("video", "video/mp4", Reference("video/"), required: true));
        if (endpoint == Retake && (!payload.TryGetValue("start_time", out var start) || start.ValueKind != JsonValueKind.Number
            || !start.TryGetDouble(out var time) || !double.IsFinite(time) || time < 0))
            throw new ProviderRequestException("LTX retake requires a nonnegative start_time.");
        return (endpoint, ReadString("preferred_result_key"), payload);

        void Set<T>(string name, T value) => payload[name] = JsonSerializer.SerializeToElement(value);
        VideoFile? Reference(string prefix) => references.FirstOrDefault(item => item.MediaType?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true);
        bool HasMedia(string name, VideoFile? file) => file is not null || ReadString($"{name}_data") is not null || ReadString($"{name}_uri") is not null;
        string? ReadString(string name)
        {
            if (!options.TryGetValue(name, out var value) || value.ValueKind == JsonValueKind.Null) return null;
            if (value.ValueKind != JsonValueKind.String) throw new ProviderRequestException($"LTX {name} must be a string.");
            var text = value.GetString();
            return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        }
        string? Media(string name, string fallback, VideoFile? file, bool required = false)
        {
            var data = ReadString($"{name}_data") ?? ReadString($"{name}_uri") ?? (file is VideoFileUrl url ? url.Url : file?.Data);
            if (data is null && !required && file is null) return null;
            return DataUri(data, ReadString($"{name}_media_type") ?? file?.MediaType ?? fallback, fallback.Split('/')[0], name);
        }
    }

    private static bool ValidEndpoint(string? value) => value is Text or Image or Audio or Retake or Extend or Hdr;
    private static bool IsHdr(string model) => model.Equals("hdr", StringComparison.OrdinalIgnoreCase) || model.Contains(Hdr, StringComparison.OrdinalIgnoreCase);
    private static bool ValidJob(string? job) => !string.IsNullOrWhiteSpace(job) && job.Length <= 300 && job is not ("." or "..");

    private static string DataUri(string? value, string mime, string type, string field)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new ProviderRequestException($"LTX {field} requires inline base64 data.");
        if (value.Length > 4L * MediaLimit / 3 + 128) throw new ProviderRequestException("LTX media exceeds the inline size limit.", 413);
        var encoded = value;
        if (value.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = value.IndexOf(',');
            if (comma is < 13 or > 127 || !value[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                throw new ProviderRequestException($"LTX {field} requires a base64 data URI.");
            mime = value[5..(comma - 7)];
            encoded = value[(comma + 1)..];
        }
        if (!System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(mime, out var parsed) || parsed.Parameters.Count > 0
            || parsed.MediaType?.StartsWith($"{type}/", StringComparison.OrdinalIgnoreCase) != true)
            throw new ProviderRequestException($"Invalid LTX {field} media type.", 415);
        try { if (Convert.FromBase64String(encoded).Length == 0) throw new FormatException(); }
        catch (FormatException) { throw new ProviderRequestException($"LTX {field} requires inline base64 data."); }
        return $"data:{parsed.MediaType};base64,{encoded}";
    }

    private static HeaderResponseData ResponseData(HttpResponseMessage response, JsonElement body, string model)
        => new() { ModelId = model, Timestamp = Property(body, "completed_at") is { ValueKind: JsonValueKind.String } end && end.TryGetDateTimeOffset(out var completed)
            ? completed.UtcDateTime : Property(body, "created_at") is { ValueKind: JsonValueKind.String } start && start.TryGetDateTimeOffset(out var created)
            ? created.UtcDateTime : DateTime.UtcNow,
            Headers = NativeHttp.SafeResponseMetadataHeaders(response) };
}
