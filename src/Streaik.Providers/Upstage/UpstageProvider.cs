using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class UpstageProviderRegistration
{
    public static IServiceCollection AddUpstage(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, UpstageProvider.Id, "https://api.upstage.ai/");
        return services.AddProvider<UpstageProvider>(UpstageProvider.Id);
    }
}

internal sealed partial class UpstageProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id, "v1/"), IResponsesProvider, IDecisionsProvider, INativeChatOptionsProvider, IEmbeddingMetadataProvider
{
    internal const string Id = "upstage";
    private static readonly string[] EmbeddingModels = ["solar-embedding-2-query", "solar-embedding-2-passage"];

    public override Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => base.CompleteChatAsync(PrepareChat(request), headers, ct);

    public override IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => base.StreamChatAsync(PrepareChat(request), headers, ct);

    private static ChatCompletionOptions PrepareChat(ChatCompletionOptions request)
    {
        request.Store = null;
        if (request.Tools?.Any() != true) { request.Tools = null!; request.ToolChoice = null; }
        return request;
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var key = ConfiguredApiKey();
        if (string.IsNullOrWhiteSpace(key)) yield break;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var model in StaticModelListing.ListAsync(Id, key, ct))
        {
            seen.Add(model.Id);
            if (EmbeddingModels.Contains(model.Id, StringComparer.Ordinal)) model.Type = "embedding";
            yield return model;
        }
        foreach (var model in EmbeddingModels)
        {
            ct.ThrowIfCancellationRequested();
            if (seen.Add(model)) yield return new() { Id = model, Name = model, Type = "embedding", OwnedBy = "Upstage" };
        }
    }

    public async Task<OpenAIEmbeddingResponse> EmbedAsync(OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => (await EmbedWithMetadataAsync(request, headers, ct)).Result;

    public async Task<(OpenAIEmbeddingResponse Result, JsonElement Body, Dictionary<string, string?> Headers)> EmbedWithMetadataAsync(
        OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        var key = ApiKey();
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, "v1/embeddings", NativeOptionsPayload.Build(request, Id, Json),
            Bearer(key), headers, Json, ct);
        if (Property(body, "data").ValueKind != JsonValueKind.Array) throw new JsonException("Upstage returned no embeddings.");
        var result = body.Deserialize<OpenAIEmbeddingResponse>(Json) ?? throw new JsonException("Upstage returned no embedding response.");
        result.Model = String(body, "model") ?? request.Model;
        return (result, NativeMediaOptions.SafeResult(body, key), NativeHttp.SafeResponseMetadataHeaders(upstream));
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.PostAsync<ResponseRequest, ResponseResult>(client, "v2/responses", request, Bearer(ApiKey()), headers, ResponseJson.Default, ct);
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        await foreach (var part in NativeHttp.StreamAsync<ResponseRequest, ResponseStreamPart>(client, "v2/responses", request, Bearer(ApiKey()), headers,
            ResponseJson.Default, part => part.Type is "response.completed" or "response.failed" or "response.incomplete" or "error", ct))
            yield return part;
    }
}
