using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class InferencePortAIProvider
{
    internal static decimal? AudioCost(HttpResponseMessage response)
        => response.Headers.TryGetValues(Charge, out var values) ? ReadCharge(values.FirstOrDefault()) : null;

    private static void FileOnly(Dictionary<string, JsonElement> fields)
    {
        if (fields.Keys.Any(k => k is "url" or "audio_url" or "file_url" or "source_url" or "storage_path"))
            throw new ProviderRequestException("InferencePort transcription requires an uploaded file.");
    }

    protected override void PrepareSpeech(AudioSpeechRequest request, Dictionary<string, JsonElement> body)
    {
        if (body.Keys.Any(k => k is "clone" or "reference_audio" or "voice_clone"))
            throw new ProviderRequestException("Voice cloning is not supported.", 422);
    }

    public override async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Audio generation requires text input.");
        var effects = false;
        try
        {
            var models = await FetchModelsAsync(key, ct);
            effects = Array(Property(models, "data")).Any(row => String(row, "id") == request.Model && Has(row, "capabilities", "music_sfx"));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            // Explicit speech models and aliases still work when public discovery is unavailable.
        }
        HttpResponseMessage response;
        if (effects)
        {
            var fields = MediaJobs.Options(Id, request.AdditionalProperties, "duration_seconds");
            Set(fields, "prompt", request.Input);
            using var client = CreateClient();
            response = await SendAsync(client, HttpMethod.Post, "audio/generations", JsonContent.Create(fields), "Bearer", key, headers, ct);
        }
        else response = await base.SpeakAsync(request, headers, ct);
        using (response)
        {
            var usage = new Dictionary<string, object>();
            if (AudioCost(response) is { } cost) usage["payg_credits_charged"] = cost;
            if (response.Headers.TryGetValues("X-Payg-Units", out var units)) usage["payg_units"] = units.First();
            if (response.Headers.TryGetValues("X-Payg-Unit-Label", out var label)) usage["payg_unit_label"] = label.First();
            var safe = SafeResult(JsonSerializer.SerializeToElement(new { usage }), key);
            var metadata = ReportedProviderCost.Attach(Metadata(Id, safe), ResponseCost(safe));
            var result = new SpeechProviderResponse(response.Content, metadata)
                { Usage = NativeUsage(safe), ResponseBody = safe, ResponseHeaders = BillingHeaders(response) };
            response.Content = null;
            return result;
        }
    }

    private static Dictionary<string, JsonElement> ImageFields<T>(T request)
    {
        var fields = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        fields.Remove("stream");
        fields.Remove("partial_images");
        return fields;
    }

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var content = JsonContent.Create(ImageFields(request));
        return await ImagesAsync("images/generations", content, headers, ct);
    }

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = ImageFields(request);
        if (request.MaskFile is not null || request.Mask is not null) throw new ProviderRequestException("InferencePort does not document masked edits.", 422);
        if (request.ImageFiles is not { Length: > 0 })
        {
            using var content = JsonContent.Create(fields);
            return await ImagesAsync("images/edits", content, headers, ct);
        }
        using var form = new MultipartFormDataContent();
        fields.Remove("images");
        AddFields(form, ToObject(fields));
        var field = request.ImageFiles.Length + (request.Images?.Length ?? 0) > 1 ? "image[]" : "image";
        foreach (var file in request.ImageFiles) AddFile(form, field, file);
        foreach (var image in request.Images ?? []) AddDataImage(form, field, image.ImageUrl);
        return await ImagesAsync("images/edits", form, headers, ct);
    }

    private async Task<OpenAIImagesResponse> ImagesAsync(string path, HttpContent content, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        using var client = CreateClient();
        var body = SafeResult(await JsonAsync<JsonElement>(client, HttpMethod.Post, path, content, "Bearer", key, headers, ct), key);
        var mime = String(Array(Property(body, "data")).FirstOrDefault(), "mime_type");
        return CompatibleImageGeneration.ReadInlineResult(body, Id, mime?.StartsWith("image/") == true ? mime[6..] : "png");
    }

    internal async Task<(string Id, VideoOperationCompletedResult Result)> GenerateVideoAsync(VideoRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.InputReferences?.Any() == true || request.N is > 1 || string.IsNullOrWhiteSpace(request.Prompt))
            throw new ProviderRequestException("InferencePort video requires a prompt and supports one starting image.", 422);
        var fields = ReadScoped(Id, request.ProviderOptions, NativeVideoMedia.Controls);
        Set(fields, "model", request.Model);
        Set(fields, "prompt", request.Prompt);
        if (request.Duration is { } duration) NativeVideoMedia.Default(fields, "seconds", duration);
        if (request.Resolution is { } resolution) NativeVideoMedia.Default(fields, "size", resolution);
        if (request.Image is { } image) Set(fields, "input_reference", new { image_url = NativeVideoMedia.Input(image, "image", true) });
        var key = ApiKey();
        using var client = CreateClient();
        var (created, _) = await NativeHttp.PostJsonAsync(client, "videos", fields, Bearer(key), headers, Json, ct);
        var id = String(created, "id");
        if (id is null || !NativeVideoMedia.ValidId(id)) throw new JsonException("Invalid InferencePort video ID.");
        var path = "videos/" + id;
        var completed = await MediaJobs.PollAsync(created, state => String(state, "status") switch
        {
            "pending" or "processing" => 3,
            "completed" => null,
            "failed" => throw new UpstreamHttpException(HttpStatusCode.BadGateway, NativeVideoMedia.Failure(state, key, "Video generation failed.")),
            _ => throw new JsonException("Unexpected video job state.")
        }, (_, token) => NativeHttp.GetAsync<JsonElement>(client, path, Bearer(key), token), clock ?? TimeProvider.System, ct);

        // The authorized content endpoint redirects to a signed object. Never send the API key to the object host.
        using var message = new HttpRequestMessage(HttpMethod.Get, path + "/content");
        message.Headers.Authorization = new("Bearer", key);
        using var redirect = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
        if (redirect.StatusCode != HttpStatusCode.SeeOther)
        {
            await NativeHttp.EnsureSuccessAsync(redirect, message, client.DefaultRequestHeaders, ct);
            throw new JsonException("Expected a completed video redirect.");
        }
        if (redirect.Headers.Location is not { IsAbsoluteUri: true } location || location.AbsoluteUri.Contains(key, StringComparison.Ordinal))
            throw new JsonException("Invalid video download location.");
        using var assets = CreateClient(Assets);
        var result = await NativeVideoMedia.DownloadAsync(assets, location.AbsoluteUri, "mp4", ct);
        result.Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow };
        result.ProviderMetadata = Metadata(Id, SafeResult(completed, key));
        return (id, result);
    }
}
