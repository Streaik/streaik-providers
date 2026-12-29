using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class CortecsProvider : IImageModelRoutingProvider, IRerankingProvider
{
    private static readonly HashSet<string> RerankFields = new(StringComparer.OrdinalIgnoreCase) { "model", "query", "documents", "top_n" };

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        fields.Remove("stream");
        fields.Remove("partial_images");
        var url = fields.GetValueOrDefault("response_format") is { ValueKind: JsonValueKind.String } format && format.ValueEquals("url");
        using var content = JsonContent.Create(fields, options: Json);
        return await SendImageAsync("images/generations", content, !url, headers, ct);
    }

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if ((request.ImageFiles?.Length ?? 0) + (request.Images?.Length ?? 0) != 1)
            throw new ProviderRequestException("Cortecs image edits require exactly one input image.");
        if (request.MaskFile is not null || request.Mask is not null)
            throw new ProviderRequestException("Cortecs image edits do not support masks.", 422);

        var fields = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        foreach (var field in new[] { "image", "images", "image[]", "images[]", "mask", "stream", "partial_images", "response_format" })
            fields.Remove(field);
        using var form = new MultipartFormDataContent();
        AddFields(form, ToObject(fields));
        if (request.ImageFiles is [var file]) AddFile(form, "image", file);
        else AddDataImage(form, "image", request.Images![0].ImageUrl);
        return await SendImageAsync("images/edits", form, inline: true, headers, ct);
    }

    private async Task<OpenAIImagesResponse> SendImageAsync(string path, HttpContent content, bool inline,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        var key = ApiKey();
        using var response = await SendAsync(client, HttpMethod.Post, path, content, "Bearer", key, headers, ct);
        var raw = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
        var result = CompatibleImageGeneration.ReadResult(raw, Id, "png", wrapProviderMetadata: true);
        if (inline) await CompatibleImageGeneration.InlineImagesAsync(client, result, ct);
        var metadata = Property(result.AdditionalProperties!["providerMetadata"], Id);
        var responseHeaders = SafeRoutingHeaders(response.Headers.ToDictionary(h => h.Key, h => (string?)string.Join(", ", h.Value),
            StringComparer.OrdinalIgnoreCase), key);
        return ImageProviderUsage.Capture(result, metadata, responseHeaders, Property(raw, "usage"));
    }

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var documents = request.Documents?.Values ?? default;
        if (documents.ValueKind != JsonValueKind.Array || documents.GetArrayLength() == 0)
            throw new ProviderRequestException("Cortecs reranking requires a nonempty array of documents.");
        var fields = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, RerankFields);
        NativeMediaOptions.Set(fields, "model", request.Model);
        NativeMediaOptions.Set(fields, "query", request.Query);
        fields["documents"] = documents;
        if (request.TopN is { } top) NativeMediaOptions.Set(fields, "top_n", top);
        using var client = CreateClient();
        var key = ApiKey();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "rerank", fields, Bearer(key), headers, Json, ct);
        var safe = NativeMediaOptions.SafeResult(raw, key);
        var responseHeaders = SafeRoutingHeaders(upstream, key);
        if (Property(safe, "results") is not { ValueKind: JsonValueKind.Array } results)
            throw new JsonException("Missing Cortecs reranking results.");
        return new()
        {
            Ranking = Array(results).Select(row => new RerankingRanking { Index = Property(row, "index").GetInt32(),
                RelevanceScore = Property(row, "relevance_score").GetDouble() }).ToArray(),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, safe),
            Response = new() { ModelId = String(safe, "model") ?? responseHeaders.GetValueOrDefault("x-cortecs-model") ?? request.Model,
                Id = String(safe, "id") ?? responseHeaders.GetValueOrDefault("x-request-id"), Body = safe,
                Timestamp = DateTime.UtcNow, Headers = responseHeaders }
        };
    }

    private static Dictionary<string, string> SafeRoutingHeaders(Dictionary<string, string?> upstream, string key)
    {
        var result = NativeHttp.SafeResponseMetadataHeaderValues(upstream);
        foreach (var name in new[] { "x-cortecs-model", "x-cortecs-provider" })
            if (upstream.GetValueOrDefault(name) is { Length: > 0 } value) result[name] = value;
        return result.Where(header => !header.Value.Contains(key, StringComparison.Ordinal))
            .ToDictionary(header => header.Key, header => header.Value, StringComparer.OrdinalIgnoreCase);
    }
}
