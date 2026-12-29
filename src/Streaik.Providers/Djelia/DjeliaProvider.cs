using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class DjeliaRegistration
{
    public static IServiceCollection AddDjelia(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, DjeliaProvider.Id, "https://api.djelia.cloud/openai/v1/");
        return services.AddProvider<DjeliaProvider>(DjeliaProvider.Id);
    }
}

internal sealed class DjeliaProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id, errorCode: ErrorCode), INativeChatOptionsProvider, IChatAudioRoutingProvider,
      ITranscriptionProvider, IRawAudioTranscriptionProvider, IStreamingTranscriptionProvider, IStreamingSpeechProvider
{
    internal const string Id = "djelia";
    private const string Asr = "sunjata-1", Tts = "jifili-1", Translation = "banjugu-1", AudioTranslation = "/translate";
    private static readonly HashSet<string> StreamFormats = new(StringComparer.Ordinal) { "json", "text" };
    private readonly CompatibleTranscriptionEndpoints transcription = new(clients, credentials, Id, "audio/transcriptions",
        includeResponseMetadata: true, batchResponseFormat: null, translationPath: "audio/translations",
        sanitizeResponseMetadata: true, acceptPlainText: true, acceptSubtitles: true,
        bracketBatchArrays: false, errorCode: ErrorCode, streamingFormats: StreamFormats, requireStreamSentinel: true);

    public bool UsesScopedChatOptions => true;
    public bool IsSpeechModel(string model) => model is Tts or "tts-1" or "tts-1-hd" or "gpt-4o-mini-tts";
    public bool IsTranscriptionModel(string model) => (IsAudioTranslation(model) ? model[..^AudioTranslation.Length] : model)
        is Asr or "whisper-1" or "gpt-4o-transcribe" or "gpt-4o-mini-transcribe";

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            switch (model.Id)
            {
                case Asr: model.Type = "transcription"; break;
                case Tts: model.Type = "speech"; break;
                case Translation: model.Type = "language"; model.Tags = ["translate"]; break;
                default: continue; // Only the current public models have a documented modality.
            }
            yield return model;
        }
    }

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcription.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (bool.TryParse(request["stream"], out var stream) && stream && IsAudioTranslation(model)) throw BatchTranslation();
        return transcription.NativeAsync(model, request, headers, ct);
    }

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (IsAudioTranslation(request.Model)) throw BatchTranslation();
        return transcription.StreamAsync(request, headers, ct);
    }

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SendSpeechAsync(request, request.StreamFormat, headers, ct);

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        // An explicitly native SSE request is relayed as-is. Adapted streams consume the binary HTTP body.
        => SendSpeechAsync(request, request.StreamFormat ?? "audio", headers, ct);

    private async Task<HttpResponseMessage> SendSpeechAsync(AudioSpeechRequest request, string? streamFormat,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true);
        AddExtension(payload, request.AdditionalProperties, ["temperature", "top_p", "repetition_penalty"]);
        if (streamFormat is not null) NativeMediaOptions.Set(payload, "stream_format", streamFormat);
        if (request.ResponseFormat is { } output)
        {
            // SDK callers can supply a media type instead of the native format name.
            var format = output switch
            {
                "audio/mpeg" => "mp3", "audio/wav" => "wav", "audio/pcm" or "pcm16" => "pcm",
                "audio/ogg" => "opus", "audio/mp4" => "fmp4", _ => output
            };
            NativeMediaOptions.Set(payload, "response_format", format);
        }
        using var client = CreateClient();
        using var content = JsonContent.Create(payload, options: Json);
        using var upstream = await SendAsync(client, HttpMethod.Post, "audio/speech", content, "Bearer", ApiKey(), headers, ct, ErrorCode);
        if (streamFormat == "sse" && upstream.Content.Headers.ContentType?.MediaType != "text/event-stream")
            throw new IOException("Expected a Djelia speech event stream.");
        return SpeechProviderResponse.TakeAudio(upstream, payload);
    }

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        using var client = CreateClient();
        var result = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, "chat/completions", ChatPayload(request, false),
            NativeHttp.Bearer(key), headers, Json, ct, errorCode: ErrorCode);
        return ChatFrame(result, request.Model, key).Deserialize<ChatCompletion>(Json) ?? throw new JsonException("Missing Djelia translation.");
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var key = ApiKey();
        using var client = CreateClient();
        await foreach (var part in NativeHttp.StreamAsync<Dictionary<string, JsonElement>, JsonElement>(client, "chat/completions", ChatPayload(request, true),
            NativeHttp.Bearer(key), headers, Json, part => Property(part, "error").ValueKind != JsonValueKind.Undefined, ct, errorCode: ErrorCode))
            yield return ChatFrame(part, request.Model, key).Deserialize<ChatCompletionUpdate>(Json) ?? throw new JsonException("Missing Djelia translation event.");
    }

    private static Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
    {
        var payload = NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true);
        AddExtension(payload, request.AdditionalProperties, ["source_language", "target_language"]);
        return payload;
    }

    private static void AddExtension(Dictionary<string, JsonElement> payload, Dictionary<string, JsonElement>? extensions, string[] fields)
    {
        // Native clients send a top-level djelia object; SDK clients can scope those same fields as provider options.
        var native = extensions?.GetValueOrDefault(Id) ?? default;
        if (native.ValueKind == JsonValueKind.Undefined && extensions is not null)
            native = Property(extensions.GetValueOrDefault("providerOptions"), Id);
        if (Property(native, Id) is { ValueKind: JsonValueKind.Object } nested) native = nested;
        // The Gateway's SDK speech bridge unwraps the provider-options envelope.
        if (native.ValueKind == JsonValueKind.Undefined && extensions is not null)
        {
            var flat = fields.Where(extensions.ContainsKey).ToDictionary(field => field, field => extensions[field]);
            if (flat.Count != 0) native = JsonSerializer.SerializeToElement(flat, Json);
        }
        foreach (var field in fields) payload.Remove(field);
        if (native.ValueKind != JsonValueKind.Undefined) payload[Id] = native;
    }

    private static JsonElement ChatFrame(JsonElement body, string model, string key)
    {
        var safe = NativeMediaOptions.SafeResult(body, key);
        if ((String(safe, "model") ?? model) != Translation || Property(safe, "usage").ValueKind != JsonValueKind.Object) return safe;

        // Djelia labels these counts as *_tokens on the wire, but banjugu-1 meters characters.
        var fields = safe.EnumerateObject().ToDictionary(field => field.Name, field => field.Value);
        var reported = fields["usage"];
        fields.Remove("usage");
        var metadata = Property(safe, "metadata") is { ValueKind: JsonValueKind.Object } existing
            ? existing.EnumerateObject().ToDictionary(field => field.Name, field => field.Value) : new Dictionary<string, JsonElement>();
        var counts = new Dictionary<string, JsonElement> { ["unit_type"] = JsonSerializer.SerializeToElement("characters") };
        foreach (var (wire, unit) in new[] { ("prompt_tokens", "input_characters"), ("completion_tokens", "output_characters"), ("total_tokens", "total_characters") })
            if (Property(reported, wire) is { ValueKind: JsonValueKind.Number } count) counts[unit] = count;
        metadata[Id] = JsonSerializer.SerializeToElement(new { usage = counts, raw_usage = reported }, Json);
        fields["metadata"] = JsonSerializer.SerializeToElement(metadata, Json);
        return JsonSerializer.SerializeToElement(fields, Json);
    }

    private static string? ErrorCode(JsonElement body) => String(Property(body, "error"), "code");
    private static bool IsAudioTranslation(string model) => model.EndsWith(AudioTranslation, StringComparison.OrdinalIgnoreCase);
    private static ProviderRequestException BatchTranslation() => new("Djelia audio translation does not support streaming.", 422);
}
