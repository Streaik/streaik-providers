using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class CencoriRegistration
{
    public static IServiceCollection AddCencori(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, "cencori", "https://api.cencori.com/v1/");
        return services.AddProvider<CencoriProvider>("cencori");
    }
}

internal sealed class CencoriProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, "cencori"), IResponsesProvider, INativeChatOptionsProvider, IEmbeddingMetadataProvider
{
    public async Task<OpenAIEmbeddingResponse> EmbedAsync(OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => (await EmbedWithMetadataAsync(request, headers, ct)).Result;

    public async Task<(OpenAIEmbeddingResponse Result, JsonElement Body, Dictionary<string, string?> Headers)> EmbedWithMetadataAsync(
        OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Input.ValueKind != JsonValueKind.String &&
            (request.Input.ValueKind != JsonValueKind.Array || request.Input.GetArrayLength() == 0 ||
             request.Input.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String)))
            throw new ProviderRequestException("Cencori embeddings require a string or a nonempty array of strings.");
        if (request.User is not null) throw new ProviderRequestException("Cencori embeddings do not support user.");
        if (request.Dimensions is <= 0) throw new ProviderRequestException("dimensions must be positive.");

        var payload = NativeOptionsPayload.Build(request, "cencori", Json);
        if (request.EncodingFormat is { } encoding)
        {
            encoding = encoding.ToLowerInvariant();
            if (encoding is not ("float" or "base64"))
                throw new ProviderRequestException("encoding_format must be float or base64.");
            foreach (var key in payload.Keys.Where(key => key.Equals("encodingFormat", StringComparison.OrdinalIgnoreCase)
                || key.Equals("encoding_format", StringComparison.OrdinalIgnoreCase)).ToArray()) payload.Remove(key);
            payload["encodingFormat"] = JsonSerializer.SerializeToElement(encoding);
        }

        using var client = CreateClient();
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, "embeddings", payload, Bearer(ApiKey()), headers, Json, ct);
        if (Property(body, "data").ValueKind != JsonValueKind.Array) throw new JsonException("Missing Cencori embeddings.");
        var result = body.Deserialize<OpenAIEmbeddingResponse>(Json) ?? throw new JsonException("Missing Cencori embedding response.");
        result.Model = String(body, "model") ?? request.Model;
        return (result, body, NativeHttp.SafeResponseMetadataHeaders(upstream));
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var auth = Bearer(ApiKey());
        using var client = CreateClient();
        return await NativeHttp.PostAsync<ResponseRequest, ResponseResult>(client, "responses", request, auth, headers, ResponseJson.Default, ct);
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var auth = Bearer(ApiKey());
        using var client = CreateClient();
        await foreach (var part in NativeHttp.StreamAsync<ResponseRequest, ResponseStreamPart>(client, "responses", request, auth, headers,
            ResponseJson.Default, part => part.Type is "response.completed" or "response.failed" or "response.incomplete" or "error", ct))
            yield return part;
    }
}
