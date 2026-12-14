using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class VolinkRegistration
{
    public static IServiceCollection AddVolink(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, VolinkProvider.Id, "https://api.volink.org/v1/");
        services.AddMemoryCache();
        return services.AddProvider<VolinkProvider>(VolinkProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class VolinkProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IResponsesProvider, IMessagesProvider
{
    internal const string Id = "volink";
    private readonly BearerTextEndpoints _text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        providerOptionsEnvelope: true, legacyMetadata: true);

    protected override bool AcceptChatOptionEnvelopes => true;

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
        var cacheKey = (Id, "models", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))));
        if (!cache.TryGetValue(cacheKey, out JsonElement data))
        {
            data = Property(await FetchModelsAsync(key, ct), "data");
            if (data.ValueKind != JsonValueKind.Array) throw new JsonException("Volink model discovery did not return a data array.");
            cache.Set(cacheKey, data, TimeSpan.FromMinutes(15));
        }

        foreach (var item in data.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            if (String(item, "id") is not { } model || string.IsNullOrWhiteSpace(model)) continue;
            yield return new()
            {
                Id = model, Name = String(item, "name") ?? model, OwnedBy = String(item, "owned_by") ?? Id,
                Type = (String(item, "type")?.ToLowerInvariant()) switch { "decisions" => "decision", null => InferType(model), var type => type },
                Created = ProviderModelJson.ReadCreated(item), Description = String(item, "description"),
                ContextWindow = Integer(item, "context_window"), MaxTokens = Integer(item, "max_tokens") ?? Integer(item, "max_completion_tokens"),
                Tags = Array(Property(item, "tags")).Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()!).ToArray()
            };
        }
    }

    private static int? Integer(JsonElement item, string name)
        => Property(item, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : null;

    private static string InferType(string model)
    {
        var id = model.ToLowerInvariant();
        bool Contains(params string[] parts) => parts.Any(part => id.Contains(part, StringComparison.Ordinal));
        if (Contains("whisper", "transcribe", "-asr", "speech-to-text") || Contains("voxtral") && !Contains("tts")) return "transcription";
        if (Contains("tts", "text-to-speech", "cartesia", "orpheus", "kokoro", "chatterbox")) return "speech";
        if (Contains("rerank")) return "reranking";
        if (Contains("embed", "bge-m3", "bge-multilingual")) return "embedding";
        if (Contains("video", "sora", "seedance", "veo-", "wan-", "wan2", "wan3", "pixverse", "runway", "hailuo", "t2v", "i2v", "r2v")) return "video";
        if (Contains("image", "flux", "stable-diffusion", "sdxl", "sd3.5", "dall-e", "dalle", "imagen", "ideogram", "riverflow",
            "kandinsky", "dreamshaper", "bria", "seedream", "recraft", "hidream", "upscale")) return "image";
        if (Contains("realtime", "-live")) return "audio";
        return "language";
    }
}
