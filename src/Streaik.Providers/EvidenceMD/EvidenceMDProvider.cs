using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;

namespace Streaik.Providers;

public static class EvidenceMDProviderRegistration
{
    public static IServiceCollection AddEvidenceMD(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, EvidenceMDProvider.Id, "https://evidencemd.ai/api/v1/");
        return services.AddProvider<EvidenceMDProvider>(EvidenceMDProvider.Id);
    }
}

internal sealed class EvidenceMDProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "evidencemd";

    public override IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => StaticModelListing.ListAsync(Id, ConfiguredApiKey(), ct);

    protected override void PrepareCompatibleRequest(ChatCompletionOptions request)
    {
        base.PrepareCompatibleRequest(request);
        foreach (var message in request.Messages)
        {
            if (message.Content.Parts is not { } parts) continue;
            if (parts.Any(part => part is not ChatMessageTextPart))
                throw new ProviderRequestException("EvidenceMD accepts only text message content.", 422);
            message.Content = string.Join('\n', parts.OfType<ChatMessageTextPart>().Select(part => part.Text));
        }
    }
}
