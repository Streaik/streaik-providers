using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Blink;

public static class BlinkRegistration
{
    public static IServiceCollection AddBlink(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, BlinkProvider.Id, "https://core.blink.new/api/v1/ai/");
        PublicMediaDelivery.AddClient(services, BlinkProvider.Assets);
        services.AddMemoryCache();
        return services.AddProvider<BlinkProvider>(BlinkProvider.Id);
    }
}

internal sealed partial class BlinkProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IImageModelRoutingProvider, IStreamingImagesProvider,
        IStreamingSpeechProvider, IChatAudioRoutingProvider, IVideoProvider
{
    internal const string Id = "blink";
    internal const string Assets = "blink-assets";
    private static readonly string[] SpeechModels = ["tts-1", "tts-1-hd"];
    private static readonly string[] Voices = ["alloy", "echo", "fable", "onyx", "nova", "shimmer"];

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in Array(await ModelsAsync(ct)))
            if (String(item, "id") is { Length: > 0 } model && seen.Add(model))
            {
                var price = Property(item, "pricing");
                var input = Price(price, "input"); var output = Price(price, "output");
                yield return new() { Id = model, Name = String(item, "name") ?? model, Type = ModelType(item, model),
                    OwnedBy = String(item, "owned_by") ?? "Blink", Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item),
                    ContextWindow = Count(item, "context_window"), MaxTokens = Count(item, "max_tokens"),
                    Pricing = input is { } i && output is { } o ? new() { Input = i, Output = o } : null };
            }
        foreach (var model in SpeechModels.SelectMany(model => Voices.Select(voice => $"{model}/{voice}").Prepend(model)))
            if (seen.Add(model)) yield return new() { Id = model, Name = model, Type = "speech", OwnedBy = "Blink" };
    }

    private async Task<JsonElement> ModelsAsync(CancellationToken ct)
    {
        var key = ApiKey();
        var slot = (Id, "models", CredentialScope(key));
        if (cache.TryGetValue<JsonElement>(slot, out var cached)) return cached;
        using var client = CreateClient();
        var raw = await NativeHttp.GetAsync<JsonElement>(client, "models", NativeHttp.Bearer(key), ct);
        var data = Property(raw, "data");
        if (data.ValueKind != JsonValueKind.Array) throw new JsonException("Blink returned an invalid model list.");
        cache.Set(slot, data, TimeSpan.FromMinutes(10));
        return data;
    }

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct)
    {
        // A temporary catalog failure should not prevent ordinary compatible chat calls.
        try { return ModelType(Array(await ModelsAsync(ct)).FirstOrDefault(row => String(row, "id") == model), model) == "image"; }
        catch (Exception ex) when (ex is HttpRequestException or JsonException) { return ModelType(default, model) == "image"; }
    }

    // After ImageRoute resolves the catalog, video can use the same credential-scoped snapshot.
    internal bool IsVideoModel(string model)
    {
        if (cache.TryGetValue<JsonElement>((Id, "models", CredentialScope(ApiKey())), out var catalog))
            return ModelType(Array(catalog).FirstOrDefault(row => String(row, "id") == model), model) == "video";
        return ModelType(default, model) == "video";
    }

    public bool IsSpeechModel(string model) => SpeechModels.Contains(model.Split('/', 2)[0], StringComparer.OrdinalIgnoreCase);
    public bool IsTranscriptionModel(string model) => false;

    private string ModelType(JsonElement item, string model)
    {
        if (IsSpeechModel(model)) return "speech";
        var name = model[(model.LastIndexOf('/') + 1)..].ToLowerInvariant();
        return (String(item, "type") ?? String(item, "modality"))?.ToLowerInvariant() switch
        {
            "embedding" or "embeddings" => "embedding", "speech" or "tts" or "text-to-speech" => "speech",
            "image" or "text-to-image" or "image-to-image" => "image", "video" or "text-to-video" or "image-to-video" => "video",
            "language" or "text" or "chat" => "language",
            _ when name.Contains("embedding", StringComparison.Ordinal) => "embedding",
            _ when name.StartsWith("veo-") || name.StartsWith("sora-") || name.StartsWith("kling-") || name.Contains("video", StringComparison.Ordinal) => "video",
            _ when name.StartsWith("gpt-image") || name.StartsWith("dall-e") || name.StartsWith("imagen-") || name.StartsWith("flux-")
                || name.StartsWith("seedream-") || name.Contains("image-generation", StringComparison.Ordinal) => "image",
            _ => "language"
        };
    }

    private static int? Count(JsonElement row, string field) => Property(row, field) is { ValueKind: JsonValueKind.Number } number
        && number.TryGetInt32(out var count) ? count : null;
    private static decimal? Price(JsonElement row, string field) => decimal.TryParse(Property(row, field).ToString(),
        System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var price) && price >= 0 ? price : null;
    private static string CredentialScope(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
}
