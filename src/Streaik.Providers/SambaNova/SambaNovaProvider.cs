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

public static class SambaNovaProviderRegistration
{
    public static IServiceCollection AddSambaNova(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SambaNovaProvider.Id, "https://api.sambanova.ai/v1/");
        ProviderServiceCollectionExtensions.AddClient(services, SambaNovaProvider.AgentsClient, "https://chat.sambanova.ai/api/agent/");
        return services.AddProvider<SambaNovaProvider>(SambaNovaProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class SambaNovaProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IResponsesProvider, IMessagesProvider, INativeChatOptionsProvider,
      ITranscriptionProvider, INativeAudioTranscriptionProvider, IStreamingTranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "sambanova";
    internal const string AgentsClient = Id + "-agents";
    private readonly BearerTextEndpoints _text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01");
    private readonly CompatibleTranscriptionEndpoints _transcription = new(clients, credentials, Id, "audio/transcriptions",
        includeResponseMetadata: true, batchResponseFormat: "json", translationPath: "audio/translations");

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => IsAgentModel(request.Model) ? RunAgentAsync(request, headers, ct) : _text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => IsAgentModel(request.Model) ? StreamAgentAsync(request, headers, ct) : _text.StreamResponseAsync(request, headers, ct);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamMessageAsync(request, headers, ct);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        foreach (var (id, name) in AgentNames)
            yield return new() { Id = "agent/" + id, Name = name, Type = "language", OwnedBy = "SambaNova", Tags = ["agent"] };

        using var client = CreateClient();
        var result = await NativeHttp.GetAsync<JsonElement>(client, "models", ChatAuth(), ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Array(result.ValueKind == JsonValueKind.Array ? result : Property(result, "data")))
        {
            if (String(item, "id") is not { Length: > 0 } id || IsAgentModel(id) || !seen.Add(id)) continue;
            var transcription = IsTranscriptionModel(id);
            var model = new Model { Id = id, Name = String(item, "display_name") ?? String(item, "name") ?? id,
                OwnedBy = String(item, "owned_by") ?? Id, Description = String(item, "description"),
                Type = transcription ? "transcription" : String(item, "type") ?? "language",
                Created = ProviderModelJson.ReadCreated(item), ContextWindow = Number(item, "context_length"),
                MaxTokens = Number(item, "max_completion_tokens"), Pricing = ProviderPrices.ReadPair(Property(item, "pricing"), "prompt", "completion") };
            yield return model;
            if (transcription && !id.EndsWith("/translate", StringComparison.OrdinalIgnoreCase) && seen.Add(id + "/translate"))
                yield return new() { Id = id + "/translate", Name = model.Name + " Translate to English", Type = "transcription", Tags = ["translate"],
                    OwnedBy = model.OwnedBy, ContextWindow = model.ContextWindow, MaxTokens = model.MaxTokens, Pricing = model.Pricing };
        }

        static int? Number(JsonElement item, string name) => Property(item, name) is { ValueKind: JsonValueKind.Number } value
            && value.TryGetInt32(out var number) ? number : null;
    }

    public bool IsSpeechModel(string model) => false;

    public bool IsTranscriptionModel(string model) => model.Contains("whisper", StringComparison.OrdinalIgnoreCase);

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcription.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcription.NativeAsync(model, request, headers, ct);

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcription.StreamAsync(request, headers, ct);
}
