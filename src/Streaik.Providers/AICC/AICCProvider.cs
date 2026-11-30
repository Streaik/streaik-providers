using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class AICCProviderRegistration
{
    public static IServiceCollection AddAICC(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, "aicc", "https://api.ai.cc/");
        PublicMediaDelivery.AddClient(services, "aicc-media");
        return services.AddProvider<AICCProvider>("aicc", "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class AICCProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, "aicc", "v1/"), INativeChatOptionsProvider, IResponsesProvider, IMessagesProvider,
      IImageModelRoutingProvider, IStreamingImagesProvider, IVideoProvider
{
    private const string Id = "aicc";
    private const string Assets = "aicc-media";
    private readonly BearerTextEndpoints _text = new(clients, credentials, Id, prefix: "v1/", defaultAnthropicVersion: "2023-06-01");

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateResponseAsync(request, headers, ct);
    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamResponseAsync(request, headers, ct);
    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateMessageAsync(request, headers, ct);
    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamMessageAsync(request, headers, ct);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        var root = await FetchModelsAsync(key, ct);
        foreach (var item in Array(root.ValueKind == JsonValueKind.Array ? root : Property(root, "data")))
        {
            if (String(item, "id") is not { Length: > 0 } model || Property(item, "active").ValueKind == JsonValueKind.False) continue;
            var native = model.StartsWith($"{Id}/", StringComparison.Ordinal) ? model[(Id.Length + 1)..] : model;
            if (native.Length == 0) continue;
            var type = String(item, "type");
            var context = Property(item, "context_length");
            yield return new Model
            {
                Id = native, Name = String(item, "name") ?? native, OwnedBy = String(item, "owned_by") ?? Id,
                Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item),
                Type = IsVideoModel(native) ? "video" : IsImageModel(native) ? "image" : type ?? "language",
                ContextWindow = context.ValueKind == JsonValueKind.Number && context.TryGetInt32(out var length) ? length : null,
                Pricing = ProviderPrices.ReadPair(Property(item, "pricing"), "input", "output")
            };
        }
    }

    public Task<bool> IsImageModelAsync(string model, CancellationToken ct) => Task.FromResult(IsImageModel(model));

    private static bool IsImageModel(string model)
        => !IsVideoModel(model) && Contains(model, "image", "dall-e", "seedream", "imagen", "flux", "midjourney", "nano-banana");

    internal static bool IsVideoModel(string model)
        => Contains(model, "video", "sora", "seedance", "veo-", "wan2", "wan-2", "hailuo", "vidu", "kling");

    private static bool Contains(string source, params string[] candidates)
        => candidates.Any(value => source.Contains(value, StringComparison.OrdinalIgnoreCase));
}
