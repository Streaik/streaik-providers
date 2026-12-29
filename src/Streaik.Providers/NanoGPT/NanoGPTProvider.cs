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

public static class NanoGPTRegistration
{
    public static IServiceCollection AddNanoGPT(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, NanoGPTProvider.Id, "https://nano-gpt.com/api/");
        PublicMediaDelivery.AddClient(services, NanoGPTProvider.Delivery);
        return services.AddProvider<NanoGPTProvider>(NanoGPTProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class NanoGPTProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, "v1/"), IResponsesProvider, IMessagesProvider, INativeChatOptionsProvider
{
    internal const string Id = "nanogpt";
    internal const string Delivery = "nanogpt-delivery";

    private readonly BearerTextEndpoints text = new(clients, credentials, Id, prefix: "v1/", defaultAnthropicVersion: "2023-06-01",
        providerOptionsEnvelope: true, legacyMetadata: true);

    public bool UsesScopedChatOptions => true;

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);

    private static readonly (string Path, string Family)[] Catalogs =
    [
        ("v1/models?detailed=true", "language"), ("v1/decision-models", "decision"), ("v1/images/models", "image"),
        ("v1/audio-models?detailed=true&type=all", "audio"), ("v1/video-models?detailed=true", "video")
    ];

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        var seen = new HashSet<(string Id, string Type)>();
        foreach (var (path, family) in Catalogs)
        {
            var result = await NativeHttp.GetAsync<JsonElement>(client, path, _ => { }, ct);
            foreach (var item in Array(result.ValueKind == JsonValueKind.Array ? result : Property(result, "data")))
            {
                if (String(item, "id") is not { Length: > 0 } model || Property(item, "active").ValueKind == JsonValueKind.False) continue;
                foreach (var type in ModelTypes(item, model, family))
                    if (seen.Add((model, type)))
                        yield return new Model
                        {
                            Id = model, Name = String(item, "name") ?? model, Description = ReadModelDescription(item),
                            OwnedBy = String(item, "owned_by") ?? Id, Created = ProviderModelJson.ReadCreated(item),
                            Type = type, ContextWindow = ReadContextWindow(item), MaxTokens = ReadMaxTokens(item)
                        };
            }
        }
    }

    private static IEnumerable<string> ModelTypes(JsonElement item, string model, string family)
    {
        var name = model.ToLowerInvariant();
        if (family == "language")
        {
            yield return String(item, "type") is "embedding" or "embeddings" || name.Contains("embed", StringComparison.Ordinal)
                ? "embedding" : "language";
            yield break;
        }
        if (family != "audio")
        {
            yield return family;
            yield break;
        }
        var capabilities = Property(item, "capabilities");
        var speech = Property(capabilities, "text_to_speech").ValueKind == JsonValueKind.True;
        var transcription = Property(capabilities, "speech_to_text").ValueKind == JsonValueKind.True;
        if (speech) yield return "speech";
        if (transcription) yield return "transcription";
        if (speech || transcription) yield break;
        if (name.Contains("whisper") || name.Contains("transcrib") || name.Contains("stt") || name.Contains("wizper"))
            yield return "transcription";
        else if (name.Contains("tts") || name.Contains("speech") || name.Contains("elevenlabs") || name.Contains("music"))
            yield return "speech";
    }
}
