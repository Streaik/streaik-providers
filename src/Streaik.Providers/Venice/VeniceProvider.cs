using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class VeniceRegistration
{
    public static IServiceCollection AddVenice(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, VeniceProvider.Id, "https://api.venice.ai/api/v1/");
        PublicMediaDelivery.AddClient(services, VeniceProvider.Assets);
        return services.AddProvider<VeniceProvider>(VeniceProvider.Id);
    }
}

internal sealed partial class VeniceProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleGatewayAudio(clients, credentials, Id, transcriptFormat: "json", transcriptFields: TranscriptFields,
        transcriptSegments: TranscriptSegments, transcriptText: TranscriptText), IStreamingSpeechProvider
{
    internal const string Id = "venice", Assets = "venice-assets";
    private const string Character = ":character_slug=";
    protected override bool AdaptBatchTranscriptToStream => true;

    protected override void PrepareSpeech(AudioSpeechRequest request, Dictionary<string, JsonElement> body)
    {
        body.Remove("streaming");
        if (body.Remove("instructions", out var instructions)) body.TryAdd("prompt", instructions);
        body.TryAdd("response_format", JsonSerializer.SerializeToElement("mp3"));
    }

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SendSpeechAsync(request, true, headers, ct);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        var key = OptionalApiKey();
        var authenticated = !string.IsNullOrWhiteSpace(key);
        var auth = authenticated ? Bearer(key!) : _ => { };
        var seen = new HashSet<(string, string)>();
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "models?type=all", auth, ct);
        foreach (var item in Array(Property(catalog, "data")))
        {
            if (String(item, "id") is not { Length: > 0 } id || Property(item, "active").ValueKind == JsonValueKind.False) continue;
            var spec = Property(item, "model_spec");
            if (Property(spec, "deprecated").ValueKind == JsonValueKind.True || Property(spec, "offline").ValueKind == JsonValueKind.True) continue;
            var type = String(item, "type") switch
            {
                null or "text" or "chat" => "language", "tts" => "speech", "asr" or "stt" => "transcription",
                "inpaint" or "upscale" => "image", ("image" or "video" or "embedding" or "decision") and var supported => supported,
                _ => null
            };
            if (type is null || !seen.Add((id, type))) continue;
            var prices = Property(spec, "pricing");
            decimal? Price(string name) => ProviderPrices.TokenPrice(Property(Property(prices, name), "usd")) / 1_000_000m;
            yield return new() { Id = id, Type = type, Name = String(spec, "name") ?? id, Description = String(spec, "description"),
                OwnedBy = String(item, "owned_by") ?? Id, Created = ProviderModelJson.ReadCreated(item),
                ContextWindow = Size(spec, type == "decision" ? "maxStateTokens" : "availableContextTokens"), MaxTokens = Size(spec, "maxCompletionTokens"),
                Pricing = type is "language" or "embedding" or "decision" && Price("input") is { } input && Price("output") is { } output
                    ? new() { Input = input, Output = output, InputCacheRead = Price("cache_input") } : null };
        }

        foreach (var id in new[] { "upscale", "background-remove" })
            if (seen.Add((id, "image"))) yield return new() { Id = id, Name = id, OwnedBy = Id, Type = "image" };
        if (!authenticated) yield break;

        const int pageSize = 100;
        for (var offset = 0; offset < 10000; offset += pageSize)
        {
            JsonElement raw;
            try { raw = await NativeHttp.GetAsync<JsonElement>(client, $"characters?limit={pageSize}&offset={offset}", auth, ct); }
            catch (HttpRequestException) when (!ct.IsCancellationRequested) { yield break; }
            var items = Array(Property(raw, "data")).ToArray();
            foreach (var item in items)
            {
                if (String(item, "modelId") is not { Length: > 0 } model || String(item, "slug") is not { Length: > 0 } slug) continue;
                var id = model + Character + slug;
                if (seen.Add((id, "language"))) yield return new() { Id = id, Type = "language", Name = String(item, "name") ?? slug,
                    OwnedBy = Id, Description = String(item, "description") };
            }
            if (items.Length < pageSize) yield break;
        }
    }

    private static int? Size(JsonElement body, string name)
        => Property(body, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var result) ? result : null;

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
    {
        var body = base.ChatPayload(request, stream);
        if (request.Model.IndexOf(Character, StringComparison.Ordinal) is > 0 and var split)
        {
            var slug = request.Model[(split + Character.Length)..];
            if (string.IsNullOrWhiteSpace(slug)) throw new ProviderRequestException("Venice requires a character slug.");
            var native = body.GetValueOrDefault("venice_parameters");
            if (native.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object))
                throw new ProviderRequestException("venice_parameters must be an object with a character model.");
            var parameters = native.ValueKind == JsonValueKind.Object ? ToObject(native) : new();
            parameters["character_slug"] = slug;
            Set(body, "venice_parameters", parameters);
            Set(body, "model", request.Model[..split]);
        }
        return body;
    }

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await base.CompleteChatAsync(request, headers, ct);
        if (result.Choices?.FirstOrDefault(choice => choice.Index == 0)?.Message is { } message)
        {
            var annotations = (message.Annotations ?? []).ToList();
            var seen = annotations.OfType<ChatCompletionAnnotation>().Select(a => a.UrlCitation.Url).ToHashSet(StringComparer.Ordinal);
            annotations.AddRange(Citations(result.AdditionalProperties, seen));
            if (annotations.Count > 0) message.Annotations = annotations;
        }
        return result;
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var chunk in base.StreamChatAsync(request, headers, ct))
        {
            if (chunk.Choices?.FirstOrDefault(choice => choice.Index == 0)?.Delta is { } delta)
            {
                var annotations = Array(delta.AdditionalProperties?.GetValueOrDefault("annotations") ?? default).ToList();
                foreach (var annotation in annotations)
                    if (String(Property(annotation, "url_citation"), "url") is { } url) seen.Add(url);
                annotations.AddRange(Citations(chunk.AdditionalProperties, seen).Select(x => JsonSerializer.SerializeToElement(x, Json)));
                if (annotations.Count > 0) (delta.AdditionalProperties ??= [])["annotations"] = JsonSerializer.SerializeToElement(annotations, Json);
            }
            yield return chunk;
        }
    }

    private static IEnumerable<ChatCompletionAnnotation> Citations(Dictionary<string, JsonElement>? fields, HashSet<string> seen)
    {
        var raw = fields?.GetValueOrDefault("venice_parameters") ?? default;
        foreach (var item in Array(Property(raw, "web_search_citations")))
            if (String(item, "url") is { Length: > 0 } url && Uri.TryCreate(url, UriKind.Absolute, out var link)
                && link.Scheme is "https" or "http" && link.UserInfo.Length == 0 && seen.Add(url))
                yield return new() { UrlCitation = new() { Url = url, Title = String(item, "title") ?? url,
                    StartIndex = Size(item, "start_index") ?? 0, EndIndex = Size(item, "end_index") ?? 0 }, AdditionalProperties = Metadata(Id, item) };
    }
}
