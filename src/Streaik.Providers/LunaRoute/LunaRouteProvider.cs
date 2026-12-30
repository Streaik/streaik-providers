using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

// Host utilities only. Preserve the dedicated catalog envelopes until their schemas are documented.
public interface ILunaRouteOperations
{
    Task<JsonElement> CountTokensAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct);
    Task<JsonElement> ListTaskModelsAsync(string modelType, CancellationToken ct);
    Task<(string Data, string Mime)> ReadImageAsync(string id, string mime, CancellationToken ct);
}

public static class LunaRouteRegistration
{
    public static IServiceCollection AddLunaRoute(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, LunaRouteProvider.Id, (_, client) =>
        {
            client.BaseAddress = new("https://gw.lunaroute.com/v1/");
            client.Timeout = TimeSpan.FromMinutes(11);
        });
        services.AddHttpClient(LunaRouteProvider.Id).AddHttpMessageHandler(() => new LunaRouteAuthentication());
        PublicMediaDelivery.AddClient(services, LunaRouteProvider.ContentClient);
        services.AddScoped<ILunaRouteOperations>(sp => sp.GetRequiredService<LunaRouteProvider>());
        return services.AddProvider<LunaRouteProvider>(LunaRouteProvider.Id, "anthropic-version", "anthropic-beta",
            "LUNAROUTE-PROJECT-ID", "X-LunaRoute-Concurrency-Key");
    }

    // The compatible transports set Bearer. Use the native key header on the API client only, never BYOK.
    private sealed class LunaRouteAuthentication : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri is not { Scheme: "https", Host: "gw.lunaroute.com", IsDefaultPort: true }
                || request.Headers.Authorization?.Parameter is not { Length: > 0 } key)
                throw new ProviderCredentialException(LunaRouteProvider.Id);
            request.Headers.Authorization = null;
            request.Headers.Remove("LUNAROUTE-API-KEY");
            request.Headers.Add("LUNAROUTE-API-KEY", key);
            return base.SendAsync(request, ct);
        }
    }
}

internal sealed partial class LunaRouteProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IResponsesProvider, IMessagesProvider, IRerankingProvider,
      ITranscriptionProvider, IRawAudioTranscriptionProvider, IDecisionsProvider, ILunaRouteOperations
{
    internal const string Id = "lunaroute";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        providerOptionsEnvelope: true, legacyMetadata: true, prepare: PrepareText, errorCode: ErrorCode);
    private static string? ErrorCode(JsonElement body) => String(Property(body, "error"), "code");
    protected override Func<JsonElement, string?> NativeErrorCode => ErrorCode;

    public async Task<JsonElement> ListTaskModelsAsync(string modelType, CancellationToken ct)
    {
        var path = modelType switch
        {
            "embedding" => "embeddings/models",
            "reranking" => "rerank/models",
            "transcription" => "audio/transcriptions/models",
            "image" => "images/models",
            _ => throw new ProviderRequestException("Unknown LunaRoute model listing.")
        };
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, path, ChatAuth(), ct);
    }

    // Only /models has a documented envelope. Task-specific listings must not be inferred from chat IDs.
    protected override IEnumerable<string?> ReadModelTypes(JsonElement model)
    {
        var caps = Property(model, "capabilities");
        bool Has(string name) => Property(caps, name).ValueKind == JsonValueKind.True;
        if (Has("systemone_extract")) yield return "extraction";
        else if (Has("systemone") || Has("systemone_locate")) yield return "decision";
        else yield return "language";
    }

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);

    private static void PrepareText(string path, Dictionary<string, JsonElement> body)
    {
        if (path != "responses") return;
        if (body.GetValueOrDefault("previous_response_id").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
            || body.GetValueOrDefault("conversation").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw new ProviderRequestException("LunaRoute Responses are stateless. Resend the full history in input.");
        body["store"] = JsonSerializer.SerializeToElement(false);
    }

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);
    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);
    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);
    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);

    public async Task<JsonElement> CountTokensAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = NativeOptionsPayload.Build(request, Id, MessagesJson.Default, mediaOptions: true, legacyMetadata: true);
        payload.Remove("stream");
        payload.Remove("max_tokens");
        var outbound = new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase);
        outbound.TryAdd("anthropic-version", "2023-06-01");
        using var client = CreateClient();
        return (await NativeHttp.PostJsonAsync(client, "messages/count_tokens", payload, ChatAuth(), outbound, MessagesJson.Default, ct, errorCode: ErrorCode)).Body;
    }

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        return await CompatibleInferenceProvider.RerankAsync(client, Id, ApiKey(), request, headers, ct, errorCode: ErrorCode);
    }
}
