using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class HedraProviderRegistration
{
    public static IServiceCollection AddHedra(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, HedraProvider.Id, "https://api.hedra.com/");
        PublicMediaDelivery.AddClient(services, HedraProvider.AssetClient);
        return services.AddProvider<HedraProvider>(HedraProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class HedraProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, "hedra", "v3/"), INativeChatOptionsProvider, IResponsesProvider, IMessagesProvider,
      IImageProvider, IStreamingImagesProvider, ISpeechProvider, IVideoProvider
{
    internal const string Id = "hedra";
    internal const string AssetClient = "hedra-assets";
    private const int MediaLimit = 24 * 1024 * 1024;
    private static readonly HashSet<string> MediaControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "stream", "partial_images", "stream_format", "input", "providerMetadata", "image", "mask", "response_format" };
    private readonly BearerTextEndpoints _text = new(clients, credentials, Id, prefix: "v3/",
        defaultAnthropicVersion: "2023-06-01", messagesPath: "anthropic/v1/messages");

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamResponseAsync(request, headers, ct);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamMessageAsync(request, headers, ct);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        using var client = CreateClient();
        var result = await NativeHttp.GetAsync<JsonElement>(client, "v3/models", MediaAuth(), ct);
        foreach (var item in Array(Property(result, "data")))
        {
            if (String(item, "id") is not { Length: > 0 } id) continue;
            var model = item.Deserialize<Model>(Json) ?? throw new JsonException("Invalid Hedra model.");
            model.Id = id;
            model.Name ??= id;
            model.OwnedBy ??= "Hedra";
            model.Type = String(item, "modality") switch
            {
                "audio" => "speech", "text" or "chat" => "language", { } modality => modality, _ => model.Type
            };
            if (Property(item, "context_length") is { ValueKind: JsonValueKind.Number } context && context.TryGetInt32(out var size)) model.ContextWindow = size;
            if (Property(item, "max_output_tokens") is { ValueKind: JsonValueKind.Number } output && output.TryGetInt32(out var tokens)) model.MaxTokens = tokens;
            yield return model;
        }
    }

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageAsync(request.Model, ImageInput(request.AdditionalProperties, request.Prompt, request.Size, request.N), headers, ct);

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var input = ImageInput(request.AdditionalProperties, request.Prompt, request.Size, request.N);
        if (!input.ContainsKey("images"))
        {
            var images = new List<object>();
            foreach (var file in request.ImageFiles ?? [])
            {
                using var form = new MultipartFormDataContent();
                AddFile(form, "file", file);
                images.Add(await UploadAsync(form, headers, ct));
            }
            foreach (var image in request.Images ?? [])
                images.Add(await MediaSourceAsync(image.ImageUrl, image.FileId, null, headers, ct));
            if (images.Count == 0) throw new ProviderRequestException("Hedra image editing requires an input image.");
            input["images"] = JsonSerializer.SerializeToNode(images, Json);
        }
        return await ImageAsync(request.Model, input, headers, ct);
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (request.N is not (null or 1)) throw new ProviderRequestException("Hedra image streaming requires one image.");
        yield return NativeMediaOptions.CompletedImage(await GenerateImageAsync(request, headers, ct), edit: false);
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (request.N is not (null or 1)) throw new ProviderRequestException("Hedra image streaming requires one image.");
        yield return NativeMediaOptions.CompletedImage(await EditImageAsync(request, headers, ct), edit: true);
    }

    private static JsonObject ImageInput(IReadOnlyDictionary<string, JsonElement>? options, string? prompt, string? size, int? n)
        => Input(options, ("prompt", prompt), ("resolution", size), ("num_outputs", n));

    private async Task<OpenAIImagesResponse> ImageAsync(string model, JsonObject input, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await RunJobAsync(model, input, headers, ct);
        var assets = await DownloadAsync(result, "image/png", ct);
        return new() { Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), OutputFormat = assets[0].Mime.Split('/')[1] switch { "jpg" => "jpeg", var format => format },
            Data = assets.Select(asset => new OpenAIImageData { B64Json = asset.Data }).ToList(),
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(JobMetadata(result), Json) } };
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var input = Input(request.AdditionalProperties, ("text", request.Input), ("voice_id", request.Voice),
            ("output_format", request.ResponseFormat), ("instructions", request.Instructions), ("speed", request.Speed));
        var result = await RunJobAsync(request.Model, input, headers, ct);
        var assets = await DownloadAsync(result, "audio/mpeg", ct, firstOnly: true);
        var audio = new ByteArrayContent(Convert.FromBase64String(assets[0].Data));
        audio.Headers.ContentType = new(assets[0].Mime);
        return new SpeechProviderResponse(audio, JobMetadata(result));
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var input = Input(request.ProviderOptions?.TryGetValue(Id, out var native) == true ? new Dictionary<string, JsonElement> { [Id] = native } : null,
            ("prompt", request.Prompt), ("resolution", request.Resolution), ("aspect_ratio", request.AspectRatio),
            ("duration_ms", request.Duration is { } duration ? (long)duration * 1000 : null), ("fps", request.Fps), ("seed", request.Seed),
            ("num_outputs", request.N), ("generate_audio", request.GenerateAudio));
        if (!input.ContainsKey("start_image") && request.Image is { } file)
        {
            var value = file is VideoFileUrl url ? url.Url : file.Data;
            var source = await MediaSourceAsync(value, file.Type == "file_id" ? value : null, file.MediaType ?? "image/png", headers, ct);
            input["start_image"] = JsonSerializer.SerializeToNode(source, Json);
        }
        var result = await SubmitAsync(request.Model, input, headers, ct);
        var reference = new JobReference(JobId(result), request.Model);
        return new() { Operation = WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(reference, Json)),
            ProviderMetadata = JobMetadata(result), Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow } };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        JobReference reference;
        try { reference = JsonSerializer.Deserialize<JobReference>(WebEncoders.Base64UrlDecode(operation), Json) ?? throw new JsonException(); }
        catch (Exception ex) when (ex is FormatException or JsonException) { throw new ProviderRequestException("Invalid Hedra job reference."); }
        var result = await RetrieveAsync(reference.Id, headers, ct);
        var metadata = JobMetadata(result);
        VideoOperationStatusResult status = String(result, "status") switch
        {
            "IN_QUEUE" or "IN_PROGRESS" => new VideoOperationPendingResult(),
            "FAILED" => new VideoOperationErrorResult { Error = JobError(result) },
            "COMPLETED" => new VideoOperationCompletedResult {
                Videos = (await DownloadAsync(result, "video/mp4", ct)).Select(asset => new VideoOperationVideoData
                    { Type = "base64", Data = asset.Data, MediaType = asset.Mime }).ToList() },
            _ => throw new JsonException("Unrecognized Hedra job status.")
        };
        status.ProviderMetadata = metadata;
        status.Response = new() { ModelId = String(result, "model") ?? reference.Model, Timestamp = DateTime.UtcNow };
        return status;
    }

    private static JsonObject Input(IReadOnlyDictionary<string, JsonElement>? options, params (string Name, object? Value)[] fields)
    {
        // Hedra accepts either flat native input fields or an explicit input object. Typed fields win when supplied.
        var reserved = new HashSet<string>(MediaControls, StringComparer.OrdinalIgnoreCase);
        reserved.UnionWith(fields.Where(field => field.Value is not null).Select(field => field.Name));
        var native = NativeMediaOptions.Read(Id, options, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        if (native.TryGetValue("input", out var explicitInput))
        {
            if (explicitInput.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("Hedra input must be an object.");
            native = explicitInput.EnumerateObject().ToDictionary(field => field.Name, field => field.Value);
        }
        var result = ToObject(NativeMediaOptions.Read(Id, native, reserved));
        foreach (var (name, value) in fields)
            if (value is not null) result[name] = JsonSerializer.SerializeToNode(value, Json);
        return result;
    }

    private async Task<object> UploadAsync(MultipartFormDataContent form, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Post, "v3/files", form, "Key", ApiKey(), headers, ct);
        var result = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        return new { source = "url", url = String(result, "url") ?? throw new JsonException("Hedra upload returned no URL.") };
    }

    private async Task<object> MediaSourceAsync(string? value, string? fileId, string? mediaType,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(fileId)) return new { source = "asset", asset_id = fileId };
        if (string.IsNullOrWhiteSpace(value)) throw new ProviderRequestException("Missing Hedra input image.");
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http")
            return new { source = "url", url = value }; // Hedra fetches this; the gateway doesn't.
        using var form = new MultipartFormDataContent();
        AddDataImage(form, "file", mediaType is null || value.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            ? value : $"data:{mediaType};base64,{value}");
        return await UploadAsync(form, headers, ct);
    }

    private async Task<JsonElement> RunJobAsync(string model, JsonObject input, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var job = JobId(await SubmitAsync(model, input, headers, ct));
        for (var attempt = 0; attempt < 90; attempt++)
        {
            var result = await RetrieveAsync(job, headers, ct);
            switch (String(result, "status"))
            {
                case "COMPLETED": return result;
                case "FAILED": throw new ProviderRequestException(JobError(result), 502);
                case "IN_QUEUE" or "IN_PROGRESS": await Task.Delay(TimeSpan.FromSeconds(2), ct); break;
                default: throw new JsonException("Unrecognized Hedra job status.");
            }
        }
        throw new ProviderRequestException("Hedra job did not complete in time.", 504);
    }

    private async Task<JsonElement> SubmitAsync(string model, JsonObject input, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.PostAsync<object, JsonElement>(client, $"v3/models/{PathSegment(model)}", new { input }, MediaAuth(), headers, Json, ct);
    }

    private async Task<JsonElement> RetrieveAsync(string job, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Get, $"v3/jobs/{PathSegment(job)}", null, "Key", ApiKey(), headers, ct);
        return await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
    }

    private Action<System.Net.Http.Headers.HttpRequestHeaders> MediaAuth()
    {
        var key = ApiKey();
        return headers => headers.Authorization = new("Key", key);
    }

    private async Task<List<(string Data, string Mime)>> DownloadAsync(JsonElement result, string fallback, CancellationToken ct, bool firstOnly = false)
    {
        var outputs = Array(Property(result, "outputs"));
        var remaining = MediaLimit;
        var assets = new List<(string Data, string Mime)>();
        using var client = CreateClient(AssetClient);
        foreach (var output in outputs)
        {
            var url = String(output, "url") ?? throw new JsonException("Hedra output has no URL.");
            var declared = String(output, "content_type");
            var mediaType = declared?.StartsWith(fallback[..(fallback.IndexOf('/') + 1)], StringComparison.OrdinalIgnoreCase) == true ? declared : fallback;
            var asset = await PublicMediaDelivery.DownloadAsync(client, url, mediaType, remaining, ct);
            assets.Add(asset);
            remaining -= asset.Data.Length / 4 * 3 - (asset.Data.EndsWith("==", StringComparison.Ordinal) ? 2 : asset.Data.EndsWith('=') ? 1 : 0);
            if (firstOnly) break;
        }
        return assets.Count != 0 ? assets : throw new JsonException("Hedra job returned no outputs.");
    }

    private static Dictionary<string, JsonElement> JobMetadata(JsonElement result)
    {
        var raw = ToObject(result);
        // Presigned URLs convey access to the asset; the existing contracts already include the downloaded data.
        if (raw["outputs"] is JsonArray outputs)
            foreach (var output in outputs.OfType<JsonObject>()) output.Remove("url");
        return NativeMediaOptions.Metadata(Id, raw);
    }

    private static string JobId(JsonElement result) => String(result, "job_id") is { Length: > 0 } id ? id : throw new JsonException("Hedra returned no job ID.");
    private static string JobError(JsonElement result) => ProviderErrorText.Message(result) ?? "Hedra job failed.";
    private static string PathSegment(string? value) => !string.IsNullOrWhiteSpace(value) && value is not ("." or "..") ? Uri.EscapeDataString(value)
        : throw new ProviderRequestException("Invalid Hedra model or job ID.");
    private sealed record JobReference(string Id, string Model);
}
