using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Thaura;

public static class ThauraRegistration
{
    public static IServiceCollection AddThaura(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ThauraProvider.Id, "https://backend.thaura.ai/v1/");
        return services.AddProvider<ThauraProvider>(ThauraProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class ThauraProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IMessagesProvider,
      ITranscriptionProvider, INativeAudioTranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "thaura";
    private const string TranscriptionModel = "thaura-transcribe";
    private static readonly HashSet<string> SearchOptions = new(StringComparer.Ordinal) { "web_search_options" };
    private readonly BearerTextEndpoints _messages = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        messagesApiKeyOnly: true, providerOptionsEnvelope: true, legacyMetadata: true);
    private readonly CompatibleTranscriptionEndpoints _transcription = new(clients, credentials, Id,
        path: "audio/transcriptions", includeResponseMetadata: true, acceptPlainText: true);

    public bool UsesScopedChatOptions => true;

    protected override object BuildCompatiblePayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true,
            scopedOverrides: request.WebSearchOptions is null ? SearchOptions : null);

    protected override string? ReadModelType(JsonElement model) => String(model, "id") switch
    {
        Id => "language",
        TranscriptionModel => "transcription",
        _ => base.ReadModelType(model)
    };

    protected override int? ReadContextWindow(JsonElement model) => base.ReadContextWindow(model)
        ?? (String(model, "id") == Id ? 250_000 : null);

    protected override int? ReadMaxTokens(JsonElement model) => base.ReadMaxTokens(model)
        ?? (String(model, "id") == Id ? 32_000 : null);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _messages.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _messages.StreamMessageAsync(request, headers, ct);

    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => model == TranscriptionModel;

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request["stream"] == "true") throw new ProviderRequestException("Thaura transcription is not streamed; omit stream.", 422);
        return _transcription.NativeAsync(model, request, headers, ct);
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await _transcription.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);
        if (result.DurationInSeconds is null && result.Response?.Body is JsonElement raw
            && Property(raw, "usage") is { ValueKind: JsonValueKind.Object } usage && String(usage, "type") == "duration"
            && Property(usage, "seconds") is { ValueKind: JsonValueKind.Number } seconds)
            result.DurationInSeconds = seconds.GetDouble();
        return result;
    }
}
