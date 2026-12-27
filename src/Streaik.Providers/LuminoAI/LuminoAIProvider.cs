using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;

namespace Streaik.Providers.LuminoAI;

public static class LuminoAIRegistration
{
    public static IServiceCollection AddLuminoAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, LuminoAIProvider.Id, "https://api.luminoai.co.in/api/v1/");
        return services.AddProvider<LuminoAIProvider>(LuminoAIProvider.Id);
    }
}

internal sealed class LuminoAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "luminoai";
    protected override bool AcceptChatOptionEnvelopes => true;
    public bool UsesScopedChatOptions => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (model.Type is not ("model" or "language" or "chat" or "text" or "llm")) continue;
            model.Type = "language";
            yield return model;
        }
    }
}
