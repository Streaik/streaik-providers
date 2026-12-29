using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class HopscotchLabsProvider : IImageModelRoutingProvider, INativeAudioSpeechProvider,
    ITranscriptionProvider, IRawAudioTranscriptionProvider
{
    private const int UploadLimit = 8 * 1024 * 1024;
    private readonly CompatibleTranscriptionEndpoints transcription = new(clients, credentials, Id, "audio/transcriptions",
        includeResponseMetadata: true, batchResponseFormat: null, translationPath: "audio/translations", sanitizeResponseMetadata: true,
        acceptPlainText: true, acceptSubtitles: true, legacyMetadata: true, responseHeaders: AudioHeaders,
        errorCode: ErrorCode, maxMultipartBytes: UploadLimit);

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct)
        => (await ResolveAsync(model, ct)).Types().FirstOrDefault() == "image";

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        body.Remove("stream");
        body.Remove("partial_images");
        body.TryAdd("response_format", JsonSerializer.SerializeToElement("b64_json"));
        using var content = JsonContent.Create(body, options: Json);
        return await ImagesAsync("images/generations", content, request.OutputFormat, body["response_format"].ToString() == "url", headers, ct);
    }

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        foreach (var name in new[] { "images", "image", "mask", "stream", "partial_images" }) fields.Remove(name);
        using var form = new MultipartFormDataContent();
        AddFields(form, ToObject(fields));
        foreach (var file in request.ImageFiles ?? []) AddFile(form, "image", file);
        foreach (var image in request.Images ?? []) AddDataImage(form, "image", image.ImageUrl);
        if (request.MaskFile is { } fileMask) AddFile(form, "mask", fileMask);
        if (request.Mask is { } mask) AddDataImage(form, "mask", mask.ImageUrl);
        if (form.Headers.ContentLength > UploadLimit) throw new ProviderRequestException("Image edit exceeds 8 MiB.", 413);
        return await ImagesAsync("images/edits", form, request.OutputFormat, fields.GetValueOrDefault("response_format").ToString() == "url", headers, ct);
    }

    private async Task<OpenAIImagesResponse> ImagesAsync(string path, HttpContent content, string? format, bool url,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Post, path, content, "Bearer", ApiKey(), headers, ct, ErrorCode);
        var raw = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), ApiKey());
        var result = CompatibleImageGeneration.ReadResult(raw, Id, format ?? "png", wrapProviderMetadata: true);
        if (!url)
        {
            using var delivery = CreateClient(Assets);
            await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
        }
        var usage = Property(raw, "usage");
        if (result.Usage is { } tokens && Property(usage, "prompt_tokens") is { ValueKind: JsonValueKind.Number } input && input.TryGetInt32(out var prompt))
            tokens.InputTokens = prompt;
        if (result.Usage is { } output && Property(usage, "completion_tokens") is { ValueKind: JsonValueKind.Number } count && count.TryGetInt32(out var generated))
            output.OutputTokens = generated;
        var receipt = await ReceiptAsync(response, ct);
        var metadata = result.AdditionalProperties!["providerMetadata"].Deserialize<Dictionary<string, JsonElement>>()!;
        result.AdditionalProperties["providerMetadata"] = JsonSerializer.SerializeToElement(ReportedProviderCost.Attach(metadata, receipt.Cost));
        return ImageProviderUsage.Capture(result, metadata[Id], AudioHeaders(response), usage);
    }

    public Task<HttpResponseMessage> SpeakNativeAsync(string model, JsonElement request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var speech = request.Deserialize<AudioSpeechRequest>(Json) ?? throw new JsonException("Missing speech request.");
        speech.Model = model;
        return SpeakAsync(speech, headers, ct);
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        if (request.StreamFormat is not (null or "audio") || body.GetValueOrDefault("stream").ValueKind == JsonValueKind.True)
            throw new ProviderRequestException("Hopscotch speech returns binary audio.", 422);
        body.Remove("stream_format");
        body.Remove("stream");
        using var client = CreateClient();
        using var content = JsonContent.Create(body, options: Json);
        using var response = await SendAsync(client, HttpMethod.Post, "audio/speech", content, "Bearer", ApiKey(), headers, ct, ErrorCode);
        await response.Content.LoadIntoBufferAsync(64 * 1024 * 1024, ct);
        var receipt = await ReceiptAsync(response, ct);
        var metadata = ReportedProviderCost.Attach(NativeMediaOptions.Metadata(Id, receipt.Evidence), receipt.Cost);
        return SpeechProviderResponse.TakeAudio(response, body, metadata);
    }

    private static Dictionary<string, string> AudioHeaders(HttpResponseMessage response)
    {
        var safe = NativeHttp.SafeResponseMetadataHeaders(response);
        if (response.Headers.TryGetValues(RequestId, out var values) && values.ToArray() is [var id] && id.Length <= 256) safe[RequestId] = id;
        return safe;
    }

    private async Task<string> AudioModelAsync(string model, CancellationToken ct)
    {
        if (model.EndsWith("/translate", StringComparison.Ordinal)) return model;
        var offer = await ResolveAsync(model, ct);
        return offer.Translation && !offer.Transcription ? model + "/translate" : model;
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        model = await AudioModelAsync(model, ct);
        var result = await transcription.TranscribeAsync(model, audio, mediaType, fileName,
            model.EndsWith("/translate", StringComparison.Ordinal) ? null : language, options, headers, ct);
        var id = result.Response?.Headers?.TryGetValue(RequestId, out var requestId) == true ? requestId : null;
        var receipt = await LookupReceiptAsync(id, ct, default, new());
        result.ProviderMetadata = ReportedProviderCost.Attach(result.ProviderMetadata, receipt.Cost);
        return result;
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request["stream"] == "true") throw new ProviderRequestException("Hopscotch transcription is not streamed.", 422);
        return await transcription.NativeAsync(await AudioModelAsync(model, ct), request, headers, ct, bracketArrays: true);
    }

    internal async Task<decimal?> TranscriptionCostAsync(HttpResponseMessage response, CancellationToken ct)
        => (await ReceiptAsync(response, ct)).Cost;
}
