using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class CallMissedProviderRegistration
{
    public static IServiceCollection AddCallMissed(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, CallMissedProvider.Id, "https://api.callmissed.com/v1/");
        PublicMediaDelivery.AddClient(services, CallMissedProvider.Assets);
        return services.AddProvider<CallMissedProvider>(CallMissedProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class CallMissedProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IMessagesProvider
{
    internal const string Id = "callmissed";
    internal const string Assets = "callmissed-assets";
    private readonly BearerTextEndpoints _messages = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01");

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _messages.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _messages.StreamMessageAsync(request, headers, ct);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        var body = await FetchModelsAsync(key, ct);
        foreach (var entry in Array(body.ValueKind == JsonValueKind.Array ? body : Property(body, "data")))
        {
            if (String(entry, "id") is not { } model || string.IsNullOrWhiteSpace(model)) continue;
            var type = String(entry, "type") ?? InferModelType(model);
            yield return new()
            {
                Id = model, Name = String(entry, "name") ?? model, Description = String(entry, "description"),
                OwnedBy = String(entry, "owned_by") ?? model.Split('/')[0], Type = type,
                Created = ProviderModelJson.ReadCreated(entry),
                ContextWindow = ReadInt(entry, "context_window") ?? ReadInt(entry, "context_length"),
                MaxTokens = ReadInt(entry, "max_tokens"), Pricing = Pricing(entry), Tags = type == "realtime" ? ["realtime"] : null
            };
        }
    }

    protected override ModelPricing? Pricing(JsonElement model)
    {
        var pricing = Property(model, "pricing");
        decimal? Price(string name) => ProviderPrices.TokenPrice(Property(pricing, name));
        var input = Price("input") ?? Price("prompt");
        var output = Price("output") ?? Price("completion");
        return input is null && output is null ? null : new()
        {
            Input = input ?? 0m, Output = output ?? 0m,
            InputCacheRead = Price("input_cache_read"), InputCacheWrite = Price("input_cache_write")
        };
    }

    protected override JsonElement EmbeddingMetadataBody(JsonElement body) => NativeMediaOptions.SafeResult(body, ApiKey());

    private static int? ReadInt(JsonElement entry, string field) => Property(entry, field) switch
    {
        { ValueKind: JsonValueKind.Number } value when value.TryGetInt32(out var number) => number,
        { ValueKind: JsonValueKind.String } value when int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) => number,
        _ => null
    };

    private static string InferModelType(string model)
    {
        var id = model.ToLowerInvariant();
        bool Has(params string[] terms) => terms.Any(id.Contains);
        if (Has("whisper", "transcribe", "-asr", "speech-to-text") || id.Contains("voxtral") && !id.Contains("tts")) return "transcription";
        if (Has("tts", "text-to-speech", "cartesia", "orpheus", "kokoro", "chatterbox")) return "speech";
        if (Has("embed", "bge-m3", "bge-multilingual")) return "embedding";
        if (Has("realtime", "livekit")) return "realtime";
        if (Has("image", "imagen", "dall-e", "flux", "sdxl", "stable-diffusion", "ideogram")) return "image";
        return "language";
    }
}
