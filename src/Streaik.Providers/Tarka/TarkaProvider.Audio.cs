using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class TarkaProvider
{
    private readonly CompatibleTranscriptionEndpoints transcription = new(clients, credentials, Id, "audio/transcriptions",
        includeResponseMetadata: true, batchResponseFormat: null, sanitizeResponseMetadata: true, acceptPlainText: true, acceptSubtitles: true);
    private readonly CompatibleTranscriptionEndpoints translation = new(clients, credentials, Id, translationPath: "audio/translations",
        includeResponseMetadata: true, batchResponseFormat: null, sanitizeResponseMetadata: true, acceptPlainText: true, acceptSubtitles: true,
        prepareFields: fields => fields.Remove("language"));

    public bool IsTranscriptionModel(string model) => model == Translation || Kind(model) == "transcription";
    public bool IsSpeechModel(string model) => Kind(SpeechAlias(model).Alias) == "speech";

    private static (string Alias, string? Voice) SpeechAlias(string model)
        => model.Split('/', 2) is [var alias, var voice] && Voices(alias).Contains(voice) ? (alias, voice) : (model, null);

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeechAsync(request, false, headers, ct);

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeechAsync(request, true, headers, ct);

    private async Task<HttpResponseMessage> SpeechAsync(AudioSpeechRequest request, bool stream, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (alias, voice) = SpeechAlias(request.Model);
        var body = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true, scopedOverrides: SpeechOverrides);
        NativeMediaOptions.Set(body, "model", alias);
        if (voice is not null) NativeMediaOptions.Set(body, "voice", voice);
        if (!body.ContainsKey("voice") && Voices(alias).Contains("default")) NativeMediaOptions.Set(body, "voice", "default");
        if (!body.ContainsKey("voice")) throw new ProviderRequestException("Tarka requires a model-specific voice.", 422);
        // The Gateway frames binary chunks for SDK and OpenAI SSE consumers.
        if (stream) NativeMediaOptions.Set(body, "stream_format", "audio");
        await RequireAliasAsync(alias, "speech", ct);
        using var client = CreateClient();
        using var content = JsonContent.Create(body, options: Json);
        return await SendAsync(client, HttpMethod.Post, "audio/speech", content, "Bearer", ApiKey(), headers, ct);
    }

    private static readonly HashSet<string> SpeechOverrides = new(StringComparer.Ordinal) { "voice", "speed", "response_format", "instructions" };

    private async Task<CompatibleTranscriptionEndpoints> AudioEndpointAsync(string model, CancellationToken ct)
    {
        await RequireAliasAsync(model == Translation ? Whisper : model, "transcription", ct);
        return model == Translation ? translation : transcription;
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var endpoint = await AudioEndpointAsync(model, ct);
        return await endpoint.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.Equals(request["stream"], "true", StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("Tarka file transcription does not stream.", 422);
        var endpoint = await AudioEndpointAsync(model, ct);
        return await endpoint.NativeAsync(model, request, headers, ct, bracketArrays: true);
    }
}
