using System.Runtime.CompilerServices;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;

namespace Streaik.Providers;

public static class CloudflareServiceCollectionExtensions
{
    public static IServiceCollection AddCloudflare(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, CloudflareProvider.Id, (sp, client) =>
        {
            var account = sp.GetRequiredService<IConfiguration>()["Providers:cloudflare:AccountId"]?.Trim();
            if (string.IsNullOrEmpty(account) || !account.All(char.IsAsciiHexDigit))
                throw new ProviderRequestException("Configure the Cloudflare Workers AI account ID.", 503);
            client.BaseAddress = new Uri($"https://api.cloudflare.com/client/v4/accounts/{account}/ai/v1/");
        });
        return services.AddProvider<CloudflareProvider>(CloudflareProvider.Id);
    }
}

internal sealed class CloudflareProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IResponsesProvider
{
    internal const string Id = "cloudflare";
    private static readonly HashSet<string> GptOssResponseModels = new(StringComparer.OrdinalIgnoreCase)
    { "@cf/openai/gpt-oss-120b", "@cf/openai/gpt-oss-20b" };
    private readonly BearerTextEndpoints text = new(clients, credentials, Id);

    internal static bool SupportsResponses(string? model) => model is not null && GptOssResponseModels.Contains(model);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            var leaf = model.Id[(model.Id.LastIndexOf('/') + 1)..];
            if (model.Type == "model" && leaf.StartsWith("bge-", StringComparison.OrdinalIgnoreCase)
                && !leaf.StartsWith("bge-reranker", StringComparison.OrdinalIgnoreCase)) model.Type = "embedding";
            yield return model;
        }
    }

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        ValidateResponseModel(request.Model);
        return text.CreateResponseAsync(request, headers, ct);
    }

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        ValidateResponseModel(request.Model);
        throw new ProviderRequestException("Cloudflare Workers AI supports only non-streaming Responses API calls for GPT-OSS models.");
    }

    private static void ValidateResponseModel(string? model)
    {
        if (!SupportsResponses(model))
            throw new ProviderRequestException("Cloudflare Workers AI Responses API supports only '@cf/openai/gpt-oss-120b' and '@cf/openai/gpt-oss-20b'.");
    }
}
