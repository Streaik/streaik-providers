using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class LearnyaRegistration
{
    public static IServiceCollection AddLearnya(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, LearnyaProvider.Id, "https://api.learnya.ai/v1/");
        PublicMediaDelivery.AddClient(services, LearnyaProvider.Assets);
        return services.AddProvider<LearnyaProvider>(LearnyaProvider.Id);
    }
}

internal sealed partial class LearnyaProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleGatewayAudio(clients, credentials, Id, transcriptFormat: "verbose_json", preserveBatchTranscriptDetails: true,
        translationPath: "audio/translations", omitTranscriptModel: true), IChatAudioRoutingProvider, IImageModelRoutingProvider,
        IStreamingTranscriptionProvider
{
    internal const string Id = "learnya", Assets = "learnya-assets";
    private const string AgentPrefix = "agent/", Speech = "speech", Transcription = "transcription", Image = "image";
    private const string Translation = Transcription + "/translate";

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        using var client = CreateClient();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in Array(Property(await DiscoverAsync("models"), "data")))
            if (String(row, "id") is { Length: > 0 } id && seen.Add(id))
                yield return new() { Id = id, Name = id, OwnedBy = String(row, "owned_by") ?? Id, Type = "language",
                    Created = ProviderModelJson.ReadCreated(row) };

        // The inference list only contains chat calibres. Image and audio engines are selected by the plan.
        foreach (var model in StaticModelListing.Read(Id, ct)) yield return model;
        var audio = await DiscoverAsync("audio/capabilities");
        if (Property(audio, "transcription").ValueKind == JsonValueKind.True)
            yield return new() { Id = Transcription, Name = "Learnya Transcription", OwnedBy = Id, Type = "transcription" };
        if (Property(Property(audio, "translation"), "available").ValueKind == JsonValueKind.True)
            yield return new() { Id = Translation, Name = "Learnya Translation", OwnedBy = Id, Type = "transcription", Tags = ["translate"] };
        if (Property(audio, "speech").ValueKind == JsonValueKind.True)
        {
            yield return new() { Id = Speech, Name = "Learnya Speech", OwnedBy = Id, Type = "speech" };
            foreach (var row in Array(Property(await DiscoverAsync("audio/voices"), "data")))
            {
                if (String(row, "id") is not { } voice || !NativeVideoMedia.ValidId(voice) || !seen.Add($"{Speech}/{voice}")) continue;
                var details = new[] { String(row, "nativeLanguage"), String(row, "tone"), String(row, "credit") }.OfType<string>();
                yield return new() { Id = $"{Speech}/{voice}", Name = String(row, "label") ?? voice, OwnedBy = Id, Type = "speech",
                    Tags = ["voice"], Description = string.Join(" · ", details) };
            }
        }
        foreach (var row in Array(Property(await DiscoverAsync("assistants/models"), "data")))
            if (String(row, "id") is { } agent && NativeVideoMedia.ValidId(agent) && seen.Add(AgentPrefix + agent))
                yield return new() { Id = AgentPrefix + agent, Name = agent, OwnedBy = String(row, "owned_by") ?? Id,
                    Type = "language", Tags = ["agent"], Created = ProviderModelJson.ReadCreated(row) };

        async Task<JsonElement> DiscoverAsync(string path)
        {
            // Text, assistant and audio grants are independent.
            try { return await NativeHttp.GetAsync<JsonElement>(client, path, ChatAuth(), ct); }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Forbidden) { return default; }
        }
    }

    public bool IsSpeechModel(string model) => model == Speech || model.Split('/') is [Speech, var voice] && NativeVideoMedia.ValidId(voice);
    public bool IsTranscriptionModel(string model) => model is Transcription or Translation;
    public Task<bool> IsImageModelAsync(string model, CancellationToken ct) => Task.FromResult(model == Image);

    protected override void PrepareSpeech(AudioSpeechRequest request, Dictionary<string, JsonElement> body)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Unknown Learnya speech route.", 422);
        body.Remove("model");
        if (request.Model != Speech) NativeMediaOptions.Set(body, "voice", request.Model[(Speech.Length + 1)..]);
    }

    public override async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await base.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);
        if (result.Response?.Body is JsonElement raw)
        {
            result.Usage = NativeUsage(raw);
            if (Property(raw, "words").ValueKind == JsonValueKind.Array) result.Words = HttpFileTranscription.Timings(raw, "words", "word").ToArray();
        }
        return result;
    }

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => Transcriptions.StreamAsync(request, headers, ct, emulateStreaming: true);

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        using var delivery = CreateClient(Assets);
        return await CompatibleImageGeneration.GenerateInlineByDefaultAsync(client, delivery, Id, ApiKey(), request, headers, ct,
            omitModel: request.Model == Image);
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Learnya only supports image generation.", 422);
}
