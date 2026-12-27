using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.ChatCompletions.Models;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class GroqProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IResponsesProvider,
      ISpeechProvider, ITranscriptionProvider, IStreamingTranscriptionProvider, INativeAudioTranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "groq";
    private readonly CompatibleTranscriptionEndpoints transcription = new(clients, credentials, Id, "audio/transcriptions",
        includeResponseMetadata: true, batchResponseFormat: "json", translationPath: "audio/translations");

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var part in base.StreamChatAsync(request, headers, ct))
        {
            // Groq can report streaming usage in x_groq instead of the standard field.
            if (part.Usage is null && part.AdditionalProperties?.TryGetValue("x_groq", out var groq) == true
                && Property(groq, "usage") is { ValueKind: JsonValueKind.Object } usage)
                part.Usage = usage.Deserialize<ChatCompletionUsage>(Json);
            yield return part;
        }
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.PostAsync<ResponseRequest, ResponseResult>(client, "responses", request, Bearer(ApiKey()), headers, ResponseJson.Default, ct);
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        await foreach (var part in NativeHttp.StreamAsync<ResponseRequest, ResponseStreamPart>(client, "responses", request, Bearer(ApiKey()), headers,
            ResponseJson.Default, part => part.Type is "response.completed" or "response.failed" or "response.incomplete" or "error", ct))
            yield return part;
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        var key = ApiKey();
        using var upstream = await SendAsync(client, HttpMethod.Post, "audio/speech", JsonContent.Create(request, options: Json), "Bearer", key, headers, ct);
        var responseHeaders = NativeHttp.SafeResponseMetadataHeaders(upstream);
        var metadata = NativeMediaOptions.Metadata(Id, new { headers = responseHeaders });
        var content = upstream.Content;
        upstream.Content = null;
        return new SpeechProviderResponse(content, metadata)
            { RequestBody = NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(request, Json), key), ResponseHeaders = responseHeaders };
    }

    public bool IsSpeechModel(string model)
        => model.Contains("tts", StringComparison.OrdinalIgnoreCase) || model.Contains("playai", StringComparison.OrdinalIgnoreCase);

    public bool IsTranscriptionModel(string model) => model.Contains("whisper", StringComparison.OrdinalIgnoreCase);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (!seen.Add(model.Id)) continue;
            var transcriptionModel = IsTranscriptionModel(model.Id);
            var speechModel = IsSpeechModel(model.Id);
            if (model.Type is null or "model")
                model.Type = transcriptionModel ? "transcription"
                    : speechModel ? "speech"
                    : model.Id.Contains("embed", StringComparison.OrdinalIgnoreCase) ? "embedding" : "language";
            yield return model;
            if (!transcriptionModel || !model.Id.Equals("whisper-large-v3", StringComparison.OrdinalIgnoreCase) || !seen.Add(model.Id + "/translate")) continue;
            yield return new()
            {
                Id = model.Id + "/translate",
                Name = model.Name + " Translate to English",
                Type = "transcription",
                Tags = ["translate"],
                OwnedBy = model.OwnedBy,
                Pricing = model.Pricing
            };
        }
    }

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        ValidateTranscriptionModel(model);
        return transcription.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);
    }

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        ValidateTranscriptionModel(model);
        return transcription.NativeAsync(model, request, headers, ct, emulateStreaming: true, bracketArrays: true);
    }

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        ValidateTranscriptionModel(request.Model);
        return transcription.StreamAsync(request, headers, ct, emulateStreaming: true);
    }

    private static void ValidateTranscriptionModel(string model)
    {
        var translation = model.EndsWith("/translate", StringComparison.OrdinalIgnoreCase);
        var baseModel = translation ? model[..^"/translate".Length] : model;
        if (!baseModel.Contains("whisper", StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("Groq transcription requires a Whisper model.", 422);
        if (translation && !baseModel.Equals("whisper-large-v3", StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("Groq translation is supported only by whisper-large-v3.", 422);
    }
}
