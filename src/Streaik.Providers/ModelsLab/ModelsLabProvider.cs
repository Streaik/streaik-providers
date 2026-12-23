using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Caching.Memory;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class ModelsLabProviderRegistration
{
    public static IServiceCollection AddModelsLab(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ModelsLabProvider.Id, "https://modelslab.com/");
        PublicMediaDelivery.AddClient(services, ModelsLabProvider.Assets);
        services.AddMemoryCache();
        return services.AddProvider<ModelsLabProvider>(ModelsLabProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class ModelsLabProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleChatProvider(clients, credentials, Id, "api/v7/llm/"), INativeChatOptionsProvider, IMessagesProvider
{
    internal const string Id = "modelslab";
    internal const string Assets = "modelslab-assets";
    private readonly BearerTextEndpoints _text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        messagesPath: "api/v7/llm/v1/messages", providerOptionsEnvelope: true, legacyMetadata: true);

    protected override bool AcceptChatOptionEnvelopes => true;
    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, "api/v7/llm/v1/models", Bearer(key), ct);
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (OptionalApiKey() is not { Length: > 0 } key) yield break;
        await foreach (var model in StaticModelListing.ListAsync(Id, key, ct)) yield return model;
        foreach (var model in await PublicImagesAsync(key, ct)) yield return model;
        await foreach (var model in base.ListModelsAsync(ct)) yield return model;
    }

    private async Task<Model[]> PublicImagesAsync(string key, CancellationToken ct)
    {
        if (cache.TryGetValue<Model[]>("modelslab-public-image-models", out var cached) && cached is not null) return cached;
        try
        {
            var result = await MediaPostAsync("api/v4/dreambooth/model_list", new() { ["key"] = JsonSerializer.SerializeToElement(key) }, key,
                new Dictionary<string, string>(), ct);
            if (result.Body.ValueKind != JsonValueKind.Array) return [];
            var models = Array(result.Body)
                .Where(item => String(item, "model_id") is { Length: > 0 } && String(item, "status") is null or "model_ready")
                .Select(item => new Model { Id = String(item, "model_id")!, Name = String(item, "model_name") ?? String(item, "model_id")!,
                    Description = String(item, "description"), OwnedBy = Id, Type = "image" })
                .DistinctBy(model => model.Id, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(model => model.Id, StringComparer.OrdinalIgnoreCase);
            models.TryAdd("flux", new Model { Id = "flux", Name = "FLUX", OwnedBy = Id, Type = "image" });
            return cache.Set("modelslab-public-image-models", models.Values.ToArray(), TimeSpan.FromMinutes(15));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or IOException or OperationCanceledException)
        {
            return [];
        }
    }

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamMessageAsync(request, headers, ct);
}
