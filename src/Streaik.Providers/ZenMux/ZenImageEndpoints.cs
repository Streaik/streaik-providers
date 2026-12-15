using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed class ZenImageEndpoints(IHttpClientFactory clients, IProviderCredentials credentials, string id, string prefix = "", bool multipartOnly = false)
{
    internal Task<OpenAIImagesResponse> GenerateAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => BatchAsync("generations", GenerationContent(request, false), request.OutputFormat, KeepsUrls(GenerationFields(request, false)), headers, ct);

    internal Task<OpenAIImagesResponse> EditAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => BatchAsync("edits", EditContent(request, false), request.OutputFormat, KeepsUrls(EditFields(request, false)), headers, ct);

    internal IAsyncEnumerable<JsonElement> StreamAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamAsync("generations", GenerationContent(request, true), headers, ct);

    internal IAsyncEnumerable<JsonElement> StreamAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamAsync("edits", EditContent(request, true), headers, ct);

    private async Task<OpenAIImagesResponse> BatchAsync(string path, HttpContent content, string? format, bool keepUrls,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using (content)
        using (var client = clients.CreateClient(id))
        {
            var key = RequiredKey(credentials, id);
            var body = await JsonAsync<JsonElement>(client, HttpMethod.Post, prefix + "images/" + path, content, "Bearer", key, headers, ct);
            var result = CompatibleImageGeneration.ReadResult(SafeResult(body, key), id, format ?? "png", wrapProviderMetadata: true);
            if (!keepUrls)
            {
                using var delivery = clients.CreateClient(id + "-assets");
                await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
            }
            return result;
        }
    }

    private async IAsyncEnumerable<JsonElement> StreamAsync(string path, HttpContent content, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var outbound = new HttpRequestMessage(HttpMethod.Post, prefix + "images/" + path) { Content = content };
        var key = RequiredKey(credentials, id);
        outbound.Headers.Authorization = new("Bearer", key);
        outbound.Headers.Accept.ParseAdd("text/event-stream");
        NativeHttp.ApplyHeaders(outbound, headers);
        using var client = clients.CreateClient(id);
        using var response = await NativeHttp.SendAsync(client, outbound, ct);
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream") throw new IOException("Expected an image event stream.");
        await foreach (var (name, data) in NativeHttp.ReadNamedSseAsync(response, ct))
        {
            if (data == "[DONE]") yield break;
            var frame = JsonSerializer.Deserialize<JsonElement>(data, Json);
            if (frame.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid image event.");
            if (String(frame, "type") is null && name is not (null or "message"))
            {
                var fields = ToObject(frame);
                fields["type"] = name;
                frame = JsonSerializer.SerializeToElement(fields, Json);
            }
            yield return SafeResult(frame, key);
            if (String(frame, "type") is "error" or "image_generation.completed" or "image_edit.completed") yield break;
        }
    }

    private Dictionary<string, JsonElement> GenerationFields(OpenAIImageGenerationRequest request, bool stream)
        => OutputFields(NativeOptionsPayload.Build(request, id, Json, multipartOnly ? null : stream, mediaOptions: true, legacyMetadata: true), stream);

    private Dictionary<string, JsonElement> EditFields(OpenAIImageEditRequest request, bool stream)
        => OutputFields(NativeOptionsPayload.Build(request, id, Json, multipartOnly ? null : stream, mediaOptions: true, legacyMetadata: true), stream);

    private static bool KeepsUrls(Dictionary<string, JsonElement> fields) => fields.TryGetValue("response_format", out var format)
        && format.ValueKind == JsonValueKind.String && format.GetString() == "url";

    private Dictionary<string, JsonElement> OutputFields(Dictionary<string, JsonElement> fields, bool stream)
    {
        if (!multipartOnly) fields.TryAdd("response_format", JsonSerializer.SerializeToElement("b64_json", Json));
        else if (fields.GetValueOrDefault("response_format").ValueKind == JsonValueKind.Undefined)
            Set(fields, "response_format", "b64_json");
        if (!stream) fields.Remove("partial_images");
        if (multipartOnly) fields.Remove("stream");
        return fields;
    }

    private HttpContent GenerationContent(OpenAIImageGenerationRequest request, bool stream)
        => JsonContent.Create(GenerationFields(request, stream), options: Json);

    private HttpContent EditContent(OpenAIImageEditRequest request, bool stream)
    {
        var fields = EditFields(request, stream);
        if (!multipartOnly && request.ImageFiles is not { Length: > 0 } && request.MaskFile is null)
            return JsonContent.Create(fields, options: Json);

        foreach (var name in fields.Keys.Where(field => UploadFields.Contains(field)).ToArray()) fields.Remove(name);
        var form = new MultipartFormDataContent();
        try
        {
            foreach (var (name, value) in fields) AddField(name, value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText());
            foreach (var image in request.ImageFiles ?? []) AddFile(form, multipartOnly ? "image" : "image[]", image);
            foreach (var image in request.Images ?? [])
                if (multipartOnly) AddField("image_url", image.ImageUrl ?? throw new ProviderRequestException("An image URL is required."));
                else AddDataImage(form, "image[]", image.ImageUrl);
            if (request.MaskFile is { } mask) AddFile(form, "mask", mask);
            else if (request.Mask is { } reference)
            {
                if (multipartOnly) AddField("mask_url", reference.ImageUrl ?? throw new ProviderRequestException("A mask URL is required."));
                else AddDataImage(form, "mask", reference.ImageUrl);
            }
            return form;
        }
        catch { form.Dispose(); throw; }

        void AddField(string name, string value) => form.Add(new StringContent(value), name);
    }

    private static readonly HashSet<string> UploadFields = new(StringComparer.OrdinalIgnoreCase)
        { "image", "image[]", "images", "image_url", "mask", "mask_url" };
}
