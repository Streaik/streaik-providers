using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class InfercomProviderRegistration
{
    public static IServiceCollection AddInfercom(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, InfercomProvider.Id, "https://api.infercom.ai/v1/");
        return services.AddProvider<InfercomProvider>(InfercomProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class InfercomProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IResponsesProvider, IMessagesProvider,
      ITranscriptionProvider, INativeAudioTranscriptionProvider, IStreamingTranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "infercom";
    private readonly BearerTextEndpoints _text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01");
    private readonly CompatibleTranscriptionEndpoints _transcription = new(clients, credentials, Id, "audio/transcriptions",
        includeResponseMetadata: true, batchResponseFormat: null, translationPath: "audio/translations",
        sanitizeResponseMetadata: true, translationSupportsStreaming: true);

    internal static bool UsesResponsesForChat(string model)
        => model.Contains("MiniMax-M2.5", StringComparison.OrdinalIgnoreCase) || model.Contains("gpt-oss-120b", StringComparison.OrdinalIgnoreCase);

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
        using var client = CreateClient();
        // Infercom's verbose catalog is public; inference uses request-scoped credentials.
        var result = await NativeHttp.GetAsync<JsonElement>(client, "models?verbose=true", _ => { }, ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Array(Property(result, "data")))
        {
            if (String(item, "id") is not { } id || string.IsNullOrWhiteSpace(id) || !seen.Add(id)) continue;
            var region = String(Property(item, "sn_metadata"), "region");
            var name = String(item, "name") ?? id;
            var type = String(item, "type");
            var model = new Model { Id = id, Name = string.IsNullOrWhiteSpace(region) ? name : $"{name} ({region})",
                OwnedBy = String(item, "owned_by") ?? "Infercom", Description = String(item, "description"),
                Type = type is null or "model" ? IsTranscriptionModel(id) ? "transcription" : "language" : type,
                ContextWindow = Integer(item, "context_length"), MaxTokens = Integer(item, "max_completion_tokens"),
                Created = ProviderModelJson.ReadCreated(item), Pricing = ProviderPrices.ReadPair(Property(item, "pricing"), "prompt", "completion") };
            yield return model;
            if (id.Equals("Whisper-Large-v3", StringComparison.OrdinalIgnoreCase) && seen.Add(id + "/translate"))
                yield return new() { Id = id + "/translate", Name = model.Name + " Translate to English", Type = "transcription",
                    Tags = ["translate"], OwnedBy = model.OwnedBy, Pricing = model.Pricing };
        }
    }

    private static int? Integer(JsonElement item, string name)
        => Property(item, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : null;

    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => model.Contains("whisper", StringComparison.OrdinalIgnoreCase);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcription.NativeAsync(model, request, headers, ct);

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcription.StreamAsync(request, headers, ct);
}
