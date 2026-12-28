using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Telnyx;

public static class TelnyxRegistration
{
    public static IServiceCollection AddTelnyx(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, TelnyxProvider.Id, "https://api.telnyx.com/v2/");
        return services.AddProvider<TelnyxProvider>(TelnyxProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class TelnyxProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, "ai/"), IResponsesProvider, IMessagesProvider,
      INativeChatOptionsProvider, IStreamingSpeechProvider, IChatAudioRoutingProvider, ITranscriptionProvider,
      INativeAudioTranscriptionProvider, IDecisionsProvider
{
    internal const string Id = "telnyx";
    private const string Speech = "text-to-speech";
    private static readonly string[] TranscriptionModels = ["distil-whisper/distil-large-v2", "openai/whisper-large-v3-turbo"];
    private static readonly string[] DecisionModels = ["decision-flash", "decision-pro"];
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "input", "text", "output_type", "response_format", "stream_format", "stream", "speed", "instructions"
    };

    private readonly BearerTextEndpoints text = new(clients, credentials, Id, prefix: "ai/", responsesPath: "openai/responses",
        messagesPath: "anthropic/v1/messages", defaultAnthropicVersion: "2023-06-01", providerOptionsEnvelope: true, legacyMetadata: true);
    private readonly CompatibleTranscriptionEndpoints transcription = new(clients, credentials, Id, path: "ai/audio/transcriptions",
        includeResponseMetadata: true, batchResponseFormat: null, acceptPlainText: true, acceptSubtitles: true,
        sanitizeResponseMetadata: true, legacyMetadata: true, preserveJsonMultipart: true, prepareFields: PrepareTranscription);

    public bool UsesScopedChatOptions => true;
    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);
    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
    protected override Task<(JsonElement Body, Dictionary<string, string?> Headers)> SendEmbeddingAsync(HttpClient client,
        Dictionary<string, JsonElement> payload, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => NativeHttp.PostJsonAsync(client, "ai/openai/embeddings", payload, Bearer(ApiKey()), headers, Json, ct);
    protected override JsonElement EmbeddingMetadataBody(JsonElement body) => NativeMediaOptions.SafeResult(body, ApiKey());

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
        var key = ConfiguredApiKey();
        if (string.IsNullOrWhiteSpace(key)) yield break;
        using var client = CreateClient();
        var seen = new HashSet<(string, string)>();
        foreach (var (path, type) in new[] { ("ai/models", "language"), ("ai/openai/embeddings/models", "embedding") })
        {
            var raw = await NativeHttp.GetAsync<JsonElement>(client, path, Bearer(key), ct);
            foreach (var row in Array(Property(raw, "data")))
            {
                if (String(row, "id") is not { Length: > 0 } upstreamId || Property(row, "active").ValueKind == JsonValueKind.False) continue;
                var id = upstreamId.StartsWith("telnyx/", StringComparison.OrdinalIgnoreCase) ? upstreamId[7..] : upstreamId;
                var modelType = DecisionModels.Contains(id, StringComparer.OrdinalIgnoreCase) ? "decision"
                    : IsTranscriptionModel(id) ? "transcription" : IsSpeechModel(id) ? "speech" : type;
                if (id.Length == 0 || !seen.Add((id, modelType))) continue;
                yield return new() { Id = id, Name = String(row, "name") ?? upstreamId, Type = modelType,
                    OwnedBy = String(row, "owned_by") ?? "Telnyx", Created = ProviderModelJson.ReadCreated(row),
                    ContextWindow = ReadContextWindow(row), MaxTokens = ReadMaxTokens(row), Description = String(row, "description") };
            }
        }

        foreach (var (id, type) in TranscriptionModels.Select(model => (model, "transcription"))
            .Concat(DecisionModels.Select(model => (model, "decision"))).Append((Speech, "speech")))
            if (seen.Add((id, type))) yield return new() { Id = id, Name = id, Type = type, OwnedBy = "Telnyx" };

        var voices = await NativeHttp.GetAsync<JsonElement>(client, "text-to-speech/voices", Bearer(key), ct);
        foreach (var voice in Array(Property(voices, "voices")))
        {
            if (String(voice, "voice_id")?.Trim() is not { Length: > 0 } voiceId || !seen.Add(($"{Speech}/{voiceId}", "speech"))) continue;
            var vendor = String(voice, "provider") ?? "Telnyx";
            var details = new[] { vendor, String(voice, "language"), String(voice, "gender"), String(voice, "description") };
            yield return new() { Id = $"{Speech}/{voiceId}", Name = String(voice, "name") ?? voiceId, Type = "speech", OwnedBy = vendor,
                Description = string.Join("; ", details.Where(value => !string.IsNullOrWhiteSpace(value))), Tags = ["voice"] };
        }
    }

    public bool IsSpeechModel(string model) => model.Equals(Speech, StringComparison.OrdinalIgnoreCase)
        || model.StartsWith(Speech + "/", StringComparison.OrdinalIgnoreCase);
    public bool IsTranscriptionModel(string model) => TranscriptionModels.Contains(model, StringComparer.OrdinalIgnoreCase);

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcription.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcription.NativeAsync(model, request, headers, ct, emulateStreaming: true, bracketArrays: true);

    private static void PrepareTranscription(Dictionary<string, JsonElement> fields)
    {
        if (fields.Remove("timestamp_granularities", out var granularity) && granularity.ValueKind == JsonValueKind.String)
            fields.TryAdd("timestamp_granularities[]", granularity);
        else if (granularity.ValueKind != JsonValueKind.Undefined) fields.TryAdd("timestamp_granularities", granularity);
        if (new[] { "timestamp_granularities", "timestamp_granularities[]" }.Any(name => fields.GetValueOrDefault(name) switch
            { { ValueKind: JsonValueKind.Array } array => array.GetArrayLength() > 0, { ValueKind: JsonValueKind.String } text => !string.IsNullOrWhiteSpace(text.GetString()), _ => false }))
            NativeMediaOptions.Set(fields, "response_format", "verbose_json");
    }

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model) || string.IsNullOrWhiteSpace(request.Input))
            throw new ProviderRequestException("Telnyx requires text and a text-to-speech model.");
        var key = ApiKey();
        var payload = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechControls, legacyMetadata: true);
        var voice = request.Model.StartsWith(Speech + "/", StringComparison.OrdinalIgnoreCase) ? request.Model[(Speech.Length + 1)..].Trim()
            : request.Voice?.Trim() ?? NativeMediaOptions.StringOption(payload, "voice")?.Trim();
        if (string.IsNullOrWhiteSpace(voice)) throw new ProviderRequestException("Telnyx requires a voice in the request or model ID.");
        NativeMediaOptions.Set(payload, "text", request.Input);
        NativeMediaOptions.Set(payload, "voice", voice);
        NativeMediaOptions.Set(payload, "output_type", "binary_output");
        if (request.Speed is { } speed)
        {
            var existing = payload.GetValueOrDefault("voice_settings");
            if (existing.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Object))
                throw new ProviderRequestException("Telnyx voice_settings must be an object.");
            var settings = existing.ValueKind == JsonValueKind.Object
                ? existing.EnumerateObject().Where(field => !field.Name.Equals("speed", StringComparison.OrdinalIgnoreCase))
                    .ToDictionary(field => field.Name, field => field.Value) : new Dictionary<string, JsonElement>();
            NativeMediaOptions.Set(settings, "speed", speed);
            NativeMediaOptions.Set(payload, "voice_settings", settings);
        }

        using var client = CreateClient();
        using var message = NativeHttp.Post("text-to-speech/speech", payload, Bearer(key), headers, Json, "audio/*");
        using var upstream = await NativeHttp.SendAsync(client, message, ct);
        if (upstream.Content.Headers.ContentType?.MediaType is { } mime && mime != "application/octet-stream"
            && !mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) || upstream.Content.Headers.ContentLength == 0)
            throw new IOException("Telnyx did not return audio.");
        var responseHeaders = NativeHttp.SafeResponseMetadataHeaders(upstream)
            .Where(item => !item.Value.Contains(key, StringComparison.Ordinal)).ToDictionary();
        var result = new SpeechProviderResponse(upstream.Content, NativeMediaOptions.Metadata(Id, new { voice, headers = responseHeaders }))
            { ResponseHeaders = responseHeaders, RequestBody = NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(payload, Json), key) };
        upstream.Content = null;
        return result;
    }

    public async Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        return await KeyedDecisions.SendAsync(client, Id, ApiKey(), request, headers, ct, telnyx: true);
    }

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        return await KeyedDecisions.SendSystemOneAsync(client, Id, ApiKey(), request, headers, ct, telnyx: true);
    }
}
