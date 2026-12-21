using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class AmanaiProvider : IImageModelRoutingProvider, ISpeechProvider, ITranscriptionProvider,
    INativeAudioTranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Assets = "amanai-assets";
    private const string Speech = "amanai/grok-voice-tts";
    private const int AudioLimit = 20 * 1024 * 1024;
    private readonly CompatibleTranscriptionEndpoints transcription = new(clients, credentials, Id, "audio/transcriptions",
        includeResponseMetadata: true, acceptPlainText: true, sanitizeResponseMetadata: true, bracketBatchArrays: false,
        prepareFields: ValidateTranscriptionFields);

    private static bool IsFileTranscription(string model) => model is "amanai/grok-voice-transcribe-1.0" or "amanai/grok-voice-transcribe-2.0" or "amanai/muse-voice-transcribe-1.0";
    private static bool IsImage(string model) => model is "amanai/gpt-5.6-luna-image" or "amanai/gpt-5.6-sol-image" or "amanai/gpt-5.6-terra-image"
        or "amanai/grok-imagine-image" or "amanai/grok-imagine-image-2.0" or "amanai/muse-image-1.0";

    public bool IsSpeechModel(string model) => model == Speech;
    public bool IsTranscriptionModel(string model) => IsFileTranscription(model);
    public Task<bool> IsImageModelAsync(string model, CancellationToken ct) => Task.FromResult(IsImage(model));

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        body.Remove("stream");
        body.Remove("partial_images");
        using var content = JsonContent.Create(body, options: Json);
        return await ImagesAsync("images/generations", content, Field(body, "response_format"),
            request.OutputFormat, headers, ct);
    }

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        body.Remove("images");
        body.Remove("mask");
        body.Remove("stream");
        body.Remove("partial_images");
        if (request.Mask is not null || request.MaskFile is not null) throw new ProviderRequestException("Amanai image editing does not document a mask input.", 422);
        using var form = new MultipartFormDataContent();
        var hasImages = request.ImageFiles?.Length > 0 || request.Images?.Length > 0;
        if (hasImages && body.ContainsKey("image_file_ids")) throw new ProviderRequestException("Choose either uploaded images or image_file_ids.", 422);
        if (hasImages)
        {
            AddFields(form, ToObject(body));
            foreach (var file in request.ImageFiles ?? []) AddFile(form, "image", file);
            foreach (var image in request.Images ?? []) AddDataImage(form, "image", image.ImageUrl);
        }
        using var jsonBody = hasImages ? null : JsonContent.Create(body, options: Json);
        return await ImagesAsync("images/edits", (HttpContent?)jsonBody ?? form, Field(body, "response_format"),
            request.OutputFormat, headers, ct);
    }

    private async Task<OpenAIImagesResponse> ImagesAsync(string path, HttpContent content, string? format, string? encoding,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        var key = ApiKey();
        using var upstream = await SendAsync(client, HttpMethod.Post, path, content, "Bearer", key, headers, ct);
        var body = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct), key);
        var result = CompatibleImageGeneration.ReadResult(body, Id, encoding ?? "png", wrapProviderMetadata: true);
        if (format != "url")
        {
            using var delivery = CreateClient(Assets);
            await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
        }
        return result;
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Select an Amanai speech model.", 422);
        var body = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        body.Remove("stream_format");
        body.Remove("stream");
        using var client = CreateClient();
        return await SendAsync(client, HttpMethod.Post, "audio/speech", JsonContent.Create(body, options: Json), "Bearer", ApiKey(), headers, ct);
    }

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        RequireTranscriptionModel(model);
        if (audio.CanSeek && audio.Length - audio.Position > AudioLimit) throw new ProviderRequestException("Amanai audio uploads are limited to 20 MiB.", 413);
        return transcription.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);
    }

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        RequireTranscriptionModel(model);
        if (request["stream"] == "true") throw new ProviderRequestException("Amanai file transcription does not support streaming.", 422);
        if (request.Files.Count != 1 || request.Files.GetFile("file") is not { Length: > 0 } file)
            throw new ProviderRequestException("Amanai requires exactly one audio file.");
        if (file.Length > AudioLimit) throw new ProviderRequestException("Amanai audio uploads are limited to 20 MiB.", 413);
        return transcription.NativeAsync(model, request, headers, ct);
    }

    private static void RequireTranscriptionModel(string model)
    {
        if (!IsFileTranscription(model)) throw new ProviderRequestException("Select an Amanai file transcription model.", 422);
    }

    private static void ValidateTranscriptionFields(Dictionary<string, JsonElement> fields)
    {
        if (fields.Keys.Any(name => name is "prompt" or "temperature" or "translate" or "translation"))
            throw new ProviderRequestException("Amanai file transcription does not support prompting, temperature, or translation.", 422);
    }

    private static string? Field(Dictionary<string, JsonElement> fields, string name)
        => fields.GetValueOrDefault(name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
}
