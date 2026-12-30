using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

// Models declare the supported wires individually. Never apply gateway-wide capabilities to a row.
internal abstract class EndpointRouterProvider(IHttpClientFactory clients, IProviderCredentials credentials, string id)
    : TextRouterProvider(clients, credentials, id), IEmbeddingMetadataProvider
{
    protected static HashSet<string> Endpoints(JsonElement row, string field)
        => Strings(row, field).Select(value => value.Trim('/')).Select(value => value.StartsWith("v1/", StringComparison.Ordinal)
            ? value[3..] : value).ToHashSet(StringComparer.Ordinal);

    protected virtual Dictionary<string, string?> EmbeddingHeaders(Dictionary<string, string?> headers)
        => NativeHttp.SafeResponseMetadataHeaders(headers);

    public async Task<JsonElement> GetModelAsync(string model, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, ModelPath(model), ChatAuth(), ct);
    }

    protected override async Task<Offering> ResolveUnlistedAsync(string model, CancellationToken ct)
        => Describe(await GetModelAsync(model, ct));

    public async Task<OpenAIEmbeddingResponse> EmbedAsync(OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => (await EmbedWithMetadataAsync(request, headers, ct)).Result;

    public async Task<(OpenAIEmbeddingResponse Result, JsonElement Body, Dictionary<string, string?> Headers)> EmbedWithMetadataAsync(
        OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = NativeOptionsPayload.Build(request, ProviderId, Json, mediaOptions: true, legacyMetadata: true);
        using var client = CreateClient();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "embeddings", payload, ChatAuth(), headers, Json, ct, errorCode: ErrorCode);
        if (Property(raw, "data").ValueKind != JsonValueKind.Array) throw new JsonException("Missing embedding data.");
        var body = NativeMediaOptions.SafeResult(raw, ApiKey());
        var result = body.Deserialize<OpenAIEmbeddingResponse>(Json) ?? throw new JsonException("Missing embedding response.");
        result.Model = String(body, "model") ?? request.Model;
        return (result, body, EmbeddingHeaders(upstream));
    }
}
