using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class MorphProvider : ITranscriptionProvider, IStreamingTranscriptionProvider, INativeAudioTranscriptionProvider, IChatAudioRoutingProvider, IOpenAIRealtimeProvider
{
    private const string Transcribe = "morph-transcribe";
    private const string TranscribeLive = "morph-transcribe-live";
    private const string TranslateSuffix = "/translate";

    private readonly CompatibleTranscriptionEndpoints transcription = new(clients, credentials, Id,
        path: "audio/transcriptions", includeResponseMetadata: true, translationPath: "audio/translations", translationSupportsStreaming: true);

    public bool IsSpeechModel(string model) => false;

    public async Task<JsonElement> CreateClientSecretAsync(JsonObject request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var session = request["session"] as JsonObject;
        var input = ((session?["audio"] as JsonObject)?["input"] as JsonObject)?["transcription"] as JsonObject;
        if (session?["type"] is not JsonValue type || !type.TryGetValue<string>(out var kind) || kind != "transcription"
            || input?["model"] is not JsonValue value || !value.TryGetValue<string>(out var model) || model is not (Transcribe or TranscribeLive))
            throw new ProviderRequestException("Morph client secrets require a morph-transcribe or morph-transcribe-live transcription session.", 400);

        using var client = CreateClient();
        return await NativeHttp.PostAsync<JsonObject, JsonElement>(client, "realtime/client_secrets", request, Bearer(ApiKey()), headers, Json, ct);
    }

    public bool IsTranscriptionModel(string model)
        => model.Equals(Transcribe, StringComparison.OrdinalIgnoreCase)
            || model.Equals(TranscribeLive, StringComparison.OrdinalIgnoreCase)
            || model.Equals(Transcribe + TranslateSuffix, StringComparison.OrdinalIgnoreCase);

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
        return transcription.NativeAsync(model, request, headers, ct);
    }

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        ValidateTranscriptionModel(request.Model);
        return transcription.StreamAsync(request, headers, ct);
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var translated = false;
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (model.Id.Equals(Transcribe, StringComparison.OrdinalIgnoreCase)
                || model.Id.Equals(TranscribeLive, StringComparison.OrdinalIgnoreCase))
            {
                model.Type = "transcription";
                model.Tags = ["realtime"];
            }
            yield return model;
            if (!translated && model.Id.Equals(Transcribe, StringComparison.OrdinalIgnoreCase))
            {
                translated = true;
                yield return new()
                {
                    Id = model.Id + TranslateSuffix,
                    Name = (model.Name ?? model.Id) + " Translate",
                    Type = "transcription",
                    Tags = ["translate"],
                    OwnedBy = model.OwnedBy,
                    Pricing = model.Pricing
                };
            }
        }
    }

    private static void ValidateTranscriptionModel(string model)
    {
        var translate = model.EndsWith(TranslateSuffix, StringComparison.OrdinalIgnoreCase);
        var baseModel = translate ? model[..^TranslateSuffix.Length] : model;
        if (!baseModel.Equals(Transcribe, StringComparison.OrdinalIgnoreCase) && !baseModel.Equals(TranscribeLive, StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("Morph transcription requires morph-transcribe or morph-transcribe-live.", 422);
        if (translate && !baseModel.Equals(Transcribe, StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("Morph audio translation is supported only by morph-transcribe.", 422);
    }
}
