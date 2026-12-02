using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class CortecsRegistration
{
    public static IServiceCollection AddCortecs(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, CortecsProvider.Id, "https://api.cortecs.ai/v1/");
        return services.AddProvider<CortecsProvider>(CortecsProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class CortecsProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IResponsesProvider, IMessagesProvider,
      ISpeechProvider, IStreamingSpeechEventsProvider, ITranscriptionProvider, IStreamingTranscriptionProvider,
      INativeAudioTranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "cortecs";
    private static readonly string[] OcrModels = ["mistral-ocr-4.0", "mistral-ocr-2512", "mistral-ocr-4.1"];
    private readonly BearerTextEndpoints _text = new(clients, credentials, Id);
    private readonly CompatibleTranscriptionEndpoints _transcription = new(clients, credentials, Id, "audio/transcriptions",
        includeResponseMetadata: true, batchResponseFormat: null);

    public bool IsSpeechModel(string model) => ModelLeaf(model).Equals("chatterbox-turbo", StringComparison.OrdinalIgnoreCase);
    public bool IsTranscriptionModel(string model)
    {
        var leaf = ModelLeaf(model);
        return leaf.StartsWith("whisper", StringComparison.OrdinalIgnoreCase) || leaf.StartsWith("voxtral-mini-transcribe", StringComparison.OrdinalIgnoreCase);
    }
    private static string ModelLeaf(string model) => model[(model.LastIndexOf('/') + 1)..];
    internal static bool IsOcrModel(string? model) => OcrModels.Contains(model, StringComparer.OrdinalIgnoreCase);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var key = ConfiguredApiKey();
        if (string.IsNullOrWhiteSpace(key)) yield break;
        var curated = new Dictionary<string, Model>(StringComparer.OrdinalIgnoreCase);
        await foreach (var model in StaticModelListing.ListAsync(Id, key, ct)) curated.Add(model.Id, model);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (!seen.Add(model.Id)) continue;
            if (curated.TryGetValue(model.Id, out var details))
            {
                model.Type = details.Type;
                model.Name = details.Name;
                model.Description ??= details.Description;
            }
            else if (IsSpeechModel(model.Id)) model.Type = "speech";
            else if (IsTranscriptionModel(model.Id)) model.Type = "transcription";
            yield return model;
        }
        foreach (var model in curated.Values)
            if (seen.Add(model.Id)) yield return model;
    }

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => ApplyPreference(base.ChatPayload(request, stream), request.Model);

    private static Dictionary<string, JsonElement> ApplyPreference(Dictionary<string, JsonElement> fields, string? model)
    {
        if (model is not ("speed" or "balanced" or "cost")) return fields;
        // The virtual model is the route, not an upstream model name. It wins over raw options.
        foreach (var key in fields.Keys.Where(key => key.Equals("preference", StringComparison.OrdinalIgnoreCase)).ToArray())
            fields.Remove(key);
        fields.Remove("model");
        fields["preference"] = JsonSerializer.SerializeToElement(model);
        return fields;
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (IsOcrModel(request.Model)) return OcrResponse(await ReadOcrAsync(request.Model!, request, ResponseJson.Default, "input", headers, ct));
        using var client = CreateClient();
        return await NativeHttp.PostAsync<Dictionary<string, JsonElement>, ResponseResult>(client, "responses",
            ResponsePayload(request, false), Bearer(ApiKey()), headers, ResponseJson.Default, ct);
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (IsOcrModel(request.Model))
        {
            var result = OcrResponse(await ReadOcrAsync(request.Model!, request, ResponseJson.Default, "input", headers, ct));
            foreach (var part in OcrResponseEvents(result)) yield return part;
            yield break;
        }
        using var client = CreateClient();
        await foreach (var part in NativeHttp.StreamAsync<Dictionary<string, JsonElement>, ResponseStreamPart>(client, "responses",
            ResponsePayload(request, true), Bearer(ApiKey()), headers, ResponseJson.Default,
            part => part.Type is "response.completed" or "response.failed" or "response.incomplete" or "error", ct)) yield return part;
    }

    private static Dictionary<string, JsonElement> ResponsePayload(ResponseRequest request, bool stream)
        => ApplyPreference(NativeOptionsPayload.Build(request, Id, ResponseJson.Default, stream), request.Model);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => IsOcrModel(request.Model) ? CreateOcrMessageAsync(request, headers, ct) : _text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => IsOcrModel(request.Model) ? StreamOcrMessageAsync(request, headers, ct) : _text.StreamMessageAsync(request, headers, ct);
}
