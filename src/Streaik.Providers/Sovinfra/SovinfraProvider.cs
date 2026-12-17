using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.Sovinfra;

public static class SovinfraRegistration
{
    public static IServiceCollection AddSovinfra(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SovinfraProvider.Id, "https://api.sovinfra.ai/v1/");
        return services.AddProvider<SovinfraProvider>(SovinfraProvider.Id);
    }
}

internal sealed class SovinfraProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), ISpeechProvider, IStreamingSpeechEventsProvider,
      ITranscriptionProvider, IStreamingTranscriptionProvider, INativeAudioTranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "sovinfra";
    private readonly CompatibleTranscriptionEndpoints transcriptions = new(clients, credentials, Id, "audio/transcriptions",
        includeResponseMetadata: true, sanitizeResponseMetadata: true);

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);

    protected override JsonElement EmbeddingMetadataBody(JsonElement body) => SafeResult(body, ApiKey());

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (model.Type is null or "model")
                model.Type = IsTranscriptionModel(model.Id) ? "transcription" : IsSpeechModel(model.Id) ? "speech"
                    : model.Id.Contains("embed", StringComparison.OrdinalIgnoreCase) ? "embedding" : "language";
            yield return model;
        }
    }

    public bool IsSpeechModel(string model) => model.Split('/')[^1].StartsWith("tts", StringComparison.OrdinalIgnoreCase)
        || model.Contains("-tts", StringComparison.OrdinalIgnoreCase);

    public bool IsTranscriptionModel(string model) => model.Contains("whisper", StringComparison.OrdinalIgnoreCase)
        || model.Contains("transcribe", StringComparison.OrdinalIgnoreCase);

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcriptions.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcriptions.NativeAsync(model, request, headers, ct, bracketArrays: true);

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => transcriptions.StreamAsync(request, headers, ct);

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SendSpeechAsync(request, ApiKey(), headers, false, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeechEventsAsync(request, false, headers, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 } || request.Text.Any(part => part is null || part.Type != "text" || part.Text is null))
            throw new ProviderRequestException("Speech streaming requires text parts.");
        var voice = request.Voice ?? request.Text.Select(part => part.Voice).FirstOrDefault(value => value is not null);
        if (request.Text.Any(part => part.Voice is not null && part.Voice != voice))
            throw new ProviderRequestException("Speech streaming supports one voice per request.", 422);
        var options = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (request.ProviderOptions?.TryGetValue(Id, out var selected) == true) options[Id] = selected;
        foreach (var part in request.Text)
        {
            if (part.ProviderOptions?.TryGetValue(Id, out var native) != true) continue;
            if (options.TryGetValue(Id, out var current) && !JsonElement.DeepEquals(current, native))
                throw new ProviderRequestException("Speech streaming supports one provider configuration per request.", 422);
            options[Id] = native;
        }
        if (request.Language is not null) Set(options, "language", request.Language);
        return SpeechEventsAsync(new AudioSpeechRequest { Model = request.Model, Input = string.Concat(request.Text.Select(part => part.Text)),
            Voice = voice, ResponseFormat = request.OutputFormat?.Type, Speed = request.Speed, Instructions = request.Instructions,
            AdditionalProperties = options }, request.IncludeRawChunks == true, headers, ct);
    }

    private Task<HttpResponseMessage> SendSpeechAsync(AudioSpeechRequest request, string key,
        IReadOnlyDictionary<string, string> headers, bool stream, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Speech requires text input.");
        var format = SpeechWire.Format(request.ResponseFormat);
        var body = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        Set(body, "response_format", format);
        Set(body, "stream_format", stream ? "sse" : "audio");
        return SpeechWire.SendAsync(CreateClient(), Id, body, Bearer(key), headers, format, stream, ct);
    }

    private async IAsyncEnumerable<StreamingSpeechPart> SpeechEventsAsync(AudioSpeechRequest request, bool includeRaw,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var key = ApiKey();
        using var response = await SendSpeechAsync(request, key, headers, true, ct);
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream") throw new IOException("Expected Sovinfra speech events.");
        var metadata = (response as SpeechProviderResponse)?.ProviderMetadata?.GetValueOrDefault(Id) ?? default;
        yield return new SpeechStreamStartPart();
        yield return new SpeechResponseMetadataPart { Timestamp = DateTime.UtcNow, ModelId = request.Model,
            Headers = Property(metadata, "headers").Deserialize<Dictionary<string, string>>(Json) };
        var format = SpeechWire.Format(request.ResponseFormat);
        await foreach (var frame in NativeHttp.ReadSseAsync<JsonElement>(response, Json, item => String(item, "type") is "speech.audio.done" or "error", ct))
        {
            var safe = SafeResult(frame, key);
            if (includeRaw) yield return new SpeechRawPart { RawValue = safe };
            switch (String(safe, "type"))
            {
                case "speech.audio.delta":
                    yield return new SpeechAudioPart { Audio = String(safe, "audio") ?? throw new JsonException("Missing speech audio delta."),
                        AudioFormat = new() { Type = format }, ProviderMetadata = Metadata(Id, safe) };
                    break;
                case "speech.audio.done":
                    var usage = Property(safe, "usage");
                    yield return new SpeechFinishPart { ProviderMetadata = Metadata(Id, safe), Usage = usage.ValueKind == JsonValueKind.Object
                        ? new() { InputTokens = Count("input_tokens"), OutputTokens = Count("output_tokens"), Raw = new() { ["usage"] = usage } } : null };
                    yield break;
                    long? Count(string name) => Property(usage, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var count) ? count : null;
                case "error": throw new IOException("Sovinfra speech stream failed.");
            }
        }
        throw new IOException("Sovinfra speech stream ended without completion.");
    }
}
