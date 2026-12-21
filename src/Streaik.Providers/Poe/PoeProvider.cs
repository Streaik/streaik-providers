using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class PoeProviderRegistration
{
    public static IServiceCollection AddPoe(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, PoeProvider.Id, "https://api.poe.com/v1/");
        return services.AddProvider<PoeProvider>(PoeProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class PoeProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IResponsesProvider, IMessagesProvider, INativeChatOptionsProvider, IVideoProvider
{
    internal const string Id = "poe";
    private readonly BearerTextEndpoints _text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        providerOptionsEnvelope: true, legacyMetadata: true);

    protected override bool AcceptChatOptionEnvelopes => true;
    public bool UsesScopedChatOptions => true;

    protected override int? ReadContextWindow(JsonElement row)
        => base.ReadContextWindow(row) ?? base.ReadContextWindow(Property(row, "context_window"));

    protected override ModelPricing? Pricing(JsonElement row)
        => ProviderPrices.ReadPair(Property(row, "pricing"), "prompt", "completion");

    protected override string ReadModelType(JsonElement row)
        => (String(row, "type") ?? String(row, "modality"))?.ToLowerInvariant() switch
        {
            "video" or "video-generation" or "text-to-video" or "image-to-video" => "video",
            "language" or "chat" or "text" or "text-generation" => "language",
            null or "" or "model" => IsVideoModel(String(row, "id") ?? "") ? "video" : "language",
            var type => type
        };

    internal static bool IsVideoModel(string model) => ProviderModelJson.IsCommonVideoSlug(model);

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamResponseAsync(request, headers, ct);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamMessageAsync(request, headers, ct);
}
