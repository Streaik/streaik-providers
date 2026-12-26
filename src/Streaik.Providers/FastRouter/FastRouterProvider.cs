using System.Globalization;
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
        var raw = await NativeHttp.GetAsync<JsonElement>(client, "models", _ => { }, ct);
        var seen = new HashSet<(string, string)>();
        foreach (var item in Array(Property(raw, "data")))
        {
            if (String(item, "id") is not { Length: > 0 } id || Property(item, "is_active").ValueKind == JsonValueKind.False
                || Property(item, "active").ValueKind == JsonValueKind.False) continue;
            if (id == NativeAuto) id = Auto; // The public alias already includes the gateway's provider prefix.
            var top = Property(item, "top_provider");
            foreach (var type in Types(item, id))
                if (seen.Add((id, type)))
                    yield return new() { Id = id, Type = type, Name = String(item, "name") ?? id,
                        OwnedBy = String(item, "owned_by") ?? String(item, "creator") ?? Id, Description = String(item, "description"),
                        ContextWindow = ReadContextWindow(item) ?? ReadContextWindow(top),
                        MaxTokens = ReadMaxTokens(item) ?? (Property(top, "max_completion_tokens") is { ValueKind: JsonValueKind.Number } max
                            && max.TryGetInt32(out var count) ? count : null), Created = ProviderModelJson.ReadCreated(item),
                        Pricing = ReadPricing(item, id, type) };
        }
        if (seen.Add((Auto, "language")))
            yield return new() { Id = Auto, Type = "language", Name = "Auto Router", OwnedBy = Id,
                Description = "Uses FastRouter's intelligent routing engine." };
    }

    private static IEnumerable<string> Types(JsonElement model, string id)
    {
        var declared = Strings(Array(Property(model, "types")).Append(Property(model, "type")).Append(Property(model, "category")))
            .Select(ModelType).OfType<string>().ToArray();
        var architecture = Property(model, "architecture");
        var inputs = Strings(Array(Property(architecture, "input_modalities"))).ToArray();
        var outputs = Strings(Array(Property(architecture, "output_modalities"))).ToArray();
        var categories = Strings(Array(Property(Property(model, "models_extra_params"), "category"))).ToArray();
        var types = declared.Concat(categories.Select(ModelType).OfType<string>()).ToList();
        var parameters = Strings(Array(Property(model, "supported_parameters"))).ToArray();
        var decision = types.Contains("decision") || outputs.Any(output => ModelType(output) == "decision") || parameters.Contains("questions");
        if (decision || id is "gpt-6-luna" or "openai/gpt-6-luna") types.Add("decision");
        var transcribes = types.Contains("transcription") || inputs is ["audio"];
        var nonSpeech = categories.Any(category => category is "music generation" or "audio generation" or "speech to speech")
            || parameters.Any(name => name is "music_length_ms" or "composition_plan" or "turn_detection");
        var speaks = types.Contains("speech") || !nonSpeech && (inputs is ["text"] || inputs.Length == 0)
            && parameters.Any(name => name is "speaker" or "voice" or "output_audio_codec");
        types.AddRange(outputs.Select(output => output switch
        {
            "text" => transcribes ? "transcription" : decision && !declared.Contains("language") ? null : "language",
            "audio" => speaks ? "speech" : null,
            _ => ModelType(output)
        }).OfType<string>());
        return types.DefaultIfEmpty(outputs.Length == 0 ? "language" : "other");

        static IEnumerable<string> Strings(IEnumerable<JsonElement> values)
            => values.Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()!.Trim().ToLowerInvariant());

        static string? ModelType(string value) => value.Replace('_', '-').Replace(' ', '-') switch
        {
            "text" or "chat" or "llm" or "language" => "language",
            "image" or "image-generation" or "text-to-image" or "image-to-image" => "image",
            "video" or "video-generation" or "text-to-video" or "image-to-video" => "video",
            "speech" or "tts" or "text-to-speech" => "speech",
            "transcription" or "stt" or "asr" or "speech-to-text" => "transcription",
            "decision" or "decisions" or "systemone" => "decision",
            "vector" or "embeddings" or "embedding" => "embedding",
            _ => null
        };
    }

    private static ModelPricing? ReadPricing(JsonElement item, string id, string type)
    {
        var rates = Property(item, "pricing");
        if (ReadRate(rates, "prompt") is not { } input) return null;
        var output = ReadRate(rates, "completion");
        if (type == "decision")
        {
            // Luna's shared catalog record is priced for chat, not for the Decisions endpoint.
            return id is "gpt-6-luna" or "openai/gpt-6-luna" ? null : new() { Input = input, Output = 0 };
        }
        // These speech models publish per-character input rates, not per-token rates.
        if (type == "speech" && (id.StartsWith("elevenlabs/eleven-", StringComparison.Ordinal) || id is "openai/tts-1" or "openai/tts-1-hd")
            && output is null or 0) return new() { Input = input, Output = 0 };
        return null;
    }

    private static decimal? ReadRate(JsonElement rates, string name) => Property(rates, name) switch
    {
        { ValueKind: JsonValueKind.String } value when decimal.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var rate) && rate >= 0 => rate,
        _ => null
    };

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
                if (item.Type is "video" or "speech" or "transcription" or "image" or "decision") media ??= item.Type;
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
