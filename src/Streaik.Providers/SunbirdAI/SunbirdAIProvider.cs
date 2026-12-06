using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;

namespace Streaik.Providers;

public static class SunbirdAIProviderRegistration
{
    public static IServiceCollection AddSunbirdAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SunbirdAIProvider.Id, "https://api.sunbird.ai/tasks/");
        PublicMediaDelivery.AddClient(services, SunbirdAIProvider.Assets);
        return services.AddProvider<SunbirdAIProvider>(SunbirdAIProvider.Id);
    }
}

internal sealed partial class SunbirdAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IChatAudioRoutingProvider,
      ISpeechProvider, IStreamingSpeechEventsProvider, ITranscriptionProvider, INativeAudioTranscriptionProvider, IStreamingTranscriptionProvider
{
    internal const string Id = "sunbirdai", Assets = Id + "-assets";

    public override IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => StaticModelListing.ListAsync(Id, ConfiguredApiKey(), ct);

    public bool IsSpeechModel(string model) => model is "orpheus-3b-tts" or "spark-tts";
    public bool IsTranscriptionModel(string model) => model == "whisper-large-v3";

    protected override void PrepareCompatibleRequest(ChatCompletionOptions request)
    {
        base.PrepareCompatibleRequest(request);
        foreach (var message in request.Messages)
        {
            if (message.Content.Kind != ChatMessageContentKind.Parts) continue;
            if (message.Content.Parts!.Any(part => part is not ChatMessageTextPart))
                throw new ProviderRequestException("SunbirdAI chat requires text content.", 422);
            message.Content = ChatMessageContentExtensions.ToText(message.Content)!;
        }
    }
}
