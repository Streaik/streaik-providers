using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class TogetherProvider : ITranscriptionProvider, INativeAudioTranscriptionProvider,
    IChatAudioRoutingProvider, IRealtimeTokenProvider
{
    private const string Whisper = "openai/whisper-large-v3";
    private const string Parakeet = "nvidia/parakeet-tdt-0.6b-v3";
    private const string CallsUrl = "https://api.together.ai/v1/realtime/calls";

    private readonly CompatibleTranscriptionEndpoints transcription = new(clients, credentials, Id, "audio/transcriptions");

    // Together documents WebRTC and its streaming API as transports for the same transcription session.
    internal static bool IsServerlessTranscriptionModel(string model) => IsBatchModel(model)
        || model is "nvidia/nemotron-3-asr-streaming-0.6b" or "nvidia/nemotron-3.5-asr-streaming-0.6b";

    internal static bool IsBatchModel(string model) => model is Whisper or Parakeet;

    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => IsServerlessTranscriptionModel(model);

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        RequireBatchModel(model);
        return transcription.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);
    }

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        RequireBatchModel(model);
        if (string.Equals(request["stream"], "true", StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("Together file transcription does not support streaming. Use a realtime session for live audio.");
        return transcription.NativeAsync(model, request, headers, ct);
    }

    private static void RequireBatchModel(string model)
    {
        if (!IsBatchModel(model)) throw new ProviderRequestException("This Together model does not support file transcription.", 422);
    }

    public async Task<RealtimeTokenResponse> CreateRealtimeTokenAsync(string model, RealtimeTokenRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsServerlessTranscriptionModel(model))
            throw new ProviderRequestException("This Together model does not support realtime transcription.", 422);
        var key = RequiredKey(credentials, Id);
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Post, "realtime/client_secrets",
            JsonContent.Create(new { session = new { model } }), "Bearer", key, headers, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        if (String(body, "value") is not { Length: > 0 and <= 8192 } token || token.Any(char.IsWhiteSpace) || token == key
            || Property(body, "expires_at") is not { ValueKind: JsonValueKind.Number } expiry
            || !expiry.TryGetInt64(out var expiresAt) || expiresAt <= 0)
            throw new JsonException("Together returned an invalid realtime client secret.");
        return new() { Token = token, ExpiresAt = expiresAt, Url = CallsUrl };
    }
}
