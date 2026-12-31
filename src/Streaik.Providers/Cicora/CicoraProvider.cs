using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class CicoraRegistration
{
    public static IServiceCollection AddCicora(this IServiceCollection services)
    {
        services.AddMemoryCache();
        ProviderServiceCollectionExtensions.AddClient(services, CicoraProvider.Id, (_, client) =>
        {
            client.BaseAddress = new("https://api.cicora.ai/v1/");
            client.Timeout = TimeSpan.FromMinutes(10);
        });
        PublicMediaDelivery.AddClient(services, "cicora-delivery");
        return services.AddProvider<CicoraProvider>(CicoraProvider.Id, "Idempotency-Key", "typesafe-danger-zone-images", "typesafe-danger-zone-long-context");
    }
}

internal sealed partial class CicoraProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleGatewayAudio(clients, credentials, Id, transcriptFields: TranscriptFields, preserveBatchTranscriptDetails: true),
      IResponsesProvider, IMessagesProvider, IStreamingSpeechProvider, IImageModelRoutingProvider, IStreamingImagesProvider, IVideoProvider, IDecisionsProvider
{
    internal const string Id = "cicora";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        providerOptionsEnvelope: true, legacyMetadata: true, observe: Observe, requireTerminalEvent: true, prepare: (path, body) =>
        {
            if (path == "responses" && Array(body.GetValueOrDefault("tools")).Any(t => String(t, "type") == "mcp"))
                throw new ProviderRequestException("Hosted MCP is not supported.", 422);
        });
    protected override Action<object, HttpResponseMessage> ObserveTextResponse => Observe;
    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);
    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);
    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);
    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);

    private sealed record Entry(Model Model, string? Parent = null, string? Voice = null);
    private Task<List<Entry>>? listing;
    private Task<List<Entry>> Catalog(CancellationToken ct) => listing ??= DiscoverAsync(ct);

    private async Task<JsonElement[]> Rows(string path, CancellationToken ct)
    {
        var key = ApiKey();
        var scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        var cacheKey = (Id, scope, path);
        if (cache.TryGetValue(cacheKey, out JsonElement[]? rows) && rows != null) return rows;
        using var client = CreateClient();
        var body = await NativeHttp.GetAsync<JsonElement>(client, path, Bearer(key), ct);
        if (Property(body, "data") is not { ValueKind: JsonValueKind.Array } data) throw new JsonException("Missing Cicora catalog data.");
        rows = data.EnumerateArray().Select(row => NativeMediaOptions.SafeResult(row, key)).ToArray();
        return cache.Set(cacheKey, rows, new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromSeconds(30)));
    }

    private async Task<List<Entry>> DiscoverAsync(CancellationToken ct)
    {
        var result = new List<Entry>();
        var key = ConfiguredApiKey();
        if (string.IsNullOrWhiteSpace(key)) return result;
        var seen = new HashSet<(string, string)>();
        var pages = new HashSet<string>(StringComparer.Ordinal);
        for (var offset = 0; ; )
        {
            var rows = await Rows($"models?limit=1000&offset={offset}", ct);
            if (rows.Length == 0) break;
            if (!pages.Add(string.Join('\n', rows.Select(r => String(r, "id"))))) throw new JsonException("Cicora repeated a catalog page.");
            offset += rows.Length;
            foreach (var row in rows)
            {
                var outputs = Array(Property(Property(row, "architecture"), "output_modalities"));
                foreach (var output in outputs) Add(row, output.ToString() switch
                {
                    "text" => "language", "embeddings" or "embedding" => "embedding", "decisions" or "decision" => "decision",
                    "image" => "image", "video" => "video", "music" => "music", _ => null
                });
                if (Array(Property(row, "supported_parameters")).Any(p => p.ToString() == "questions")) Add(row, "decision");
            }
        }
        foreach (var row in await Rows("images/models", ct)) Add(row, "image");
        foreach (var row in await Rows("videos/models", ct)) Add(row, "video");
        foreach (var row in await Rows("/api/models?kind=audio", ct))
        {
            var audio = Property(row, "audio");
            foreach (var operation in Array(Property(audio, "operations")))
            {
                if (operation.ToString() is not ("speech" or "transcription" or "music")) continue;
                Add(row, operation.ToString());
                if (operation.ToString() != "speech") continue;
                foreach (var group in Array(Property(audio, "profiles")).Where(g => String(g, "operation") == "speech"))
                    foreach (var profile in Array(Property(group, "profiles")))
                        if (String(profile, "voice") is { Length: > 0 } voice && !voice.Any(char.IsControl) && !voice.Contains('/')) Add(row, "speech", voice);
            }
        }
        return result;

        void Add(JsonElement row, string? type, string? voice = null)
        {
            if (type == null || Property(row, "available").ValueKind != JsonValueKind.True || String(row, "id") is not { Length: > 0 } model) return;
            var name = String(row, "name") ?? model;
            var id = voice == null ? model : $"{model}/{voice}";
            if (!seen.Add((id, type))) return;
            result.Add(new(new Model { Id = id, Type = type, Name = voice == null ? name : $"{name} · {voice}",
                OwnedBy = String(row, "owned_by") ?? Id, Description = String(row, "description"), Created = ProviderModelJson.ReadCreated(row),
                Tags = voice != null ? ["voice"] : type == "video" ? ["video"] : null }, voice == null ? null : model, voice));
        }
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var entry in await Catalog(ct)) yield return entry.Model;
    }
    internal async Task<string?> ResolveModelTypeAsync(string model, CancellationToken ct)
    {
        // A shared text/image ID remains conversational on chat routes. Explicit
        // image endpoints do not depend on this chat routing decision.
        var matches = (await Catalog(ct)).Where(e => e.Model.Id == model).Select(e => e.Model.Type).ToArray();
        return matches.Contains("language") ? "language" : matches.FirstOrDefault();
    }
    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct)
        => await ResolveModelTypeAsync(model, ct) == "image";

    private static void Observe(object value, HttpResponseMessage response)
    {
        ReportedProviderCost.RemoveEcho(value, response);
        decimal? Cost(Dictionary<string, JsonElement>? fields, object? usage)
        {
            var native = usage == null ? default : JsonSerializer.SerializeToElement(usage, Json);
            var billing = Property(fields?.GetValueOrDefault(Id) ?? default, "billing");
            // Report the native amount. The original usage and billing objects retain their currency.
            return ReportedProviderCost.Amount(Property(billing, "total_charge")) ?? ReportedProviderCost.Amount(Property(native, "cost"));
        }
        void Attach(ResponseResult result)
        {
            if (Cost(result.AdditionalProperties, result.Usage) is { } amount)
                (result.Metadata ??= new())["gateway"] = ReportedProviderCost.Gateway(default, amount);
        }
        switch (value)
        {
            case ChatCompletion chat: chat.MetadataExtensions = ReportedProviderCost.Attach(chat.MetadataExtensions, Cost(chat.AdditionalProperties, chat.Usage)); break;
            case ChatCompletionUpdate chunk: chunk.AdditionalProperties = ReportedProviderCost.Chat(chunk.AdditionalProperties, Cost(chunk.AdditionalProperties, chunk.Usage)); break;
            case ResponseResult result: Attach(result); break;
            case ResponseCompleted { Response: { } result }: Attach(result); break;
            case ResponseIncompleteEvent { Response: { } result }: Attach(result); break;
            case ResponseFailed { Response: { } result }: Attach(result); break;
        }
    }
}
