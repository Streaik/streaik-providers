using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;

namespace Streaik.Providers;

public static class ApiAirforceRegistration
{
    public static IServiceCollection AddApiAirforce(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ApiAirforceProvider.Id, "https://api.airforce/v1/");
        PublicMediaDelivery.AddClient(services, ApiAirforceProvider.Assets);
        services.AddMemoryCache();
        return services.AddProvider<ApiAirforceProvider>(ApiAirforceProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class ApiAirforceProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IResponsesProvider, IMessagesProvider, IChatAudioRoutingProvider
{
    internal const string Id = "apiairforce";
    internal const string Assets = "apiairforce-assets";
    private static readonly object PublicCatalog = new();
    private readonly BearerTextEndpoints _text = new(clients, credentials, Id, allowAnonymous: true, defaultAnthropicVersion: "2023-06-01");

    protected override bool HasPublicCatalog => true;

    protected override Action<HttpRequestHeaders> ChatAuth() => ConfiguredApiKey() is { } key && !string.IsNullOrWhiteSpace(key)
        ? NativeHttp.Bearer(key) : static _ => { };

    // The upstream model catalog is public; no caller credentials enter this cache.
    protected override Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
        => cache.GetOrCreateAsync(PublicCatalog, async entry =>
        {
            using var client = CreateClient();
            var catalog = await NativeHttp.GetAsync<JsonElement>(client, "models", static _ => { }, ct);
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10);
            return catalog;
        });

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (model.Type == "model") model.Type = KnownModelType(model.Id) ?? "language";
            yield return model;
        }
    }

    internal async Task<string?> ResolveVercelModelTypeAsync(string model, CancellationToken ct)
    {
        if (KnownModelType(model) is { } known) return known;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await foreach (var item in ListModelsAsync(deadline.Token))
                if (item.Id == model) return item.Type;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or IOException or OperationCanceledException)
        {
            // Catalog errors must not prevent an otherwise valid Chat Completions turn.
        }
        return null;
    }

    private string? KnownModelType(string model) => IsVideoModel(model) ? "video" : IsSpeechModel(model) ? "speech"
        : IsTranscriptionModel(model) ? "transcription" : IsImageModel(model) ? "image"
        : model.Contains("embed", StringComparison.OrdinalIgnoreCase) ? "embedding" : null;

    public static bool IsVideoModel(string model) => HasPrefix(model, "veo", "sora", "kling", "seedance", "wan-", "hailuo", "minimax-video", "vidu", "runway-gen", "ltx-video", "grok-imagine-video")
        || model.EndsWith("-video", StringComparison.OrdinalIgnoreCase);
    public bool IsSpeechModel(string model) => HasPrefix(model, "tts-", "eleven_multilingual", "eleven_turbo", "eleven_flash", "eleven_v3")
        || model.EndsWith("-tts", StringComparison.OrdinalIgnoreCase);
    public bool IsTranscriptionModel(string model) => HasPrefix(model, "scribe", "whisper") || model.EndsWith("-transcribe", StringComparison.OrdinalIgnoreCase);
    private static bool IsImageModel(string model) => HasPrefix(model, "flux", "gpt-image", "dall-e", "imagen", "seedream", "midjourney", "ideogram", "nano-banana", "dirtberry");

    private static bool HasPrefix(string model, params string[] prefixes)
    {
        var name = model.AsSpan(model.LastIndexOf('/') + 1);
        foreach (var prefix in prefixes)
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamResponseAsync(request, headers, ct);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamMessageAsync(request, headers, ct);
}
