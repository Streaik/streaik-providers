using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class VercelGatewayProviderRegistration
{
    public static IServiceCollection AddVercel(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, VercelGatewayProvider.Id, "https://ai-gateway.vercel.sh/v1/");
        return services.AddProvider<VercelGatewayProvider>(VercelGatewayProvider.Id);
    }
}

internal sealed class VercelGatewayProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "vercel";

    protected override bool AcceptChatOptionEnvelopes => true;
    public bool UsesScopedChatOptions => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (model.Type?.ToLowerInvariant() is "language" or "text-generation" or "chat"
                || model.Type == "model" && !NonChatModel(model.Id))
            {
                model.Type = "language";
                yield return model;
            }
        }
    }

    protected override string? ReadModelType(JsonElement row)
        => String(row, "type")?.Trim() is { Length: > 0 } type ? type : null;

    protected override ModelPricing? Pricing(JsonElement row)
        => ProviderPrices.ReadPair(Property(row, "pricing"), "prompt", "completion");

    private static bool NonChatModel(string id)
    {
        var slug = id[(id.LastIndexOf('/') + 1)..].ToLowerInvariant();
        return ProviderModelJson.IsCommonVideoSlug(slug) || slug.Contains("embed") || slug.Contains("rerank")
            || slug.Contains("tts") || slug.Contains("transcrib") || slug.Contains("whisper") || slug.Contains("realtime")
            || slug.Contains("-live") || slug.Contains("image") || slug.Contains("flux") || slug.Contains("imagen")
            || slug.Contains("dall-e") || slug.Contains("ideogram") || slug.Contains("diffusion") || slug.Contains("sdxl");
    }
}
