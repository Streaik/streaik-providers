using System.Buffers.Text;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.InferenceClub;

internal sealed partial class InferenceClubProvider
{
    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => GenerateAsync(request, headers, allowUrl: true, ct);

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => EditAsync(request, headers, allowUrl: true, ct);

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await GenerateAsync(request, headers, allowUrl: false, ct);
        foreach (var image in result.Data!) yield return CompletedImage(result, false, image.B64Json!);
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await EditAsync(request, headers, allowUrl: false, ct);
        foreach (var image in result.Data!) yield return CompletedImage(result, true, image.B64Json!);
    }

    private Task<OpenAIImagesResponse> GenerateAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers,
        bool allowUrl, CancellationToken ct) => MediaDeadlineAsync(async token =>
    {
        var body = MediaPayload(request, request.AdditionalProperties, "stream", "partial_images", "model", "prompt");
        var urlOutput = PrepareImage(body, request.Model, request.Prompt, allowUrl);
        var key = ApiKey();
        using var client = CreateClient();
        var raw = await SendMediaJsonAsync(client, HttpMethod.Post, "images/generations", JsonBody(body), key, headers, token);
        return await ImagesAsync(await WaitForResultAsync(client, raw, key, headers, token), key, urlOutput, token);
    }, ct);

    private Task<OpenAIImagesResponse> EditAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers,
        bool allowUrl, CancellationToken ct) => MediaDeadlineAsync(async token =>
    {
        var body = MediaPayload(request, request.AdditionalProperties, "stream", "partial_images", "model", "prompt", "image", "image[]", "images", "mask");
        var urlOutput = PrepareImage(body, request.Model, request.Prompt, allowUrl);
        var count = (request.ImageFiles?.Length ?? 0) + (request.Images?.Length ?? 0);
        if (count < 1 || request.MaskFile is not null && request.Mask is not null)
            throw new ProviderRequestException("InferenceClub image edits require source images and at most one mask.");
        using var form = new MultipartFormDataContent();
        AddMultipartFields(form, body);
        var remaining = ImageLimit;
        var field = count == 1 ? "image" : "image[]";
        foreach (var file in request.ImageFiles ?? []) Upload(file, field);
        foreach (var image in request.Images ?? []) await ReferenceAsync(image, field);
        if (request.MaskFile is { } maskFile) Upload(maskFile, "mask");
        if (request.Mask is { } mask) await ReferenceAsync(mask, "mask");

        var key = ApiKey();
        using var client = CreateClient();
        var raw = await SendMediaJsonAsync(client, HttpMethod.Post, "images/edits", form, key, headers, token);
        return await ImagesAsync(await WaitForResultAsync(client, raw, key, headers, token), key, urlOutput, token);

        void Upload(IFormFile file, string name)
        {
            if (file.Length <= 0 || file.Length > remaining) throw new ProviderRequestException("InferenceClub image uploads are empty or too large.", 413);
            remaining -= (int)file.Length;
            AddFile(form, name, file);
        }

        async Task ReferenceAsync(OpenAIImageReference reference, string name)
        {
            if (reference.FileId is not null) throw new ProviderRequestException("InferenceClub does not accept OpenAI image file IDs.", 422);
            var (base64, mime) = await ImageInputAsync(reference.ImageUrl, null, remaining, token);
            var bytes = Convert.FromBase64String(base64);
            remaining -= bytes.Length;
            AddFile(form, name, new MemoryStream(bytes, writable: false), mime, $"image.{Extension(mime)}");
        }
    }, ct);

    private static bool PrepareImage(Dictionary<string, JsonElement> body, string model, string prompt, bool allowUrl)
    {
        if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("InferenceClub requires an image prompt.");
        var explicitUrl = allowUrl && StringField(body, "response_format") == "url";
        if (!allowUrl || !body.ContainsKey("response_format")) Set(body, "response_format", "b64_json");
        Set(body, "model", model);
        Set(body, "prompt", prompt);
        Set(body, "stream", false); // The legacy adapter exposes completion events for a single upstream request.
        return explicitUrl;
    }

    private async Task<OpenAIImagesResponse> ImagesAsync(JsonElement raw, string key, bool urlOutput, CancellationToken ct)
    {
        var outputs = Outputs(raw).ToArray();
        if (outputs.Length == 0) throw new JsonException("InferenceClub returned no images.");
        var safe = SafeMediaResult(raw, key, outputs.SelectMany(item => new[] { String(item, "url"), String(item, "b64_json") }).OfType<string>());
        var result = safe.Deserialize<OpenAIImagesResponse>(Json) ?? throw new JsonException("Invalid InferenceClub image response.");
        result.Created = ProviderModelJson.ReadCreated(raw) ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        result.Data = [];
        var remaining = ImageLimit;
        foreach (var item in outputs)
        {
            var data = new OpenAIImageData { RevisedPrompt = ProviderErrorText.Sanitize(String(item, "revised_prompt"), [key]) };
            var url = String(item, "url");
            if (urlOutput && url is not null)
            {
                var uri = PublicMediaDelivery.RequirePublicHttpsUri(url);
                // Owner-gated URLs cannot be used by clients without forwarding gateway credentials.
                if (!IsPrivateAsset(uri))
                {
#pragma warning disable CS0618 // The existing image contract supports explicitly requested URL output.
                    data.Url = url;
#pragma warning restore CS0618
                    result.Data.Add(data);
                    continue;
                }
            }
            var inline = String(item, "b64_json");
            var mime = String(item, "content_type") is { } native && native.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ? native : "image/png";
            if (string.IsNullOrWhiteSpace(inline))
                (inline, mime) = await DownloadAsync(url ?? throw new JsonException("InferenceClub returned an image without media."), mime, remaining, key, ct);
            if (!Base64.IsValid(inline, out var length) || length <= 0) throw new JsonException("Invalid InferenceClub image output.");
            if ((remaining -= length) < 0) throw new ProviderRequestException("InferenceClub image output exceeds the inline size limit.", 413);
            data.B64Json = inline;
            result.Data.Add(data);
            result.OutputFormat ??= Extension(mime);
        }
        // Native media details are returned once, without duplicating binary payloads or exposing signed URLs.
        result.AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(Metadata(Id, safe), Json) };
        return result;
    }

    private static void AddMultipartFields(MultipartFormDataContent form, IReadOnlyDictionary<string, JsonElement> fields)
    {
        foreach (var (name, value) in fields)
        {
            if (name.Any(char.IsControl)) throw new ProviderRequestException("Invalid InferenceClub multipart field name.");
            if (name == "timestamp_granularities" && value.ValueKind == JsonValueKind.Array)
                foreach (var timestamp in value.EnumerateArray()) Add("timestamp_granularities[]", timestamp);
            else Add(name, value);
        }

        void Add(string name, JsonElement value) => form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
    }

    private static string? StringField(IReadOnlyDictionary<string, JsonElement> fields, string name)
        => fields.GetValueOrDefault(name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static string Extension(string mime) => mime.ToLowerInvariant() switch
    {
        "audio/mpeg" => "mp3", "image/jpeg" => "jpeg", var other => other[(other.IndexOf('/') + 1)..]
    };
}
