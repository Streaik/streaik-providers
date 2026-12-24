using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class AudomeRegistration
{
    public static IServiceCollection AddAudome(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AudomeProvider.Id, "https://audome.io/api/v1/");
        PublicMediaDelivery.AddClient(services, AudomeProvider.Assets);
        return services.AddProvider<AudomeProvider>(AudomeProvider.Id, "Idempotency-Key");
    }
}

internal sealed partial class AudomeProvider(IHttpClientFactory clients, IProviderCredentials credentials, ISessionAgentReceipts? protection = null)
    : CompatibleGatewayAudio(clients, credentials, Id, transcriptCost: ReportedHeaderCost), IResponsesProvider, IImageProvider, INativeAudioSpeechProvider, ISpeechProvider
{
    internal const string Id = "audome";
    internal const string Assets = "audome-assets";
    internal const string Agent = "agent";
    private readonly BearerTextEndpoints responses = new(clients, credentials, Id, providerOptionsEnvelope: true, legacyMetadata: true);
    private readonly AudomeAgent agent = new(clients, credentials, protection);
    private Task<JsonElement>? directory;

    private Task<JsonElement> DirectoryAsync(CancellationToken ct) => directory ??= FetchModelsAsync(ConfiguredApiKey() ?? "", ct);

    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        using var client = CreateClient();
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "models", string.IsNullOrWhiteSpace(key) ? _ => { } : Bearer(key), ct);
        if (Property(catalog, "data").ValueKind != JsonValueKind.Array) throw new JsonException("Audome did not return a model list.");
        return catalog;
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(ConfiguredApiKey()))
            yield return new() { Id = Agent, Name = "Audome Creative Agent", Type = "language", OwnedBy = "Audome", Tags = ["agent"] };

        foreach (var item in Array(Property(await DirectoryAsync(ct), "data")))
        {
            if (String(item, "id") is not { Length: > 0 } id || TypeOf(item) is not { } type) continue;
            ct.ThrowIfCancellationRequested();
            yield return new() { Id = id, Name = String(item, "name") ?? id, Type = type, OwnedBy = String(item, "owned_by") ?? Id,
                Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item),
                ContextWindow = ReadContextWindow(item), MaxTokens = ReadMaxTokens(Property(item, "top_provider")) };
        }
    }

    internal async Task<string?> ResolveModelTypeAsync(string model, CancellationToken ct)
    {
        if (model == Agent) return "language";
        var catalog = await DirectoryAsync(ct);
        return Array(Property(catalog, "data")).Where(item => String(item, "id") == model).Select(TypeOf).FirstOrDefault(type => type is not null);
    }

    private static string? TypeOf(JsonElement model)
    {
        var native = Property(model, "audome");
        if (Property(native, "available").ValueKind == JsonValueKind.False) return null;
        return (String(native, "kind"), String(native, "endpoint")) switch
        {
            ("chat", "/api/v1/chat/completions") => "language",
            ("embedding", "/api/v1/embeddings") => "embedding",
            ("image", "/api/v1/images/generations") => "image",
            ("tts", "/api/v1/audio/speech") => "speech",
            ("stt", "/api/v1/audio/transcriptions") => "transcription",
            ("music", "/api/v1/audio/music") => "music",
            ("sfx", "/api/v1/audio/sfx") => "sfx",
            _ => null
        };
    }

    protected override void PrepareCompatibleRequest(ChatCompletionOptions request) { }

    protected override async Task<(JsonElement Body, Dictionary<string, string?> Headers)> SendEmbeddingAsync(HttpClient client,
        Dictionary<string, JsonElement> body, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var request = NativeHttp.Post("embeddings", body, Bearer(ApiKey()), headers, Json, "application/json");
        using var upstream = await NativeHttp.SendAsync(client, request, ct);
        var result = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        return (WithUsage(result, upstream), ChargeHeaders(upstream).ToDictionary(header => header.Key, header => (string?)header.Value));
    }

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
    {
        var body = base.ChatPayload(request, stream);
        if (stream && !body.ContainsKey("stream_options"))
            body["stream_options"] = JsonSerializer.SerializeToElement(new { include_usage = true }, Json);
        return body;
    }

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => request.Model == Agent ? agent.CreateResponseAsync(request, headers, ct) : responses.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => request.Model == Agent ? agent.StreamResponseAsync(request, headers, ct) : responses.StreamResponseAsync(request, headers, ct);
}
