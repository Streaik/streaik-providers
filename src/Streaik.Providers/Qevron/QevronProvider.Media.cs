using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeVideoMedia;

namespace Streaik.Providers;

internal sealed partial class QevronProvider
{
    private async Task<bool> IsDocumentAsync(ChatCompletionOptions request, CancellationToken ct)
        => request.Model is "spook-ocr" or "spook-detect" ||
            request.Messages.Any(m => m.Content.Parts?.Any(p => p is ChatMessageFilePart) == true) && await ResolveModeAsync(request.Model, ct) == 11;

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => await IsDocumentAsync(request, ct) ? await DocumentAsync(request, headers, ct) : await base.CompleteChatAsync(request, headers, ct);

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (await IsDocumentAsync(request, ct)) yield return NativeTextTask.Completed(await DocumentAsync(request, headers, ct));
        else await foreach (var part in base.StreamChatAsync(request, headers, ct)) yield return part;
    }

    private async Task<ChatCompletion> DocumentAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        NativeTextTask.Validate(request);
        var files = NativeDocumentChat.Read(request, false);
        if (files.Length != 1) throw new ProviderRequestException("Provide a single inline attachment.", 422);
        var file = files[0];
        using var client = CreateClient();
        var key = ApiKey();
        JsonElement raw;
        if (request.Model is "spook-ocr" or "spook-detect")
        {
            if (file.MediaType?.StartsWith("image/", StringComparison.Ordinal) != true) throw new ProviderRequestException("Expected an image.");
            var body = NativeDocumentChat.Options(request, Id, ["model", "image"]);
            NativeMediaOptions.Set(body, "model", request.Model);
            NativeMediaOptions.Set(body, "image", $"data:{file.MediaType};base64,{file.Base64}");
            raw = await NativeHttp.PostAsync<object, JsonElement>(client, request.Model == "spook-ocr" ? "vision/ocr" : "vision/detect",
                body, Bearer(key), headers, Json, ct);
        }
        else
        {
            using var form = EmbeddedAttachment.FromBase64(file.Base64!, file.MediaType, file.Filename).Multipart(fieldName: "file");
            form.Add(new StringContent(request.Model), "model");
            raw = await JsonAsync<JsonElement>(client, HttpMethod.Post, "parse/pdf", form, "Bearer", key, headers, ct);
        }
        var safe = NativeMediaOptions.SafeResult(raw, key);
        var text = String(safe, "markdown") ?? String(safe, "text") ?? (Property(safe, "detections") is { ValueKind: JsonValueKind.Array } detections
            ? detections.GetRawText() : throw new JsonException("Missing Qevron document result."));
        return NativeTextTask.Result(request.Model, Id, text, safe);
    }

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        using var delivery = CreateClient();
        return await CompatibleImageGeneration.GenerateInlineByDefaultAsync(client, delivery, Id, ApiKey(), request, headers, ct);
    }

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        var key = ApiKey();
        if (request.Model == "spook-background")
        {
            var images = new List<string>();
            foreach (var file in request.ImageFiles ?? []) images.Add(await CompatibleImageGeneration.DataImageAsync(file, ct));
            foreach (var image in request.Images ?? [])
                if (image.ImageUrl?.StartsWith("data:image/", StringComparison.Ordinal) == true) images.Add(image.ImageUrl);
                else throw new ProviderRequestException("Background editing requires inline images.", 422);
            if (images.Count is < 1 or > 2) throw new ProviderRequestException("Provide one image and optionally a replacement background.");
            var body = NativeMediaOptions.Read(Id, request.AdditionalProperties, new HashSet<string> { "model", "image" }, legacyMetadata: true);
            NativeMediaOptions.Set(body, "model", request.Model);
            NativeMediaOptions.Set(body, "image", images[0]);
            if (images.Count == 2) Default(body, "background_image", images[1]);
            Default(body, "mode", body.ContainsKey("background_image") ? "replace" : "remove");
            var raw = await NativeHttp.PostAsync<object, JsonElement>(client, "vision/background", body, Bearer(key), headers, Json, ct);
            var data = String(raw, "image") ?? throw new JsonException("Missing background result.");
            var imageData = EmbeddedAttachment.FromDataUrl(data, "result.png");
            return new() { Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), OutputFormat = "png", Data = [new() { B64Json = Convert.ToBase64String(imageData.Bytes) }] };
        }
        (request.AdditionalProperties ??= []).TryAdd("response_format", JsonSerializer.SerializeToElement("b64_json"));
        using var form = ImageMultipart(request, true, "image", "mask");
        var response = await JsonAsync<JsonElement>(client, HttpMethod.Post, "images/edits", form, "Bearer", key, headers, ct);
        var result = CompatibleImageGeneration.ReadResult(NativeMediaOptions.SafeResult(response, key), Id, "png", wrapProviderMetadata: true);
        if (request.AdditionalProperties["response_format"].ToString() != "url") await CompatibleImageGeneration.InlineImagesAsync(client, result, ct);
        return result;
    }

    private const string Jobs = "video/generations/jobs";
    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Image != null || request.InputReferences?.Any() == true || request.FrameImages?.Any() == true)
            throw new ProviderRequestException("Qevron video jobs accept text input.", 422);
        var body = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, Controls);
        if (request.Duration is { } duration) Default(body, "n_seconds", duration);
        if (request.N is { } count) Default(body, "n_variants", count);
        if (request.Resolution?.Split('x') is [var w, var h] && int.TryParse(w, out var width) && int.TryParse(h, out var height))
        {
            Default(body, "width", width);
            Default(body, "height", height);
        }
        using var client = CreateClient();
        return await AuthenticatedVideoJobs.StartAsync(client, Id, ApiKey(), Jobs, request, body, headers, ct);
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        return await AuthenticatedVideoJobs.PollAsync(client, Id, ApiKey(), operation, $"{Jobs}/{operation}",
            $"video/generations/{operation}/content/video", "succeeded", headers, ct);
    }
}
