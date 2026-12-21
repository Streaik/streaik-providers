using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class StellarBaseProvider
{
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "image", "image[]", "images", "mask", "stream", "partial_images", "output_format" };
    private static readonly HashSet<string> TranscriptionControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "file", "stream", "response_format" };

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = ImagePayload(request.Model, request.Prompt, request.N, request.Size, request.AdditionalProperties);
        var format = request.ResponseFormat ?? Option(payload, "response_format");
        if (format is not (null or "b64_json")) throw new ProviderRequestException("StellarCloud only supports b64_json images.");
        NativeMediaOptions.Set(payload, "response_format", "b64_json");
        using var client = CreateClient();
        var body = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, Generate, payload, ChatAuth(), headers, Json, ct);
        return Images(body);
    }

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var count = (request.ImageFiles?.Length ?? 0) + (request.Images?.Length ?? 0);
        if (count is < 1 or > 4) throw new ProviderRequestException("StellarCloud image edits require one to four images.");
        if (request.Mask is not null || request.MaskFile is not null) throw new ProviderRequestException("StellarCloud image edits do not support masks.");
        var payload = ImagePayload(request.Model, request.Prompt, request.N, request.Size, request.AdditionalProperties);
        payload.Remove("response_format");
        using var form = new MultipartFormDataContent();
        AddFields(form, ToObject(payload));
        var field = count > 1 ? "image[]" : "image";
        foreach (var file in request.ImageFiles ?? []) AddFile(form, field, file);
        foreach (var image in request.Images ?? []) AddDataImage(form, field, image.ImageUrl);
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Post, Edit, form, "Bearer", ApiKey(), headers, ct);
        return Images(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct));
    }

    private static Dictionary<string, JsonElement> ImagePayload(string model, string? prompt, int? count, string? size,
        IReadOnlyDictionary<string, JsonElement>? options)
    {
        var payload = NativeMediaOptions.Read(Id, options, ImageControls, legacyMetadata: true);
        NativeMediaOptions.Set(payload, "model", model);
        NativeMediaOptions.Set(payload, "prompt", prompt);
        if (count is not null) NativeMediaOptions.Set(payload, "n", count);
        if (size is not null) NativeMediaOptions.Set(payload, "size", size);
        return payload;
    }

    private static OpenAIImagesResponse Images(JsonElement body)
    {
        if (Array(Property(body, "data")).Any(image => string.IsNullOrWhiteSpace(String(image, "b64_json"))))
            throw new JsonException("StellarCloud returned an image without inline data.");
        return CompatibleImageGeneration.ReadResult(body, Id, "png");
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = NativeMediaOptions.Read(Id, options, TranscriptionControls, legacyMetadata: true);
        var key = ApiKey();
        using var client = CreateClient();
        using var response = await SendTranscriptionAsync(client, key, model, audio, mediaType, fileName,
            language, "json", fields, headers, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var text = String(body, "text") ?? throw new JsonException("StellarCloud returned no transcript.");
        var safe = NativeMediaOptions.SafeResult(body, key);
        return new() { Text = text, Language = String(body, "language"), ProviderMetadata = NativeMediaOptions.Metadata(Id, safe),
            Response = new() { Timestamp = DateTime.UtcNow, Body = safe } };
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request["stream"].ToString() is not ("" or "false")) throw new ProviderRequestException("StellarCloud does not stream transcription.", 422);
        var file = request.Files.GetFile("file") ?? throw new ProviderRequestException("Expected an audio file.");
        var format = request["response_format"].ToString();
        if (format is not ("" or "json" or "verbose_json" or "text" or "srt" or "vtt"))
            throw new ProviderRequestException("Unsupported StellarCloud transcription response format.");
        var fields = request.Where(field => !TranscriptionControls.Contains(field.Key)).ToDictionary(field => field.Key,
            field => JsonSerializer.SerializeToElement(field.Value.ToString()), StringComparer.Ordinal);
        using var client = CreateClient();
        await using var audio = file.OpenReadStream();
        using var upstream = await SendTranscriptionAsync(client, ApiKey(), model, audio, file.ContentType, file.FileName,
            request["language"], format, fields, headers, ct);
        var type = format switch { "vtt" => "text/vtt", "srt" or "text" => "text/plain", _ => "application/json" };
        return new(HttpStatusCode.OK) { Content = new StringContent(await upstream.Content.ReadAsStringAsync(ct), System.Text.Encoding.UTF8, type) };
    }

    private static async Task<HttpResponseMessage> SendTranscriptionAsync(HttpClient client, string key, string model, Stream audio,
        string mediaType, string fileName, string? language, string format, Dictionary<string, JsonElement> fields,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent();
        AddFile(form, "file", audio, mediaType, fileName);
        if (!string.IsNullOrWhiteSpace(language)) NativeMediaOptions.Set(fields, "language", language);
        if (format.Length > 0) form.Add(new StringContent(format), "response_format");
        form.Add(new StringContent(model), "model");
        AddFields(form, ToObject(fields));
        return await SendAsync(client, HttpMethod.Post, Transcription, form, "Bearer", key, headers, ct);
    }

    private static string? Option(IReadOnlyDictionary<string, JsonElement> fields, string name)
        => fields.GetValueOrDefault(name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
}
