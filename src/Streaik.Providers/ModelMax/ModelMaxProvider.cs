using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.ModelMax;

public static class ModelMaxRegistration
{
    public static IServiceCollection AddModelMax(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ModelMaxProvider.Id, "https://api.modelmax.io/v1/");
        PublicMediaDelivery.AddClient(services, ModelMaxProvider.Assets);
        return services.AddProvider<ModelMaxProvider>(ModelMaxProvider.Id);
    }
}

internal sealed partial class ModelMaxProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IMessagesProvider, IImageProvider, IStreamingImagesProvider, IVideoProvider
{
    internal const string Id = "modelmax";
    internal const string Assets = Id + "-assets";
    private readonly BearerTextEndpoints _messages = new(clients, credentials, Id, providerOptionsEnvelope: true, legacyMetadata: true);

    protected override bool AcceptChatOptionEnvelopes => true;

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _messages.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _messages.StreamMessageAsync(request, headers, ct);

    protected override string ReadModelType(JsonElement model)
        => String(model, "type")?.ToLowerInvariant() switch
        {
            "image" or "image_generation" or "text-to-image" => "image",
            "video" or "video_generation" or "text-to-video" or "image-to-video" => "video",
            "chat" or "language" or "text" => "language",
            _ => ModelType(String(model, "id") ?? "")
        };

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (model.Type == "video") model.Tags = ["video"];
            yield return model;
        }
    }

    internal static string ModelType(string id)
    {
        var name = id.Split('/')[^1].ToLowerInvariant();
        if (name.StartsWith("veo-", StringComparison.Ordinal)) return "video";
        if (name.StartsWith("imagen-", StringComparison.Ordinal) || name.StartsWith("nano-banana", StringComparison.Ordinal)
            || name.StartsWith("gemini-", StringComparison.Ordinal) && name.Contains("-image", StringComparison.Ordinal)) return "image";
        return "language";
    }
}
