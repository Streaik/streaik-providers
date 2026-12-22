using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;

namespace Streaik.Providers.MIAPI;

public static class MIAPIRegistration
{
    public static IServiceCollection AddMIAPI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, MIAPIProvider.Id, "https://api.miapi.uk/v1/");
        return services.AddProvider<MIAPIProvider>(MIAPIProvider.Id);
    }
}

internal sealed class MIAPIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "miapi";
    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;

    public override IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => StaticModelListing.ListAsync(Id, ConfiguredApiKey(), ct);

    protected override void PrepareCompatibleRequest(ChatCompletionOptions request)
    {
        base.PrepareCompatibleRequest(request);
        // MIAPI's text turns use strings. Don't discard extensions from richer native content.
        foreach (var message in request.Messages)
            if (message.Content.Parts is { } parts && parts.All(part =>
                part is ChatMessageTextPart { PromptCacheBreakpoint: null, AdditionalProperties: null or { Count: 0 } }))
                message.Content = string.Concat(parts.Cast<ChatMessageTextPart>().Select(part => part.Text));
    }
}
