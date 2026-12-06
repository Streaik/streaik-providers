using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;

namespace Streaik.Providers.AIRouter;

public static class AIRouterProviderRegistration
{
    public static IServiceCollection AddAIRouter(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AIRouterProvider.Id, "https://api.airouter.io/v1/");
        return services.AddProvider<AIRouterProvider>(AIRouterProvider.Id);
    }
}

internal sealed class AIRouterProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "airouter";

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (model.Id.StartsWith(Id + "/", StringComparison.Ordinal)) model.Id = model.Id[(Id.Length + 1)..];
            if (model.Id.Length > 0 && seen.Add(model.Id)) yield return model;
        }

        if (seen.Add("auto"))
            yield return new() { Id = "auto", Name = "Auto", OwnedBy = "AIRouter", Type = "language",
                Description = "AI Router uses all available models to determine the most appropriate model for a request." };
    }
}
