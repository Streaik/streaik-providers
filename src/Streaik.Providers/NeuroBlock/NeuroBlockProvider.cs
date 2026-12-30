using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class NeuroBlockRegistration
{
    public static IServiceCollection AddNeuroBlock(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, NeuroBlockProvider.Id, "https://api.neuroblockos.com/v1/");
        InferenceResponseHeaders.Register(services, NeuroBlockProvider.Id, "X-Voice-Lang");
        return services.AddProvider<NeuroBlockProvider>(NeuroBlockProvider.Id);
    }
}

internal sealed class NeuroBlockProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleGatewayAudio(clients, credentials, Id, transcriptFormat: "verbose_json", preserveBatchTranscriptDetails: true),
        IChatAudioRoutingProvider, IStreamingTranscriptionProvider
{
    internal const string Id = "neuroblock";
    private const string Ocr = "extract-document";

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var model in StaticModelListing.Read(Id, ct))
            if (seen.Add(model.Id)) yield return model;
        await foreach (var model in base.ListModelsAsync(ct))
            if (seen.Add(model.Id)) yield return model;
    }

    protected override string ReadModelType(JsonElement model) => "language";
    protected override int? ReadMaxTokens(JsonElement model) => base.ReadMaxTokens(model) ?? 4096;
    protected override int? ReadContextWindow(JsonElement model) => base.ReadContextWindow(model) ?? String(model, "id") switch
    {
        "neuroai-27b" => 131072, "neuroai-9b" or "neuroai-4b" => 32768, _ => null
    };

    public bool IsSpeechModel(string model) => model == "tts-1";
    public bool IsTranscriptionModel(string model) => model == "whisper-1";

    protected override void PrepareSpeech(AudioSpeechRequest request, Dictionary<string, JsonElement> body)
    {
        if (body.ContainsKey("speed") || NativeMediaOptions.StringOption(body, "response_format") is not (null or "wav"))
            throw new ProviderRequestException("NeuroBlock supports WAV speech without speed control.", 422);
        NativeMediaOptions.Set(body, "response_format", "wav");
    }

    public override async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await base.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);
        if (result.Response?.Body is JsonElement raw) result.Usage = NativeUsage(raw);
        return result;
    }

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => Transcriptions.StreamAsync(request, headers, ct, emulateStreaming: true);

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
    {
        var body = base.ChatPayload(request, stream);
        // The contract initializes tools to []. Don't send a function list alongside native retrieval unless requested.
        if (body.GetValueOrDefault("tools") is { ValueKind: JsonValueKind.Array } tools && tools.GetArrayLength() == 0)
            body.Remove("tools");
        return body;
    }

    public override Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => request.Model == Ocr ? ExtractAsync(request, headers, ct) : base.CompleteChatAsync(request, headers, ct);

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (request.Model == Ocr) yield return NativeTextTask.Completed(await ExtractAsync(request, headers, ct));
        else await foreach (var chunk in base.StreamChatAsync(request, headers, ct)) yield return chunk;
    }

    private async Task<ChatCompletion> ExtractAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        NativeTextTask.Validate(request);
        var documents = NativeDocumentChat.Read(request, allowUrl: false);
        if (documents.Length != 1) throw new ProviderRequestException("NeuroBlock extraction requires one inline document or image.", 422);
        using var client = CreateClient();
        return await NativeDocumentChat.PostFilesAsync(client, Id, Ocr, "/api/v1/external/extract-document", "X-API-Key", ApiKey(),
            headers, documents, "file", new(), "text", ct);
    }
}
