using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class ZebracatProvider
{
    private const string LegacyOperationPrefix = "zcv1_";
    private const string OperationPrefix = "zcv2_";
    private static readonly HashSet<string> ImageFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "n", "size", "stream", "response_format", "partial_images", "files", "mask", "seed" };
    private static readonly HashSet<string> LegacyImageFields = new(StringComparer.Ordinal)
        { "width", "height", "images", "style_id", "for_project", "scene_index", "current_src" };
    private static readonly HashSet<string> VideoFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "brief", "idea", "script", "url", "stream", "operation", "task_id" };

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct)
        => IsDefaultImageModel(model) || await FindImageModelAsync(model, ct) is not null;

    private static bool IsDefaultImageModel(string model) => model.Equals(ImageModel, StringComparison.OrdinalIgnoreCase);

    private async Task<Model?> FindImageModelAsync(string model, CancellationToken ct)
        => Models.Any(alias => alias.Id.Equals(model, StringComparison.OrdinalIgnoreCase)) ? null
            : (await (imageModels ??= ReadImageModelsAsync(ct))).FirstOrDefault(row => row.Id.Equals(model, StringComparison.Ordinal));

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => GenerateImageAsync(request.Model, request.Prompt, request.Size, request.N, request.AdditionalProperties, [], headers, ct);

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        // Gateway image adapters pass reference-assisted requests here. Zebracat still calls its generation endpoint.
        if (request.Mask is not null || request.MaskFile is not null || request.ImageFiles?.Length > 0
            || request.Images is not { Length: > 0 } references || references.Any(reference => !IsReferenceUrl(reference.ImageUrl)))
            throw new ProviderRequestException("Zebracat accepts public HTTP(S) image references, not masks, file IDs, or inline images.", 422);
        return GenerateImageAsync(request.Model, request.Prompt, request.Size, request.N, request.AdditionalProperties,
            references.Select(reference => reference.ImageUrl!).ToArray(), headers, ct);
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        yield return NativeMediaOptions.CompletedImage(await GenerateImageAsync(request, headers, ct), edit: false);
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        yield return NativeMediaOptions.CompletedImage(await EditImageAsync(request, headers, ct), edit: true);
    }

    private async Task<OpenAIImagesResponse> GenerateImageAsync(string model, string prompt, string? size, int? count,
        Dictionary<string, JsonElement>? options, string[] references, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var alias = IsDefaultImageModel(model);
        if (!alias && await FindImageModelAsync(model, ct) is null) throw new ProviderRequestException("Unsupported Zebracat image model.", 422);
        if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("Zebracat requires an image prompt.");

        var payload = NativeMediaOptions.Read(Id, options, ImageFields);
        NativeMediaOptions.Set(payload, "prompt", prompt);
        RejectDryRun(payload, "image");
        var dimensions = ImageDimensions(size);
        var legacy = payload.Keys.Any(LegacyImageFields.Contains) || alias && (dimensions is not null || references.Length > 0);
        if (legacy)
        {
            if (!alias || payload.ContainsKey("refs") || payload.ContainsKey("dry_run"))
                throw new ProviderRequestException("Zebracat legacy image options cannot be combined with a standalone image model, refs, or dry_run. Use generate-image with legacy options, or use a standalone image model with library refs and aspect_ratio.", 422);
            // Existing callers requesting exact dimensions or arbitrary public URLs keep the documented legacy contract.
            payload.Remove("aspect_ratio");
            payload.Remove("aspectRatio");
            if (dimensions is { } pixels && !payload.ContainsKey("width") && !payload.ContainsKey("height"))
            {
                NativeMediaOptions.Set(payload, "width", pixels.Width);
                NativeMediaOptions.Set(payload, "height", pixels.Height);
            }
            if (references.Length > 0 && !payload.ContainsKey("images")) NativeMediaOptions.Set(payload, "images", references);
            if (payload.TryGetValue("images", out var images) && (images.ValueKind != JsonValueKind.Array
                || images.EnumerateArray().Any(image => image.ValueKind != JsonValueKind.String || !IsReferenceUrl(image.GetString()))))
                throw new ProviderRequestException("Zebracat images must be a list of public HTTP(S) URLs.", 422);
        }
        else
        {
            if (!alias) NativeMediaOptions.Set(payload, "model", model);
            if (payload.Remove("aspectRatio", out var aspect)) payload.TryAdd("aspect_ratio", aspect);
            if (!payload.ContainsKey("aspect_ratio") && !string.IsNullOrWhiteSpace(size) && size != "auto")
            {
                var ratio = dimensions switch
                {
                    { Width: var w, Height: var h } when w == h => "1:1",
                    { Width: var w, Height: var h } when w * 16L == h * 9L => "9:16",
                    { Width: var w, Height: var h } when w * 9L == h * 16L => "16:9",
                    _ when size is "1:1" or "9:16" or "16:9" => size,
                    _ => throw new ProviderRequestException("Standalone Zebracat image models support only 1:1, 9:16 and 16:9 aspect ratios. Use generate-image for arbitrary pixel sizes.", 422)
                };
                NativeMediaOptions.Set(payload, "aspect_ratio", ratio);
            }
            if (references.Length > 0 && !payload.ContainsKey("refs")) NativeMediaOptions.Set(payload, "refs", references);
            if (payload.TryGetValue("refs", out var refs) && (refs.ValueKind != JsonValueKind.Array || refs.GetArrayLength() > 4
                || refs.EnumerateArray().Any(image => image.ValueKind != JsonValueKind.String || !IsReferenceUrl(image.GetString()))))
                throw new ProviderRequestException("Zebracat refs must be an array of up to four Zebracat library image URLs.", 422);
        }

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        using var response = await SendAsync(client, HttpMethod.Post, legacy ? "generate_image" : "images/generate", payload, key, headers, deadline.Token);
        var submitted = await NativeHttp.ReadAsync<JsonElement>(response, Json, deadline.Token);
        var raw = legacy ? submitted : await WaitForImageAsync(client, submitted, key, headers, deadline.Token);
        var url = (legacy ? String(raw, "src") : String(Property(raw, "result"), "url"))
            ?? throw new JsonException("Zebracat returned no image URL.");
        var extension = Path.GetExtension(PublicMediaDelivery.RequirePublicHttpsUri(url).AbsolutePath).ToLowerInvariant();
        var fallback = extension switch { ".jpg" or ".jpeg" => "image/jpeg", ".webp" => "image/webp", ".gif" => "image/gif", _ => "image/png" };
        using var assets = clients.CreateClient(Assets);
        var (data, mime) = await PublicMediaDelivery.DownloadAsync(assets, url, fallback, 20 * 1024 * 1024, ct);
        if (data.Length == 0 || !mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Zebracat did not return an image asset.");
        var metadata = ProviderMetadataFields(SafeMetadata(raw, key));
        if (count is > 1) metadata["warnings"] = JsonSerializer.SerializeToElement(new[] { Unsupported("n") }, Json);
        return new() { Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), OutputFormat = mime == "image/svg+xml" ? "svg" : mime[6..],
            Data = [new() { B64Json = data }], AdditionalProperties = metadata };
    }

    private static (int Width, int Height)? ImageDimensions(string? size)
        => size?.Split(['x', 'X'], StringSplitOptions.TrimEntries) is { Length: 2 } dimensions
            && int.TryParse(dimensions[0], NumberStyles.None, CultureInfo.InvariantCulture, out var width) && width > 0
            && int.TryParse(dimensions[1], NumberStyles.None, CultureInfo.InvariantCulture, out var height) && height > 0 ? (width, height) : null;

    private static async Task<JsonElement> WaitForImageAsync(HttpClient client, JsonElement job, string key,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var id = String(job, "media_id");
        if (!ValidResourceId(id)) throw new JsonException("Zebracat returned no valid image media ID.");
        var path = $"media/{Uri.EscapeDataString(id!)}";
        while (true)
        {
            var status = String(job, "status");
            if (status == "done") return job;
            if (status == "failed") throw new ProviderRequestException(JobError(SafeMetadata(job, key), key, "Zebracat image generation failed."), 502);
            // The submission may provide just the operation and polling hint; status replies always have a state.
            if (status is not (null or "queued" or "running")) throw new JsonException("Zebracat returned an unknown image status.");
            await Task.Delay(PollDelay(job) ?? TimeSpan.FromSeconds(2), ct);
            using var response = await SendAsync(client, HttpMethod.Get, path, null, key, headers, ct);
            job = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
            if (String(job, "status") is null) throw new JsonException("Zebracat returned no image status.");
        }
    }

    internal static bool IsVideoModel(string model) => model.ToLowerInvariant() is "idea" or "script" or "blog";

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsVideoModel(request.Model)) throw new ProviderRequestException("Unsupported Zebracat video model.", 422);
        if (string.IsNullOrWhiteSpace(request.Prompt) || request.Prompt.Length > 20_000)
            throw new ProviderRequestException("Zebracat requires a video brief of 1–20,000 characters.");
        var model = request.Model.ToLowerInvariant();
        var payload = VideoPayload(request, model);
        RejectDryRun(payload, "video");

        var warnings = new List<object>();
        if (request.Fps is not null) warnings.Add(Unsupported("fps"));
        if (request.N is > 1) warnings.Add(Unsupported("n"));
        if (request.Seed is not null) warnings.Add(Unsupported("seed"));
        if (!string.IsNullOrWhiteSpace(request.Resolution)) warnings.Add(Unsupported("resolution"));
        if (request.GenerateAudio is not null) warnings.Add(Unsupported("generateAudio"));
        if (request.Image is not null || request.InputReferences?.Any() == true || request.FrameImages?.Any() == true)
            warnings.Add(Unsupported("image_references"));

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var response = await SendAsync(client, HttpMethod.Post, "videos", payload, key, headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var taskId = String(raw, "task_id");
        if (!ValidResourceId(taskId)) throw new JsonException("Zebracat returned no valid video task ID.");
        var job = new VideoJob(taskId!, model, payload.GetValueOrDefault("should_render").ValueKind == JsonValueKind.False);
        var operation = OperationPrefix + WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(job, Json));
        return new() { Operation = operation, Warnings = warnings,
            ProviderMetadata = NativeMediaOptions.Metadata(Id, SafeMetadata(raw, key)), Response = ResponseInfo(model, response) };
    }

    private static Dictionary<string, JsonElement> VideoPayload(VideoRequest request, string model)
    {
        // Dedicated video and Vercel chat supply the scope directly; other chat protocols may wrap it.
        var payload = NativeMediaOptions.Read(Id, request.ProviderOptions?.Where(pair => pair.Key is Id or "providerOptions")
            .ToDictionary(pair => pair.Key, pair => pair.Value), VideoFields);
        NativeMediaOptions.Set(payload, "brief", request.Prompt);
        payload.TryAdd("input_kind", JsonSerializer.SerializeToElement(model == "blog" ? "url" : model, Json));
        foreach (var name in new[] { "mood", "avatar_id", "character_id", "prompt_style" })
            if (payload.ContainsKey(name)) throw new ProviderRequestException($"Zebracat's current video API does not support '{name}'.", 422);

        var nested = payload.GetValueOrDefault("options");
        if (nested.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object))
            throw new ProviderRequestException("Zebracat video options must be an object.");
        var options = nested.ValueKind == JsonValueKind.Object
            ? nested.EnumerateObject().ToDictionary(property => property.Name, property => property.Value, StringComparer.Ordinal)
            : new(StringComparer.Ordinal);
        Move("language", "language");
        Move("duration", "seconds");
        Move("aspect_ratio", "aspect", value => value.ValueKind == JsonValueKind.String
            ? JsonSerializer.SerializeToElement(VideoAspect(value.GetString()!), Json) : value);
        if (request.Duration is { } duration && !options.ContainsKey("seconds")) NativeMediaOptions.Set(options, "seconds", duration);
        if (!string.IsNullOrWhiteSpace(request.AspectRatio) && !options.ContainsKey("aspect"))
            NativeMediaOptions.Set(options, "aspect", VideoAspect(request.AspectRatio));
        if (options.Count > 0) NativeMediaOptions.Set(payload, "options", options);
        return payload;

        void Move(string oldName, string newName, Func<JsonElement, JsonElement>? convert = null)
        {
            if (!payload.Remove(oldName, out var value)) return;
            value = convert is null ? value : convert(value);
            if (!options.TryAdd(newName, value) && !JsonElement.DeepEquals(options[newName], value))
                throw new ProviderRequestException($"Set either Zebracat '{oldName}' or 'options.{newName}', not conflicting values for both.");
        }
    }

    private static string VideoAspect(string value) => value.Trim().ToLowerInvariant() switch
    {
        "9:16" or "vertical" => "vertical",
        "1:1" or "square" => "square",
        "16:9" or "horizontal" => "horizontal",
        _ => value
    };

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (job, legacy) = DecodeOperation(operation);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var id = Uri.EscapeDataString(job.TaskId);
        using var response = await SendAsync(client, HttpMethod.Get, legacy ? $"video/status?task_id={id}" : $"videos/{id}", null, key, headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var info = ResponseInfo(job.Model, response);
        var url = String(raw, "video_url");
        var safe = SafeMetadata(raw, key);
        var metadata = NativeMediaOptions.Metadata(Id, safe);
        var state = String(raw, legacy ? "status" : "phase")?.ToLowerInvariant() ?? throw new JsonException("Zebracat returned no video phase or status.");
        if (state is "failed" or "avatar_render_failed" or "render_failed" or "cancelled" or "canceled")
            return Error(JobError(safe, key, $"Zebracat video job {state}."));
        if (state != "completed")
        {
            if (!legacy && state is not ("planning" or "needs_input" or "plan_ready" or "generating" or "rendering"))
                throw new JsonException("Zebracat returned an unknown video phase.");
            return new VideoOperationPendingResult { ProviderMetadata = metadata, Response = info, Warnings = VideoPauseWarnings(metadata) };
        }
        if (string.IsNullOrWhiteSpace(url)) return Error(job.WithoutRender
            ? "Zebracat completed without rendering a video. Open the project in Zebracat Studio, or enable rendering when creating a new video."
            : "Zebracat completed the task without a playable video URL.");

        using var assets = clients.CreateClient(Assets);
        var (data, mime) = await PublicMediaDelivery.DownloadAsync(assets, url, "video/mp4", 64 * 1024 * 1024, ct);
        if (data.Length == 0 || !mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase)) return Error("Zebracat did not return a video asset.");
        return new VideoOperationCompletedResult { ProviderMetadata = metadata, Response = info, Videos = [new() { Type = "base64", Data = data, MediaType = mime }] };

        VideoOperationErrorResult Error(string text) => new() { Error = text, ProviderMetadata = metadata, Response = info };
    }

    internal static bool VideoWaitsForUser(IReadOnlyDictionary<string, JsonElement>? metadata)
    {
        var task = metadata?.GetValueOrDefault(Id) ?? default;
        return String(task, "phase") switch { "needs_input" => true, "plan_ready" => PollDelay(task) is null, _ => false };
    }

    internal static TimeSpan? VideoPollDelay(IReadOnlyDictionary<string, JsonElement>? metadata)
        => PollDelay(metadata?.GetValueOrDefault(Id) ?? default);

    internal static object[]? VideoPauseWarnings(IReadOnlyDictionary<string, JsonElement>? metadata)
        => VideoWaitsForUser(metadata) ? [new { type = "other", message = "This Zebracat job is waiting for input or approval. Continue in Zebracat Studio or through the Zebracat API, then check the existing job again." }] : null;

    private static TimeSpan? PollDelay(JsonElement job)
        => Property(job, "poll_after_s") is { ValueKind: JsonValueKind.Number } delay && delay.TryGetDouble(out var seconds)
            && double.IsFinite(seconds) && seconds >= 0 ? TimeSpan.FromSeconds(Math.Min(seconds, 600)) : null;

    private static void RejectDryRun(Dictionary<string, JsonElement> payload, string media)
    {
        if (payload.GetValueOrDefault("dry_run").ValueKind == JsonValueKind.True)
            throw new ProviderRequestException($"Zebracat dry_run returns a quote, not a {media} result or operation. Request quotes through the Zebracat API.", 422);
    }

    private static string JobError(JsonElement raw, string key, string fallback)
        => ProviderErrorText.Sanitize(String(Property(raw, "error"), "message") ?? String(raw, "error"), [key]) ?? fallback;

    private static JsonElement SafeMetadata(JsonElement raw, string key)
        => NativeMediaOptions.SafeMediaResult(raw, key, AssetsIn(raw));

    private static IEnumerable<string> AssetsIn(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String && value.GetString() is { } text
            && Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https") yield return text;
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
                foreach (var url in AssetsIn(item)) yield return url;
        }
        else if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in value.EnumerateObject())
                foreach (var url in AssetsIn(property.Value)) yield return url;
        }
    }

    private static bool IsReferenceUrl(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var url)
        && url.Scheme is "http" or "https" && url.Host.Length > 0 && url.UserInfo.Length == 0;
    private static bool ValidTaskId(string? value) => value is { Length: > 0 and <= 256 } && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);
    private static bool ValidResourceId(string? value) => ValidTaskId(value) && value is not ("." or "..") && value!.IndexOfAny(['/', '\\', '%']) < 0;
    private static object Unsupported(string feature) => new { type = "unsupported", feature };
    private static HeaderResponseData ResponseInfo(string model, HttpResponseMessage response)
        => new() { ModelId = model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(response) };

    private static (VideoJob Job, bool Legacy) DecodeOperation(string operation)
    {
        var legacy = operation.StartsWith(LegacyOperationPrefix, StringComparison.Ordinal);
        var prefix = legacy ? LegacyOperationPrefix : OperationPrefix;
        if (operation.Length <= 4096 && operation.StartsWith(prefix, StringComparison.Ordinal))
        {
            try
            {
                var job = JsonSerializer.Deserialize<VideoJob>(WebEncoders.Base64UrlDecode(operation[prefix.Length..]), Json);
                if (job is { Model: { Length: > 0 } model } && IsVideoModel(model)
                    && (legacy ? ValidTaskId(job.TaskId) : ValidResourceId(job.TaskId))) return (job, legacy);
            }
            catch (Exception error) when (error is FormatException or JsonException) { }
        }
        throw new ProviderRequestException("Invalid Zebracat video operation.");
    }

    private sealed record VideoJob(string TaskId, string Model, bool WithoutRender = false);
}
