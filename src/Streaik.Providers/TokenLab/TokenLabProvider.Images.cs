using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class TokenLabProvider
{
    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => GenerateAsync(request, headers, request.Stream != true && request.ResponseFormat == "url", ct);

    private Task<OpenAIImagesResponse> GenerateAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, bool urls, CancellationToken ct)
    {
        var fields = ImageFields(request);
        if (!urls && request.ResponseFormat == "url") fields.Remove("response_format");
        return ReadImagesAsync("v1/images/generations", JsonBody(fields), request.OutputFormat, urls, headers, ct);
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => EditAsync(request, headers, primitive: false, ct);

    internal Task<OpenAIImagesResponse> EditPrimitiveImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => EditAsync(request, headers, primitive: true, ct);

    private async Task<OpenAIImagesResponse> EditAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, bool primitive, CancellationToken ct)
    {
        var fields = ImageFields(request);
        const string endpoint = "v1/images/edits";
        if (request.ImageFiles is { Length: > 0 } || request.MaskFile is not null)
        {
            if (request.Images is { Length: > 0 } || request.Mask is not null)
                throw new ProviderRequestException("Do not mix TokenLab file uploads and JSON image references.");
            using var form = new MultipartFormDataContent();
            fields.Remove("images"); fields.Remove("mask");
            foreach (var (name, value) in fields)
                form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
            foreach (var file in request.ImageFiles ?? []) AddFile(form, "image", file);
            if (request.MaskFile is { } mask) AddFile(form, "mask", mask);
            return await ReadImagesAsync(endpoint, form, request.OutputFormat, false, headers, ct);
        }
        if (primitive)
        {
            Set(fields, "images", (request.Images ?? []).Select(PrimitiveReference).ToArray());
            if (request.Mask is { } mask) Set(fields, "mask", PrimitiveReference(mask));
        }
        return await ReadImagesAsync(endpoint, JsonBody(fields), request.OutputFormat, false, headers, ct);

        static string PrimitiveReference(OpenAIImageReference image)
            => image.ImageUrl ?? throw new ProviderRequestException("TokenLab requires a URL or inline data for Vercel image references.");
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateAsync(request, headers, false, ct), false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(EditImageAsync(request, headers, ct), true, ct);

    private static Dictionary<string, JsonElement> ImageFields<T>(T request)
    {
        var fields = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        foreach (var name in fields.Keys.Where(name => name.Equals("stream", StringComparison.OrdinalIgnoreCase)
            || name.Equals("partial_images", StringComparison.OrdinalIgnoreCase)).ToArray()) fields.Remove(name);
        return fields;
    }

    private async Task<OpenAIImagesResponse> ReadImagesAsync(string endpoint, HttpContent content, string? format, bool urls,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var owned = content;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            var key = ApiKey();
            var started = await SendTaskAsync(HttpMethod.Post, endpoint, content, key, headers, ImageLimit, deadline.Token);
            var finished = started;
            if (finished.Failed) throw new ProviderRequestException(TaskError(finished, key), 502);
            if (!finished.Completed && !Outputs(finished.Body, "image").Any() && ReadTaskId(finished.Body) is { } id)
            {
                do
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), deadline.Token);
                    finished = await SendTaskAsync(HttpMethod.Get, TaskPrefix + id, null, key, headers, ImageLimit, deadline.Token);
                    if (finished.Failed) throw new ProviderRequestException(TaskError(finished, key), 502);
                }
                while (!finished.Completed && !(finished.Status is null && Outputs(finished.Body, "image").Any()));
            }

            var raw = SafeTask(finished, key, "image");
            var result = new OpenAIImagesResponse
            {
                Created = ProviderModelJson.ReadCreated(raw) ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                OutputFormat = String(raw, "output_format") ?? format,
                Size = String(raw, "size"), Quality = String(raw, "quality"), Background = String(raw, "background"),
                Usage = Property(raw, "usage") is { ValueKind: JsonValueKind.Object } usage ? usage.Deserialize<OpenAIImageUsage>(Json) : null,
                Data = [], AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(Metadata(Id,
                    new { endpoint, create = SafeTask(started, key, "image"), result = raw }), Json) }
            };
            using var delivery = CreateClient(Assets);
            var remaining = ImageLimit;
            foreach (var (value, revised) in Outputs(finished.Body, "image").DistinctBy(asset => asset.Value))
            {
                var image = new OpenAIImageData { RevisedPrompt = ProviderErrorText.Sanitize(revised, [key]) };
                if (urls && Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == "https"
                    && !value.Contains(key, StringComparison.Ordinal))
                {
#pragma warning disable CS0618 // The OpenAI client explicitly requested the legacy URL format.
                    image.Url = PublicMediaDelivery.RequirePublicHttpsUri(value).AbsoluteUri;
#pragma warning restore CS0618
                }
                else
                {
                    var fallback = (result.OutputFormat ?? Path.GetExtension(Uri.TryCreate(value, UriKind.Absolute, out var asset)
                        && asset.Scheme == "https" ? asset.AbsolutePath : "").TrimStart('.')).ToLowerInvariant() switch
                    { "jpg" or "jpeg" => "image/jpeg", "webp" => "image/webp", "gif" => "image/gif", _ => "image/png" };
                    var file = await InlineAsync(delivery, value, fallback, key, remaining, deadline.Token);
                    remaining -= file.Bytes;
                    image.B64Json = file.Data;
                    result.OutputFormat ??= file.Mime[6..];
                }
                result.Data.Add(image);
            }
            if (result.Data.Count == 0) throw new JsonException("TokenLab returned no images.");
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new ProviderRequestException("TokenLab image operation timed out.", 504);
        }
    }
}
