using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal abstract class CompatibleChatEmbeddingProvider(IHttpClientFactory clients, IProviderCredentials credentials, string id, string prefix)
    : CompatibleChatProvider(clients, credentials, id, prefix), INativeChatOptionsProvider, IEmbeddingMetadataProvider
{
    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        PrepareCompatibleRequest(request);
        var payload = ChatPayload(request, false);
        var endpoint = await RouteChatAsync(request, payload, ct);
        return await NativeHttp.PostAsync<Dictionary<string, JsonElement>, ChatCompletion>(client, endpoint,
            payload, ChatAuthFor(request.Model), headers, Json, ct, ObserveTextResponse, NativeErrorCode);
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        PrepareCompatibleRequest(request);
        var payload = ChatPayload(request, true);
        var endpoint = await RouteChatAsync(request, payload, ct);
        await foreach (var part in NativeHttp.StreamAsync<Dictionary<string, JsonElement>, ChatCompletionUpdate>(client, endpoint,
            payload, ChatAuthFor(request.Model), headers, Json,
            part => part.AdditionalProperties?.ContainsKey("error") == true, ct, observe: ObserveTextResponse, errorCode: NativeErrorCode,
            observeComment: ObserveChatComment)) yield return part;
    }

    protected virtual Action<System.Net.Http.Headers.HttpRequestHeaders> ChatAuthFor(string model) => ChatAuth();
    protected virtual Func<JsonElement, string?>? NativeErrorCode => null;
    protected virtual Action<string, HttpResponseMessage>? ObserveChatComment => null;

    protected virtual Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, ProviderId, Json, stream);

    protected virtual Task<string> RouteChatAsync(ChatCompletionOptions request, Dictionary<string, JsonElement> payload, CancellationToken ct)
        => Task.FromResult(CompatiblePath("chat/completions"));

    public async Task<OpenAIEmbeddingResponse> EmbedAsync(OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => (await EmbedWithMetadataAsync(request, headers, ct)).Result;

    public async Task<(OpenAIEmbeddingResponse Result, JsonElement Body, Dictionary<string, string?> Headers)> EmbedWithMetadataAsync(
        OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        var (body, upstream) = await SendEmbeddingAsync(client, EmbeddingPayload(request), headers, ct);
        if (Property(body, "data").ValueKind != JsonValueKind.Array) throw new JsonException($"Missing {ProviderId} embeddings.");
        var result = body.Deserialize<OpenAIEmbeddingResponse>(Json) ?? throw new JsonException($"Missing {ProviderId} embedding response.");
        result.Model = String(body, "model") ?? request.Model;
        return (result, EmbeddingMetadataBody(body), EmbeddingResponseHeaders(upstream));
    }

    protected virtual Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, ProviderId, Json);

    protected virtual Task<(JsonElement Body, Dictionary<string, string?> Headers)> SendEmbeddingAsync(HttpClient client,
        Dictionary<string, JsonElement> body, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => NativeHttp.PostJsonAsync(client, CompatiblePath("embeddings"), body, ChatAuth(), headers, Json, ct, errorCode: NativeErrorCode);

    protected virtual JsonElement EmbeddingMetadataBody(JsonElement body) => body;

    protected virtual Dictionary<string, string?> EmbeddingResponseHeaders(Dictionary<string, string?> headers)
        => NativeHttp.SafeResponseMetadataHeaders(headers);
}
