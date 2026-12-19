using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Aderra;

public static class AderraRegistration
{
    public static IServiceCollection AddAderra(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AderraProvider.Id, "https://api.aderra.ai/v1/");
        PublicMediaDelivery.AddClient(services, AderraProvider.Assets);
        services.AddMemoryCache();
        return services.AddProvider<AderraProvider>(AderraProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class AderraProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IResponsesProvider, IMessagesProvider
{
    internal const string Id = "aderra";
    internal const string Assets = "aderra-assets";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01");

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);

    private async Task<JsonElement> GetAsync(string path, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, path, ChatAuth(), ct);
    }

    private async Task<JsonElement> PricesAsync(CancellationToken ct)
    {
        // This is the platform price list, not the caller's wallet or spend.
        _ = ApiKey();
        var cacheKey = (Id, "price-list");
        if (cache.TryGetValue(cacheKey, out JsonElement cached)) return cached;
        var prices = await GetAsync("usage/prices", ct);
        return cache.Set(cacheKey, prices, TimeSpan.FromMinutes(5));
    }

    internal async Task<string?> ResolveMediaTypeAsync(string model, CancellationToken ct)
    {
        if (IsSpeechModel(model)) return "speech";
        if (IsMusicModel(model)) return "music";
        foreach (var (id, _, type) in MediaModels(await PricesAsync(ct)))
            if (id == model && type is "video" or "image") return type;
        return null;
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var seen = new HashSet<(string, string)>();
        await foreach (var model in base.ListModelsAsync(ct))
        {
            model.Type = "language";
            if (seen.Add((model.Id, model.Type))) yield return model;
        }

        foreach (var (id, name, type) in MediaModels(await PricesAsync(ct)))
            if (seen.Add((id, type))) yield return Describe(id, name, type);
        var speech = await GetAsync("audio/models", ct);
        foreach (var entry in Array(Property(speech, "data")))
        {
            if (String(entry, "id") is not { Length: > 0 } id) continue;
            if (seen.Add((id, "speech"))) yield return Describe(id, id, "speech");
            var voices = await GetAsync("audio/voices?model=" + Uri.EscapeDataString(id), ct);
            foreach (var voice in Array(Property(voices, "data")))
                if (String(voice, "id") is { Length: > 0 } voiceId && seen.Add(($"{id}/{voiceId}", "speech")))
                    yield return new Model { Id = $"{id}/{voiceId}", Name = $"{id} · {voiceId}", Type = "speech", OwnedBy = Id, Tags = ["voice"], Description = String(voice, "description") };
        }
        foreach (var id in MusicModels)
            if (seen.Add((id, "language"))) yield return Describe(id, id, "language");
    }

    private static Model Describe(string id, string name, string type) => new()
    {
        Id = id, Name = name, OwnedBy = Id, Type = type, Tags = type == "video" ? ["video"] : null
    };

    private static IEnumerable<(string Id, string Name, string Type)> MediaModels(JsonElement priceList)
    {
        foreach (var (section, type) in new[] { ("image", "image"), ("video", "video"), ("speech", "speech"), ("music", "language") })
            foreach (var row in Array(Property(priceList, section)))
                if ((String(row, "model") ?? String(row, "id")) is { Length: > 0 } model)
                    yield return (model, String(row, "name") ?? String(row, "model_name") ?? model, type);
    }
}
