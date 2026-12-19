using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.InferexAI;

public static class InferexAIRegistration
{
    public static IServiceCollection AddInferexAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, InferexAIProvider.Id, "https://api.inferexai.in/v1/");
        return services.AddProvider<InferexAIProvider>(InferexAIProvider.Id);
    }
}

internal sealed partial class InferexAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, "")
{
    internal const string Id = "inferexai";

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);

    protected override JsonElement EmbeddingMetadataBody(JsonElement body) => NativeMediaOptions.SafeResult(body, ApiKey());

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await base.CompleteChatAsync(request, headers, ct);
        if (result.AdditionalProperties?.TryGetValue("error", out var error) == true && error.ValueKind != JsonValueKind.Null)
            throw UpstreamError(error, ApiKey());
        return result;
    }

    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        var result = await base.FetchModelsAsync(key, ct);
        CheckError(result, key);
        return result;
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            model.Type = model.Type switch { "llm" => "language", "stt" => "transcription", "tts" => "speech", _ => model.Type };
            if (model.Type is "language" or "transcription" or "speech" or "embedding") yield return model;
        }
    }

    private static double? Number(JsonElement item, string name)
        => Property(item, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var number) ? number : null;

    private static void CheckError(JsonElement result, string key)
    {
        if (Property(result, "error") is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } error)
            throw UpstreamError(error, key);
    }

    private static ProviderRequestException UpstreamError(JsonElement error, string key)
        => new("InferexAI: " + NativeMediaOptions.SafeResult(error, key).GetRawText(), 502);
}
