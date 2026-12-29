using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.FOTOhub;

public static class FOTOhubRegistration
{
    public static IServiceCollection AddFOTOhub(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, FOTOhubProvider.Id, "https://apis.fotohub.app/v1/");
        PublicMediaDelivery.AddClient(services, FOTOhubProvider.Assets);
        services.AddMemoryCache();
        return services.AddProvider<FOTOhubProvider>(FOTOhubProvider.Id, "X-Idempotency-Key");
    }
}

internal sealed partial class FOTOhubProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleChatProvider(clients, credentials, Id, "ai/", body => String(Property(body, "detail"), "code") ?? String(Property(body, "error"), "code")),
      INativeChatOptionsProvider, IChatAudioRoutingProvider
{
    internal const string Id = "fotohub";
    internal const string Assets = "fotohub-assets";
    protected override bool AcceptChatOptionEnvelopes => true;

    protected override void PrepareCompatibleRequest(ChatCompletionOptions request)
    {
        base.PrepareCompatibleRequest(request);
        if (request.MaxCompletionTokens is { } limit && request.MaxTokens is null)
        {
            request.MaxTokens = limit;
            request.MaxCompletionTokens = null;
        }
    }

    // The catalog omits speech engines and uses a single service entry for both transcription models.
    private static readonly string[] Speech = ["grok", "ida-voice", "azure-voice", "elevenlabs-multilingual-v2", "elevenlabs-v3",
        "elevenlabs-v4", "elevenlabs-flash-v2.5", "elevenlabs-v4-turbo", "minimax-speech-2.8-hd", "minimax-speech-2.8-turbo",
        "tts/polly", "tts/azure", "speech/gpt"];
    private static readonly string[] GrokVoices = "ara carina celeste eve iris luna lux altair atlas castor cosmo helios helix kepler leo lumen naksh orion perseus rex rigel sal sirius ursa zagan zenith".Split(' ');
    private static readonly string[] Music = ["fotohub-music", "lyria-3", "lyria-3-pro", "minimax-music-2.6", "minimax-music-3.0",
        "mureka-song-9.5", "mureka-instrumental-9.5", "mureka-easy-song-9.5", "elevenlabs-music-2.5"];
    private static bool IsEffect(string model) => model is "sfx" or "elevenlabs-sfx-v3" or "kling-sfx";
    internal static bool IsGeneratedAudio(string model) => Music.Contains(model) || IsEffect(model);
    public bool IsSpeechModel(string model) => Speech.Contains(model) || model == "elevenlabs" || model.StartsWith("grok/", StringComparison.Ordinal);
    public bool IsTranscriptionModel(string model) => model is "default" or "grok";

    private async Task<JsonElement> CatalogAsync(CancellationToken ct)
    {
        var key = (Id, "models");
        if (cache.TryGetValue(key, out JsonElement cached)) return cached;
        using var client = CreateClient();
        var root = await NativeHttp.GetAsync<JsonElement>(client, "models", _ => { }, ct);
        var rows = Property(root, "models");
        if (rows.ValueKind != JsonValueKind.Array) throw new JsonException("Missing FOTOhub models.");
        return cache.Set(key, rows, TimeSpan.FromMinutes(5));
    }

    private static string? Kind(JsonElement row, string model)
    {
        if (Property(row, "is_active").ValueKind == JsonValueKind.False) return null;
        // The same categories also include analysis, OCR, avatars and editing services.
        return String(row, "category") switch
        {
            "chat" => "language",
            "image" when model is not ("face-detection" or "nsfw-detection" or "ocr" or "photo-analysis")
                && String(Property(row, "metadata"), "endpoint") is null or "/v1/ai/generate/image" => "image",
            "video" when model is not ("seedance" or "kling-avatar" or "kling-lipsync" or "hailuo-h3-regen")
                && !model.StartsWith("kling-motion-", StringComparison.Ordinal)
                && String(Property(row, "metadata"), "endpoint") is null or "/v1/ai/generate/video" => "video",
            "music" or "audio" when IsGeneratedAudio(model) => "language",
            _ => null
        };
    }

    internal async Task<string?> ResolveMediaTypeAsync(string model, CancellationToken ct)
    {
        if (IsSpeechModel(model)) return "speech";
        if (IsTranscriptionModel(model)) return "transcription";
        if (IsGeneratedAudio(model)) return "music";
        if (model.StartsWith("gpt-", StringComparison.Ordinal) && !model.StartsWith("gpt-image-", StringComparison.Ordinal)) return null;
        foreach (var row in Array(await CatalogAsync(ct)))
            if (String(row, "id") == model && Kind(row, model) is "image" or "video") return String(row, "category");
        return null;
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var seen = new HashSet<(string, string)>();
        foreach (var row in Array(await CatalogAsync(ct)))
        {
            if (String(row, "id") is not { Length: > 0 } id || Kind(row, id) is not { } type || !seen.Add((id, type))) continue;
            var model = Describe(id, type);
            model.Name = String(row, "name") ?? id;
            model.Description = String(row, "description");
            model.OwnedBy = String(row, "provider") ?? Id;
            model.ContextWindow = ReadContextWindow(row);
            model.MaxTokens = ProviderModelJson.ReadInt32(row, "max_output_tokens");
            if (String(row, "category") == "chat" && Amount(Property(row, "input_price_per_1k_tokens")) is { } input
                && Amount(Property(row, "output_price_per_1k_tokens")) is { } output)
                model.Pricing = new() { Input = input / 1000m, Output = output / 1000m };
            yield return model;
        }
        foreach (var id in Speech) yield return Describe(id, "speech");
        foreach (var voice in GrokVoices) yield return Describe("grok/" + voice, "speech", ["voice"]);
        foreach (var id in new[] { "default", "grok" }) yield return Describe(id, "transcription");
        foreach (var id in new[] { "fotohub-music", "sfx" })
            if (seen.Add((id, "language"))) yield return Describe(id, "language");
    }

    private static Model Describe(string id, string type, string[]? tags = null) => new()
    {
        Id = id, Name = id, Type = type, OwnedBy = Id, Tags = type == "video" ? ["video"] : tags
    };

    private static decimal? Amount(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var n) && n >= 0 ? n : null;
    private static decimal? Charge(JsonElement raw) => Amount(Property(raw, "cost_usd")) ?? Amount(Property(Property(raw, "billing"), "cost_usd"));

    private static IReadOnlyDictionary<string, string> WithIdempotency(IReadOnlyDictionary<string, string> headers)
    {
        const string name = "X-Idempotency-Key";
        if (headers.Keys.Contains(name, StringComparer.OrdinalIgnoreCase)) return headers;
        return new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase) { [name] = Guid.NewGuid().ToString() };
    }

    private static decimal? TakeCharge(Dictionary<string, JsonElement>? fields)
    {
        if (fields is null) return null;
        fields.Remove("billing", out var billing);
        fields.Remove("cost_usd", out var cost);
        fields.Remove("currency");
        fields.Remove("balance_usd");
        fields.Remove("refunded_usd");
        return Amount(cost) ?? Amount(Property(billing, "cost_usd"));
    }

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await base.CompleteChatAsync(request, WithIdempotency(headers), ct);
        if (TakeCharge(result.AdditionalProperties) is { } cost)
            (result.MetadataExtensions ??= new())["gateway"] = JsonSerializer.SerializeToElement(new { cost });
        return result;
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var part in base.StreamChatAsync(request, WithIdempotency(headers), ct))
        {
            if (part.AdditionalProperties is { } fields && TakeCharge(fields) is { } cost)
            {
                var metadata = fields.GetValueOrDefault("metadata") is { ValueKind: JsonValueKind.Object } prior
                    ? prior.Deserialize<Dictionary<string, JsonElement>>()! : new();
                metadata["gateway"] = JsonSerializer.SerializeToElement(new { cost });
                fields["metadata"] = JsonSerializer.SerializeToElement(metadata);
            }
            yield return part;
        }
    }
}
