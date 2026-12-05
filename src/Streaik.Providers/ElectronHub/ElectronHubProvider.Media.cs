using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.ElectronHub;

internal sealed partial class ElectronHubProvider : IImageProvider, IStreamingImagesProvider, IStreamingSpeechProvider,
    ITranscriptionProvider, INativeAudioTranscriptionProvider
{
    private readonly CompatibleTranscriptionEndpoints _transcription = new(clients, credentials, Id, "audio/transcriptions",
        includeResponseMetadata: true, batchResponseFormat: null, sanitizeResponseMetadata: true);

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true);
        payload.Remove("stream");
        NativeMediaOptions.Set(payload, "stream_format", "audio");
        var auth = ChatAuth();
        return SpeechWire.SendAsync(CreateClient(), Id, payload, auth, headers, SpeechWire.Format(request.ResponseFormat), false, ct);
    }

    // Upstream returns audio bytes; the gateway wraps the batch response in the existing SSE format.
    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcription.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcription.NativeAsync(model, request, headers, ct, emulateStreaming: true, bracketArrays: true);

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = ImagePayload(request);
        return SendImagesAsync("images/generations", JsonContent.Create(payload, options: Json), request.OutputFormat, headers, ct);
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = ImagePayload(request);
        foreach (var name in payload.Keys.Where(name => name.Equals("image", StringComparison.OrdinalIgnoreCase)
            || name.Equals("image[]", StringComparison.OrdinalIgnoreCase) || name.Equals("mask[]", StringComparison.OrdinalIgnoreCase)
            || request.MaskFile is not null && name.Equals("mask", StringComparison.OrdinalIgnoreCase)).ToArray()) payload.Remove(name);
        return SendImagesAsync("images/edits", EditContent(request, payload), request.OutputFormat, headers, ct);
    }

    private static Dictionary<string, JsonElement> ImagePayload<T>(T request)
    {
        var payload = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true);
        foreach (var name in payload.Keys.Where(name => name.Equals("partial_images", StringComparison.OrdinalIgnoreCase)).ToArray()) payload.Remove(name);
        NativeMediaOptions.Set(payload, "stream", false);
        return payload;
    }

    private static HttpContent EditContent(OpenAIImageEditRequest request, Dictionary<string, JsonElement> fields)
    {
        if (request.ImageFiles is not { Length: > 0 } && request.MaskFile is null) return JsonContent.Create(fields, options: Json);
        var form = new MultipartFormDataContent();
        try
        {
            AddFields(form, ToObject(fields));
            foreach (var file in request.ImageFiles ?? []) AddFile(form, "image[]", file);
            if (request.MaskFile is { } mask) AddFile(form, "mask", mask);
            return form;
        }
        catch { form.Dispose(); throw; }
    }

    private async Task<OpenAIImagesResponse> SendImagesAsync(string path, HttpContent content, string? format,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using (content)
        {
            var key = ApiKey();
            using var client = CreateClient();
            using var upstream = await SendAsync(client, HttpMethod.Post, path, content, "Bearer", key, headers, ct);
            var raw = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
            var result = CompatibleImageGeneration.ReadResult(NativeMediaOptions.SafeResult(raw, key), Id, format ?? "png", wrapProviderMetadata: true);
            // Preserve provider diagnostics with known transport fields separated from the body.
            var metadata = ToObject(Property(result.AdditionalProperties!["providerMetadata"], Id));
            metadata.TryAdd("headers", JsonSerializer.SerializeToNode(NativeHttp.SafeResponseMetadataHeaders(upstream), Json));
            result.AdditionalProperties["providerMetadata"] = JsonSerializer.SerializeToElement(NativeMediaOptions.Metadata(Id, metadata), Json);
            return result;
        }
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamBatchAsync(GenerateImageAsync(request, headers, ct), false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamBatchAsync(EditImageAsync(request, headers, ct), true, ct);

    private async IAsyncEnumerable<JsonElement> StreamBatchAsync(Task<OpenAIImagesResponse> pending, bool edit, [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await pending;
        await InlineImagesAsync(result, ct);
        await foreach (var part in CompatibleImageGeneration.CompleteBatchAsync(Task.FromResult(result), edit, ct)) yield return part;
    }

    internal async Task InlineImagesAsync(OpenAIImagesResponse result, CancellationToken ct)
    {
        using var delivery = CreateClient(Assets);
        await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
    }
}
