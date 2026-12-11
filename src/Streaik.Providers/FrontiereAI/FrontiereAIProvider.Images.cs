using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.FrontiereAI;

internal sealed partial class FrontiereAIProvider
{
    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => GenerateAsync(request, headers, request.Stream == true, ct);

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => EditAsync(request, headers, request.Stream == true, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateAsync(request, headers, inline: true, ct), edit: false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(EditAsync(request, headers, inline: true, ct), edit: true, ct);

    private Task<OpenAIImagesResponse> GenerateAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, bool inline, CancellationToken ct)
    {
        var fields = Payload(request);
        return SendImageAsync("images/generations", JsonContent.Create(fields, options: Json), fields, headers, inline, ct);
    }

    private Task<OpenAIImagesResponse> EditAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, bool inline, CancellationToken ct)
    {
        var fields = Payload(request);
        HttpContent content = request.ImageFiles is { Length: > 0 } || request.MaskFile is not null
            ? Multipart(fields, request) : JsonContent.Create(fields, options: Json);
        return SendImageAsync("images/edits", content, fields, headers, inline, ct);
    }

    private static Dictionary<string, JsonElement> Payload<T>(T request)
    {
        var fields = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true);
        // Only buffered generation/editing is native; the gateway frames completed events.
        fields.Remove("stream");
        fields.Remove("partial_images");
        return fields;
    }

    private static MultipartFormDataContent Multipart(Dictionary<string, JsonElement> fields, OpenAIImageEditRequest request)
    {
        var form = new MultipartFormDataContent();
        try
        {
            foreach (var (name, value) in fields)
                if (!(name == "mask" && request.MaskFile is not null))
                    form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
            foreach (var file in request.ImageFiles ?? []) Add(file, "image[]");
            if (request.MaskFile is { } mask) Add(mask, "mask");
            return form;
        }
        catch
        {
            form.Dispose();
            throw;
        }

        void Add(IFormFile file, string field)
        {
            var content = new StreamContent(file.OpenReadStream());
            try
            {
                content.Headers.ContentType = MediaTypeHeaderValue.TryParse(file.ContentType, out var type)
                    ? type : new("application/octet-stream");
                form.Add(content, field, string.IsNullOrWhiteSpace(file.FileName) ? "image.png" : file.FileName);
            }
            catch
            {
                content.Dispose();
                throw;
            }
        }
    }

    private async Task<OpenAIImagesResponse> SendImageAsync(string path, HttpContent content, Dictionary<string, JsonElement> fields,
        IReadOnlyDictionary<string, string> headers, bool inline, CancellationToken ct)
    {
        using (content)
        using (var client = CreateClient())
        {
            var key = ApiKey();
            using var response = await SendAsync(client, HttpMethod.Post, path, content, "Bearer", key, headers, ct);
            var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
            var format = fields.GetValueOrDefault("output_format") is { ValueKind: JsonValueKind.String } output ? output.GetString() : null;
            var result = CompatibleImageGeneration.ReadResult(NativeMediaOptions.SafeResult(raw, key), Id, format ?? "png", wrapProviderMetadata: true);
            if (inline || fields.GetValueOrDefault("response_format") is not { ValueKind: JsonValueKind.String } mode || mode.GetString() != "url")
            {
                using var delivery = CreateClient(DeliveryClient);
                await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
            }
            return result;
        }
    }
}
