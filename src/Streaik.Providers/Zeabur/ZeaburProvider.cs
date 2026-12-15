using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;

namespace Streaik.Providers;

public static class ZeaburRegistration
{
    public static IServiceCollection AddZeabur(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ZeaburProvider.Id, "https://sfo1.aihub.zeabur.ai/v1/");
        return services.AddProvider<ZeaburProvider>(ZeaburProvider.Id);
    }
}

internal sealed class ZeaburProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "zeabur";
    protected override bool AcceptChatOptionEnvelopes => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (model.Type is null or "model" or "other" or "chat") model.Type = "language";
            yield return model;
        }
    }
}
