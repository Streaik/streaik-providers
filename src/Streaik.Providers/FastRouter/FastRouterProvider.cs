using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class FastRouterRegistration
{
    public static IServiceCollection AddFastRouter(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, FastRouterProvider.Id, "https://api.fastrouter.ai/api/v1/");
        PublicMediaDelivery.AddClient(services, FastRouterProvider.Assets);
        return services.AddProvider<FastRouterProvider>(FastRouterProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class FastRouterProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), INativeChatOptionsProvider, IResponsesProvider, IMessagesProvider
{
    internal const string Id = "fastrouter", Assets = "fastrouter-assets";
    private const string Auto = "auto", NativeAuto = "fastrouter/auto";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        providerOptionsEnvelope: true, legacyMetadata: true, prepare: (_, body) => MapAuto(body));

    public bool UsesScopedChatOptions => true;

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => MapAuto(NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true));

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);

    protected override JsonElement EmbeddingMetadataBody(JsonElement body) => NativeMediaOptions.SafeResult(body, ApiKey());

    private static Dictionary<string, JsonElement> MapAuto(Dictionary<string, JsonElement> body)
    {
        if (body.GetValueOrDefault("model") is { ValueKind: JsonValueKind.String } model && model.GetString() == Auto)
            NativeMediaOptions.Set(body, "model", NativeAuto);
        return body;
    }

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        var key = ConfiguredApiKey();
        var raw = await NativeHttp.GetAsync<JsonElement>(client, "models", string.IsNullOrWhiteSpace(key) ? _ => { } : Bearer(key), ct);
        var seen = new HashSet<(string, string)>();
        foreach (var item in Array(Property(raw, "data")))
        {
            if (String(item, "id") is not { Length: > 0 } id || Property(item, "is_active").ValueKind == JsonValueKind.False
                || Property(item, "active").ValueKind == JsonValueKind.False) continue;
            if (id == NativeAuto) id = Auto; // The public alias already includes the gateway's provider prefix.
            var top = Property(item, "top_provider");
            foreach (var type in Types(item))
                if (seen.Add((id, type)))
                    yield return new() { Id = id, Type = type, Name = String(item, "name") ?? id,
                        OwnedBy = String(item, "owned_by") ?? String(item, "creator") ?? Id, Description = String(item, "description"),
                        ContextWindow = ReadContextWindow(item) ?? ReadContextWindow(top),
                        MaxTokens = ReadMaxTokens(item) ?? (Property(top, "max_completion_tokens") is { ValueKind: JsonValueKind.Number } max
                            && max.TryGetInt32(out var count) ? count : null), Created = ProviderModelJson.ReadCreated(item) };
        }
        if (seen.Add((Auto, "language")))
            yield return new() { Id = Auto, Type = "language", Name = "Auto Router", OwnedBy = Id,
                Description = "Uses FastRouter's intelligent routing engine." };
    }

    private static IEnumerable<string> Types(JsonElement model)
    {
        var declared = Strings(Array(Property(model, "types")).Append(Property(model, "type")).Append(Property(model, "category")))
            .Select(ModelType).OfType<string>().ToArray();
        if (declared.Length > 0) return declared;

        var architecture = Property(model, "architecture");
        var inputs = Strings(Array(Property(architecture, "input_modalities"))).ToArray();
        var outputs = Strings(Array(Property(architecture, "output_modalities"))).ToArray();
        var categories = Strings(Array(Property(Property(model, "models_extra_params"), "category")))
            .Select(ModelType).OfType<string>().ToArray();
        var parameters = Strings(Array(Property(model, "supported_parameters"))).ToArray();
        var transcribes = categories.Contains("transcription") || inputs is ["audio"];
        var speaks = categories.Contains("speech") || parameters.Any(name => name is "voice" or "output_audio_codec");
        return outputs.Select(output => output switch
        {
            "text" => transcribes ? "transcription" : "language",
            "audio" => speaks ? "speech" : null,
            _ => ModelType(output)
        }).OfType<string>().Concat(categories).DefaultIfEmpty(outputs.Length == 0 ? "language" : "other");

        static IEnumerable<string> Strings(IEnumerable<JsonElement> values)
            => values.Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()!.Trim().ToLowerInvariant());

        static string? ModelType(string value) => value.Replace('_', '-').Replace(' ', '-') switch
        {
            "text" or "chat" or "llm" or "language" => "language",
            "image" or "image-generation" or "text-to-image" or "image-to-image" => "image",
            "video" or "video-generation" or "text-to-video" or "image-to-video" => "video",
            "speech" or "tts" or "text-to-speech" => "speech",
            "transcription" or "stt" or "asr" or "speech-to-text" => "transcription",
            "vector" or "embeddings" or "embedding" => "embedding",
            _ => null
        };
    }

    internal async Task<string?> ResolveMediaTypeAsync(string model, CancellationToken ct)
    {
        if (model is Auto or NativeAuto) return null;
        try
        {
            string? media = null;
            await foreach (var item in ListModelsAsync(ct))
            {
                if (item.Id != model) continue;
                if (item.Type == "language") return null;
                if (item.Type is "video" or "speech" or "transcription" or "image") media ??= item.Type;
            }
            return media;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            // Catalog unavailability must not prevent ordinary chat requests.
            return null;
        }
    }
}
