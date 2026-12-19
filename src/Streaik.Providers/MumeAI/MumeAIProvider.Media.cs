using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.MumeAI;

internal sealed partial class MumeAIProvider
{
    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        if (string.IsNullOrWhiteSpace(request.Voice)) throw new ProviderRequestException("MumeAI speech requires a voice.");
        payload.Remove("stream_format");
        payload.Remove("stream");
        payload.Remove("instructions");
        var key = ApiKey();
        return SpeechWire.SendAsync(CreateClient(), Id, payload, Bearer(key), headers, SpeechWire.Format(request.ResponseFormat), false, ct,
            responseMetadata: upstream =>
            {
                var mediaUrl = Header(upstream, "X-Media-Url");
                var metadata = JsonSerializer.SerializeToElement(new
                {
                    generationId = Header(upstream, "X-Generation-Id"), mediaUrl,
                    headers = NativeHttp.SafeResponseMetadataHeaders(upstream)
                }, Json);
                return Metadata(Id, SafeMediaResult(metadata, key, mediaUrl is null ? [] : [mediaUrl]));
            });
    }

    // The upstream returns binary audio; the gateway frames it when the client requests SSE.
    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcription.NativeAsync(model, request, headers, ct, emulateStreaming: true);

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await _transcription.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);
        if (result.DurationInSeconds is null && result.ProviderMetadata?.TryGetValue(Id, out var raw) == true
            && Property(Property(raw, "usage"), "seconds") is { ValueKind: JsonValueKind.Number } seconds && seconds.TryGetDouble(out var duration))
            result.DurationInSeconds = duration;
        return result;
    }

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => GenerateAsync(NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true),
            request.ResponseFormat == "url" && request.Stream != true, request.OutputFormat, headers, ct);

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw UnsupportedEdit();

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateAsync(NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true),
            false, request.OutputFormat, headers, ct), false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw UnsupportedEdit();

    internal Task<OpenAIImagesResponse> GenerateWithReferencesAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Mask is not null) throw new ProviderRequestException("MumeAI does not support image masks.", 422);
        var fields = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        fields.Remove("images");
        Set(fields, "input_references", (request.Images ?? []).Select(image => new
        {
            type = "image_url", image_url = new { url = image.ImageUrl ?? throw new ProviderRequestException("MumeAI requires image URLs or inline images.", 422) }
        }).ToArray());
        return GenerateAsync(fields, false, request.OutputFormat, headers, ct);
    }

    private async Task<OpenAIImagesResponse> GenerateAsync(Dictionary<string, JsonElement> fields, bool urls, string? format,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        foreach (var name in fields.Keys.Where(name => name.Equals("stream", StringComparison.OrdinalIgnoreCase)
            || name.Equals("partial_images", StringComparison.OrdinalIgnoreCase)).ToArray()) fields.Remove(name);
        Set(fields, "response_format", urls ? "url" : "b64_json");
        var key = ApiKey();
        using var client = CreateClient();
        var (raw, _) = await NativeHttp.PostJsonAsync(client, "images/generations", fields, Bearer(key), headers, Json, ct);
        var result = CompatibleImageGeneration.ReadResult(SafeResult(raw, key), Id, format ?? "png", wrapProviderMetadata: true);
        if (urls) return result;

#pragma warning disable CS0618 // The provider may return a data URL instead of b64_json.
        foreach (var image in result.Data ?? [])
            if (string.IsNullOrWhiteSpace(image.B64Json) && image.Url is { } url && url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)
                && url.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase) is > 11 and var separator)
            {
                result.OutputFormat = url[11..separator];
                image.B64Json = url[(separator + 8)..];
                image.Url = null;
            }
#pragma warning restore CS0618

        using var assets = CreateClient(Assets);
        await CompatibleImageGeneration.InlineImagesAsync(assets, result, ct);
        if (result.Data?.Any(image => string.IsNullOrWhiteSpace(image.B64Json)) == true) throw new JsonException("MumeAI returned an empty image.");
        return result;
    }

    private static ProviderRequestException UnsupportedEdit() => new("MumeAI has no native image edits endpoint; use image generation with input references.", 422);

    private static string? Header(HttpResponseMessage response, string name)
        => response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;
}
