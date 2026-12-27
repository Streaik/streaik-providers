using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Kataleptic;

public static class KatalepticProviderRegistration
{
    public static IServiceCollection AddKataleptic(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, KatalepticProvider.Id, "https://api.kataleptic.com/v1/");
        PublicMediaDelivery.AddClient(services, KatalepticProvider.Assets);
        return services.AddProvider<KatalepticProvider>(KatalepticProvider.Id);
    }
}

internal sealed partial class KatalepticProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "kataleptic";
    internal const string Assets = Id + "-assets";
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Speech = "/v1/audio/speech",
        Transcription = "/v1/audio/transcriptions", Images = "/v1/images/generations", Video = "/v1/videos", DecisionsPath = "/v1/decisions";
    private const string Voices = "/v1/audio/voices";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, providerOptionsEnvelope: true);
    private Task<JsonElement[]>? catalog;

    protected override object BuildCompatiblePayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true);

    protected override async Task<string> ResolveChatEndpointAsync(ChatCompletionOptions request, CancellationToken ct)
    {
        request.Model = await RequireModelAsync(request.Model, Chat, ct);
        return ChatEndpointPath;
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        request.Model = await RequireModelAsync(request.Model, Responses, ct);
        return await text.CreateResponseAsync(request, headers, ct);
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        request.Model = await RequireModelAsync(request.Model, Responses, ct);
        await foreach (var part in text.StreamResponseAsync(request, headers, ct)) yield return part;
    }

    private Task<JsonElement[]> CatalogAsync(CancellationToken ct) => catalog ??= LoadCatalogAsync(ct);

    private async Task<JsonElement[]> LoadCatalogAsync(CancellationToken ct)
        => Array(Property(await FetchModelsAsync(ApiKey(), ct), "data")).Where(item => String(item, "id") is { Length: > 0 }
            && Property(item, "active").ValueKind != JsonValueKind.False && Property(item, "retired").ValueKind != JsonValueKind.True
            && String(item, "status") is not ("retired" or "deprecated")
            && !(DateOnly.TryParse(String(item, "expiration_date"), out var end) && end <= DateOnly.FromDateTime(DateTime.UtcNow))).ToArray();

    private static HashSet<string> Endpoints(JsonElement item) => Array(Property(item, "endpoints"))
        .Where(endpoint => endpoint.ValueKind == JsonValueKind.String).Select(endpoint => endpoint.GetString()!).ToHashSet(StringComparer.Ordinal);

    private static string Canonical(JsonElement item) => String(item, "canonical_slug") ?? String(item, "id")!;

    private async Task<JsonElement> FindAsync(string? model, CancellationToken ct)
    {
        var candidates = await CatalogAsync(ct);
        var match = candidates.FirstOrDefault(item => String(item, "id") == model || Canonical(item) == model);
        return match.ValueKind == JsonValueKind.Undefined ? match
            : candidates.FirstOrDefault(item => String(item, "id") == Canonical(match), match);
    }

    private async Task<string> RequireModelAsync(string? model, string endpoint, CancellationToken ct)
    {
        var item = await FindAsync(model, ct);
        if (item.ValueKind == JsonValueKind.Undefined) throw new ProviderRequestException("Unknown Kataleptic model; select a current model from the catalog.", 404);
        if (!Endpoints(item).Contains(endpoint)) throw new ProviderRequestException($"The selected Kataleptic model does not support {endpoint}.", 422);
        return Canonical(item);
    }

    private static string? ModelType(string endpoint) => endpoint switch
    {
        Chat or Responses => "language", Speech => "speech", Transcription => "transcription", Images => "image",
        Video => "video", DecisionsPath => "decision", _ => null
    };

    internal async Task<string?> ResolveModelTypeAsync(string model, CancellationToken ct)
    {
        var endpoints = Endpoints(await FindAsync(model, ct));
        return endpoints.Contains(Chat) || endpoints.Contains(Responses) ? "language" : endpoints.Select(ModelType).FirstOrDefault(type => type is not null);
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var speech = false;
        foreach (var group in (await CatalogAsync(ct)).GroupBy(Canonical, StringComparer.Ordinal))
        {
            var item = group.FirstOrDefault(row => String(row, "id") == group.Key, group.First());
            var endpoints = Endpoints(item);
            var prices = Property(item, "pricing");
            speech |= endpoints.Contains(Speech) && endpoints.Contains(Voices);
            foreach (var type in endpoints.Select(ModelType).OfType<string>().Distinct(StringComparer.Ordinal))
            {
                var price = type is "language" or "decision" ? ProviderPrices.ReadPair(prices, "prompt", "completion") : null;
                if (price is not null) price.InputCacheRead = ProviderPrices.TokenPrice(Property(prices, "input_cache_read"));
                yield return new() { Id = group.Key, Type = type, Name = String(item, "name") ?? group.Key,
                    OwnedBy = String(item, "owned_by") ?? Id, Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item),
                    ContextWindow = Positive(item, "context_length"), MaxTokens = Positive(Property(item, "top_provider"), "max_completion_tokens"),
                    Tags = type == "video" ? ["video"] : null, Pricing = price };
            }
        }
        if (!speech) yield break;
        var voices = await ListVoicesAsync(ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var voice in voices)
        {
            var id = voice.ValueKind == JsonValueKind.String ? voice.GetString() : String(voice, "id") ?? String(voice, "short_name")
                ?? String(voice, "ShortName") ?? String(voice, "name");
            if (string.IsNullOrWhiteSpace(id) || !seen.Add(id)) continue;
            yield return new() { Id = id, Type = "voice", OwnedBy = Id, Name = String(voice, "display_name") ?? String(voice, "DisplayName")
                ?? String(voice, "name") ?? id, Description = String(voice, "locale") ?? String(voice, "Locale") };
        }
    }

    private async Task<JsonElement[]> ListVoicesAsync(CancellationToken ct)
    {
        using var client = CreateClient();
        try
        {
            var result = await NativeHttp.GetAsync<JsonElement>(client, "audio/voices", ChatAuth(), ct);
            var list = result.ValueKind == JsonValueKind.Array ? result : Property(result, "voices");
            if (list.ValueKind == JsonValueKind.Undefined) list = Property(result, "data");
            return Array(list).ToArray();
        }
        catch (Exception error) when (!ct.IsCancellationRequested && error is HttpRequestException or ProviderRequestException or JsonException or OperationCanceledException)
        {
            // Voice catalog failures need not hide the independently discovered models.
            return [];
        }
    }

    private static int? Positive(JsonElement item, string field) => Property(item, field) is { ValueKind: JsonValueKind.Number } number
        && number.TryGetInt32(out var value) && value > 0 ? value : null;
}
