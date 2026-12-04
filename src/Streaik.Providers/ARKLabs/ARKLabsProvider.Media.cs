using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class ARKLabsProvider : IImageModelRoutingProvider, IStreamingImagesProvider, ISpeechProvider,
    INativeAudioTranscriptionProvider, ITranscriptionProvider
{
    private readonly CompatibleTranscriptionEndpoints _transcription = new(clients, credentials, Id, "audio/transcriptions",
        includeResponseMetadata: true, batchResponseFormat: "json", parseSubRip: true);

    public Task<bool> IsImageModelAsync(string model, CancellationToken ct) => Task.FromResult(IsImageModel(model));

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => GenerateAsync(request, headers, inline: false, ct);

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("ARKLabs does not support image edits.", 422);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateAsync(request, headers, inline: true, ct), edit: false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("ARKLabs does not support image edits.", 422);

    private async Task<OpenAIImagesResponse> GenerateAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, bool inline, CancellationToken ct)
    {
        var payload = NativeOptionsPayload.Build(request, Id, Json);
        payload.Remove("stream");
        payload.Remove("partial_images");
        payload.TryAdd("response_format", JsonSerializer.SerializeToElement("b64_json"));
        using var client = CreateClient();
        var (body, _) = await NativeHttp.PostJsonAsync(client, "images/generations", payload, ChatAuth(), headers, Json, ct);
        var result = CompatibleImageGeneration.ReadResult(body, Id, request.OutputFormat ?? "png");
        if (inline || request.ResponseFormat != "url") await InlineImagesAsync(result, ct);
        return result;
    }

    internal async Task InlineImagesAsync(OpenAIImagesResponse result, CancellationToken ct)
    {
        using var delivery = CreateClient(Assets);
        await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = NativeOptionsPayload.Build(request, Id, Json);
        var format = SpeechWire.Format(request.ResponseFormat);
        NativeMediaOptions.Set(payload, "response_format", format);
        return await SpeechWire.SendAsync(CreateClient(), Id, payload, ChatAuth(), headers, format, request.StreamFormat == "sse", ct);
    }

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcription.NativeAsync(model, request, headers, ct, emulateStreaming: true);

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcription.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);
}
