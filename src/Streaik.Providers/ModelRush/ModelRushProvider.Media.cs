using System.Net;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeVideoMedia;

namespace Streaik.Providers;

internal sealed partial class ModelRushProvider
{
    private const string Predictions = "predictions/", Videos = "videos/generations/";
    private static readonly Dictionary<string, string> NoHeaders = [];

    // Reconstruct a relative path, never send a bearer credential to a returned URL.
    private static string PollPath(JsonElement accepted, bool video)
    {
        var id = String(accepted, "id");
        var path = String(accepted, "poll_url");
        if (!ValidId(id) || string.IsNullOrWhiteSpace(path)) throw new JsonException("Missing ModelRush polling information.");
        foreach (var prefix in video ? new[] { Videos, Predictions } : [Predictions])
        {
            var route = prefix + id;
            if (path == route || path == "/v1/" + route || path == "https://api.modelrush.ai/v1/" + route) return route;
        }
        throw new JsonException("Invalid ModelRush polling route.");
    }

    private static IEnumerable<string> OutputUrls(JsonElement prediction)
    {
        foreach (var output in Array(Property(prediction, "outputs")))
        {
            var url = output.ValueKind == JsonValueKind.String ? output.GetString() : String(output, "url");
            if (string.IsNullOrWhiteSpace(url)) throw new JsonException("Missing ModelRush prediction output URL.");
            PublicMediaDelivery.RequirePublicHttpsUri(url);
            yield return url;
        }
    }

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var op = await RequireAsync(request.Model, "image-generation", ct);
        var body = ImageBody(request);
        var schema = Property(Property(op, "input_schema"), "properties");
        if (request.Size?.Split('x') is [var width, var height] && int.TryParse(width, out var w) && int.TryParse(height, out var h)
            && Property(schema, "width").ValueKind == JsonValueKind.Object && Property(schema, "height").ValueKind == JsonValueKind.Object
            && Property(schema, "size").ValueKind == JsonValueKind.Undefined)
        {
            body.Remove("size");
            Default(body, "width", w);
            Default(body, "height", h);
        }
        return await ImagesAsync(request.Model, false, JsonContent.Create(body, options: Json), request.ResponseFormat == "url",
            request.OutputFormat, headers, ct);
    }

    private static Dictionary<string, JsonElement> ImageBody<T>(T request)
    {
        var body = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        foreach (var field in new[] { "stream", "partial_images", "response_format", "images" }) body.Remove(field);
        return body;
    }

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var op = await RequireAsync(request.Model, "image-editing", ct);
        var body = ImageBody(request);
        if (request.Mask is not null || request.MaskFile is not null) throw new ProviderRequestException("ModelRush does not document image masks.", 422);
        var required = Array(Property(Property(op, "input_schema"), "required"));
        var field = required.Any(value => value.ValueEquals("image_target")) ? "image_target" : "image";
        var references = (request.Images ?? []).Select(image => image.ImageUrl ?? throw new ProviderRequestException("Expected image URLs.")).ToArray();
        if (request.ImageFiles is { Length: > 0 } || references.Any(url => url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)))
        {
            using var form = new MultipartFormDataContent();
            AddFields(form, ToObject(body));
            foreach (var file in request.ImageFiles ?? []) AddFile(form, field, file);
            foreach (var url in references) AddDataImage(form, field, url);
            return await ImagesAsync(request.Model, true, form, false, request.OutputFormat, headers, ct);
        }
        if (references.Length > 0)
        {
            if (references.Length == 1 && Property(Property(op, "example"), field).ValueKind != JsonValueKind.Array)
                NativeMediaOptions.Set(body, field, references[0]);
            else NativeMediaOptions.Set(body, field, references);
        }
        return await ImagesAsync(request.Model, true, JsonContent.Create(body, options: Json), false, request.OutputFormat, headers, ct);
    }

    private async Task<OpenAIImagesResponse> ImagesAsync(string model, bool edit, HttpContent content, bool returnUrl, string? format,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        var key = ApiKey();
        using var response = await SendAsync(client, HttpMethod.Post, edit ? "images/edits" : "images/generations", content,
            "Bearer", key, headers, ct, Code);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        if (response.StatusCode == HttpStatusCode.Accepted)
        {
            var route = PollPath(raw, false);
            var snapshot = await InferenceJob.WaitAsync(client, response, Id, key, NoHeaders, route, "succeeded",
                TimeSpan.FromMilliseconds(250), ct, requireStatus: true, maximumInterval: TimeSpan.FromSeconds(5),
                failure: job => new ProviderRequestException(Failure(job, key, $"ModelRush image job {String(job, "status")}."), 502));
            if (String(snapshot.Body, "id") is { } id && id != String(raw, "id")) throw new JsonException("Mismatched ModelRush prediction.");
            var result = ToObject(snapshot.Body);
            result.Remove("outputs");
            result.Remove("poll_url");
            foreach (var name in new[] { "id", "model", "generation_request_id", "modelrush_region" })
                if (String(raw, name) is { } value) result[name] ??= value;
            result["data"] = JsonSerializer.SerializeToNode(OutputUrls(snapshot.Body).Select(url => new { url }));
            raw = JsonSerializer.SerializeToElement(result);
        }
        var images = CompatibleImageGeneration.ReadResult(NativeMediaOptions.SafeResult(raw, key), Id, format ?? "png", wrapProviderMetadata: true);
        if (!returnUrl)
        {
            using var delivery = CreateClient(Assets);
            await CompatibleImageGeneration.InlineImagesAsync(delivery, images, ct);
        }
        var rate = await UnitRateAsync(model, edit ? "image-editing" : "image-generation", "generation",
            String(raw, "modelrush_region") ?? String(raw, "region"), ct);
        if (rate is { } price && images.Data is { Count: 1 })
        {
            var metadata = images.AdditionalProperties!["providerMetadata"].Deserialize<Dictionary<string, JsonElement>>();
            images.AdditionalProperties["providerMetadata"] = JsonSerializer.SerializeToElement(ReportedProviderCost.Attach(metadata, price));
        }
        return images;
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var operation = await RequireAsync(request.Model, "video-generation", ct);
        var schema = Property(Property(operation, "input_schema"), "properties");
        bool Has(string field) => Property(schema, field).ValueKind == JsonValueKind.Object;
        if (request.N is not (null or 1)) throw new ProviderRequestException("ModelRush accepts one video per generation.");
        var body = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, Controls);
        NativeMediaOptions.Set(body, "model", request.Model);
        if (!string.IsNullOrEmpty(request.Prompt)) NativeMediaOptions.Set(body, "prompt", request.Prompt);
        if (request.Duration is { } duration && (Has("duration") || schema.ValueKind != JsonValueKind.Object)) Default(body, "duration", duration);
        if (request.Resolution is { } resolution) Default(body, "resolution", resolution);
        if (request.AspectRatio is { } ratio) Default(body, "ratio", ratio);
        if (request.GenerateAudio is { } audio) Default(body, "audio", audio);
        if (request.Seed is { } seed) Default(body, "seed", seed);
        if (request.Fps is { } fps) Default(body, "fps", fps);
        var first = Has("image") && !Has("first_frame") ? "image" : "first_frame";
        if (request.Image is { } image) Default(body, first, Input(image, "image", false));
        foreach (var frame in request.FrameImages ?? [])
        {
            if (frame.FrameType is not ("first_frame" or "last_frame")) throw new ProviderRequestException("Invalid ModelRush frame type.");
            Default(body, frame.FrameType == "first_frame" ? first : "last_frame", Input(frame.Image, "image", false));
        }
        foreach (var group in (request.InputReferences ?? []).GroupBy(Family))
        {
            if (group.Key is not ("image" or "audio" or "video")) throw new ProviderRequestException("Expected image, audio or video references.");
            var files = group.Select(file => Input(file, group.Key, false)).ToList();
            if (group.Key == "video" && Has("video") && body.TryAdd("video", JsonSerializer.SerializeToElement(files[0]))) files.RemoveAt(0);
            if (files.Count > 0) Default(body, $"reference_{group.Key}s", files);
        }

        using var client = CreateClient();
        var (accepted, upstream) = await NativeHttp.PostJsonAsync(client, "videos/generations", body, Bearer(ApiKey()), headers, Json, ct, errorCode: Code);
        var route = PollPath(accepted, true);
        return new() { Operation = route, ProviderMetadata = Metadata(accepted), Response = new() { ModelId = request.Model,
            Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaderValues(upstream) } };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var prediction = operation.StartsWith(Predictions, StringComparison.Ordinal);
        var prefix = prediction ? Predictions : Videos;
        if (!operation.StartsWith(prefix, StringComparison.Ordinal) || !ValidId(operation[prefix.Length..]))
            throw new ProviderRequestException("Invalid ModelRush video operation.");
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Get, operation, null, "Bearer", ApiKey(), NoHeaders, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        if (String(body, "id") is { } id && id != operation[prefix.Length..]) throw new JsonException("Mismatched ModelRush job.");
        var status = String(body, "status");
        VideoOperationStatusResult result;
        if (status is "failed" or "cancelled" or "expired" || Property(body, "output_expired").ValueKind == JsonValueKind.True)
            result = new VideoOperationErrorResult { Error = Failure(body, ApiKey(), status == "completed" ? "ModelRush video expired." : $"ModelRush job {status}.") };
        else if (status == (prediction ? "succeeded" : "completed"))
        {
            var url = prediction ? OutputUrls(body).FirstOrDefault() : String(body, "video_url");
            using var delivery = CreateClient(Assets);
            result = await DownloadAsync(delivery, url ?? throw new JsonException("Missing ModelRush video."), null, ct);
        }
        else if (status == "queued" || status == (prediction ? "processing" : "in_progress")) result = new VideoOperationPendingResult();
        else throw new JsonException("Unexpected ModelRush video status.");
        result.ProviderMetadata = Metadata(body);
        result.Response = new() { ModelId = String(body, "model")!, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(response) };
        return result;
    }

    private Dictionary<string, JsonElement> Metadata(JsonElement body)
    {
        var metadata = ToObject(NativeMediaOptions.SafeResult(body, ApiKey()));
        foreach (var field in new[] { "poll_url", "video_url", "outputs", "error" }) metadata.Remove(field);
        return NativeMediaOptions.Metadata(Id, metadata);
    }
}
