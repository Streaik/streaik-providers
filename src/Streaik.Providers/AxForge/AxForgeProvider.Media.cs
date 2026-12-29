using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class AxForgeProvider
{
    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = ImageFields(request);
        return await ImagesAsync("images/generations", fields, request.ResponseFormat == "url" && request.Stream != true, headers, ct);
    }

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Mask is not null || request.MaskFile is not null) throw new ProviderRequestException("AxForge does not accept a separate image mask.", 422);
        var fields = ImageFields(request);
        fields.Remove("images");
        var count = (request.Images?.Length ?? 0) + (request.ImageFiles?.Length ?? 0);
        if (count > 1 || count > 0 && fields.ContainsKey("image")) throw new ProviderRequestException("AxForge edit requires exactly one image.", 422);
        var image = count == 0 ? String(JsonSerializer.SerializeToElement(fields, Json), "image") : request.Images?.FirstOrDefault()?.ImageUrl;
        if (request.ImageFiles is [{ } file]) image = await CompatibleImageGeneration.DataImageAsync(file, ct);
        if (string.IsNullOrWhiteSpace(image) || (image.Contains(':') && !image.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)))
            throw new ProviderRequestException("AxForge edit requires base64 or an inline image data URL.", 422);
        NativeMediaOptions.Set(fields, "image", image);
        return await ImagesAsync("images/edits", fields, false, headers, ct);
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), false, ct);
    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(EditImageAsync(request, headers, ct), true, ct);

    private static Dictionary<string, JsonElement> ImageFields<T>(T request)
    {
        var fields = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        fields.Remove("stream");
        fields.Remove("partial_images");
        return fields;
    }

    private async Task<OpenAIImagesResponse> ImagesAsync(string path, Dictionary<string, JsonElement> fields, bool url,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        using var client = CreateClient();
        var raw = await NativeHttp.PostAsync<object, JsonElement>(client, path, fields, Bearer(key), headers, Json, ct);
        var result = CompatibleImageGeneration.ReadResult(NativeMediaOptions.SafeResult(raw, key), Id, "png", wrapProviderMetadata: true);
        if (!url)
        {
            using var delivery = CreateClient(Assets);
            await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
        }
        return result;
    }

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public override async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Model != Music) return await base.SpeakAsync(request, headers, ct);
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "model", "input", "prompt", "voice", "speed", "stream", "stream_format", "response_format" },
            legacyMetadata: true);
        NativeMediaOptions.Set(options, "model", request.Model);
        NativeMediaOptions.Set(options, "prompt", request.Input);
        var key = ApiKey();
        using var client = CreateClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        var (raw, responseHeaders) = await NativeHttp.PostJsonAsync(client, "audio/music", options, Bearer(key), headers, Json, timeout.Token);
        var track = Array(Property(raw, "data")).FirstOrDefault();
        var base64 = String(track, "b64_json") ?? throw new JsonException("Missing AxForge audio data.");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(base64); }
        catch (FormatException error) { throw new JsonException("Invalid AxForge audio data.", error); }
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new(SpeechMediaType(bytes));
        return new SpeechProviderResponse(content, NativeMediaOptions.Metadata(Id,
            NativeMediaOptions.SafeMediaResult(raw, key, [base64])))
        {
            ResponseHeaders = NativeHttp.SafeResponseMetadataHeaders(responseHeaders).Where(p => p.Value is not null)
                .ToDictionary(p => p.Key, p => p.Value!), Usage = NativeUsage(raw)
        };
    }

    private static string SpeechMediaType(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith("RIFF"u8) && bytes.Length >= 12 && bytes[8..].StartsWith("WAVE"u8)) return "audio/wav";
        if (bytes.StartsWith("OggS"u8)) return "audio/ogg";
        if (bytes.StartsWith("fLaC"u8)) return "audio/flac";
        if (bytes.StartsWith("ID3"u8) || bytes.Length > 1 && bytes[0] == 0xff && (bytes[1] & 0xe0) == 0xe0) return "audio/mpeg";
        return "application/octet-stream";
    }
}
