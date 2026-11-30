using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class AICreditsRegistration
{
    public static IServiceCollection AddAICredits(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AICreditsProvider.Id, "https://api.aicredits.in/");
        PublicMediaDelivery.AddClient(services, AICreditsProvider.Delivery);
        services.AddMemoryCache();
        return services.AddProvider<AICreditsProvider>(AICreditsProvider.Id);
    }
}

internal sealed partial class AICreditsProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, "v1/"), IResponsesProvider, IImageModelRoutingProvider,
      IStreamingImagesProvider, IStreamingSpeechProvider, ITranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "aicredits";
    internal const string Delivery = "aicredits-delivery";
    private const int MediaLimit = 25 * 1024 * 1024;
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, prefix: "v1/");

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        // AICredits publishes the catalog separately from the authenticated inference API.
        if (!cache.TryGetValue((Id, "models"), out JsonElement body))
        {
            using var client = CreateClient();
            body = await NativeHttp.GetAsync<JsonElement>(client, "api/models", _ => { }, ct);
            if (Property(body, "data").ValueKind != JsonValueKind.Array) throw new JsonException("Missing AICredits models.");
            cache.Set((Id, "models"), body, TimeSpan.FromMinutes(15));
        }
        foreach (var item in Array(Property(body, "data")))
        {
            if (String(item, "id") is not { Length: > 0 } id) continue;
            var context = Property(item, "context_length");
            var type = String(item, "type") ?? (IsSpeechModel(id) ? "speech" : IsTranscriptionModel(id) ? "transcription" : IsImageId(id) ? "image" : "model");
            yield return new Model { Id = id, Name = String(item, "name") ?? id, OwnedBy = String(item, "provider") ?? Id,
                Type = type, Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item),
                ContextWindow = context.ValueKind == JsonValueKind.Number && context.TryGetInt32(out var number) ? number : null };
        }
    }

    public bool IsSpeechModel(string model) => ModelName(model) is var name && (name is "tts" or "tts-1" or "tts-1-hd"
        || name.EndsWith("-tts", StringComparison.Ordinal) || name.Contains("-tts-", StringComparison.Ordinal));

    public bool IsTranscriptionModel(string model) => ModelName(model) is var name && (name.StartsWith("whisper", StringComparison.Ordinal)
        || name.EndsWith("-transcribe", StringComparison.Ordinal) || name.EndsWith("-transcribe-diarize", StringComparison.Ordinal));

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct)
    {
        if (IsImageId(model)) return true;
        try
        {
            await foreach (var entry in ListModelsAsync(ct))
                if (entry.Id.Equals(model, StringComparison.OrdinalIgnoreCase)) return entry.Type is "image" or "image-generation";
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException)
        {
            // Catalog availability must not prevent text inference.
        }
        return false;
    }

    private static bool IsImageId(string model) => ModelName(model) is var name && (name.StartsWith("gpt-image", StringComparison.Ordinal)
        || name.StartsWith("dall-e", StringComparison.Ordinal) || name.StartsWith("imagen-", StringComparison.Ordinal)
        || name.StartsWith("flux-", StringComparison.Ordinal) || name.StartsWith("flux.", StringComparison.Ordinal));

    private static string ModelName(string model) => model[(model.LastIndexOf('/') + 1)..].ToLowerInvariant();
}
