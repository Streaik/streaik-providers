using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Fal;

public static class FalRegistration
{
    public static IServiceCollection AddFal(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, FalProvider.Id, "https://fal.run/openrouter/router/openai/");
        ProviderServiceCollectionExtensions.AddClient(services, FalProvider.Catalog, "https://api.fal.ai/v1/");
        return services.AddProvider<FalProvider>(FalProvider.Id);
    }
}

internal sealed class FalProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "fal", Catalog = "fal-catalog";
    protected override bool AcceptChatOptionEnvelopes => true;
    protected override Action<HttpRequestHeaders> ChatAuth() => Key(ApiKey());

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = CreateClient(Catalog);
        var auth = Key(key);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var path = "models";
        for (var page = 0; page < 200; page++)
        {
            var result = await NativeHttp.GetAsync<JsonElement>(client, path, auth, ct);
            if (Property(result, "models") is not { ValueKind: JsonValueKind.Array } models)
                throw new JsonException("Fal returned an invalid model list.");
            foreach (var item in models.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                if (String(item, "endpoint_id") is not { Length: > 0 } model || !ids.Add(model)) continue;
                var metadata = Property(item, "metadata");
                if (String(metadata, "status")?.Equals("deprecated", StringComparison.OrdinalIgnoreCase) == true) continue;
                var type = ModelType(String(metadata, "category"));
                yield return new() { Id = model, Name = String(metadata, "display_name") ?? model,
                    Description = String(metadata, "description"), OwnedBy = Id, Type = type, Tags = Tags(metadata, type) };
            }
            if (Property(result, "has_more").ValueKind != JsonValueKind.True) yield break;
            if (String(result, "next_cursor") is not { Length: > 0 and <= 4096 } cursor || !cursors.Add(cursor))
                throw new JsonException("Fal returned an invalid model cursor.");
            path = "models?cursor=" + Uri.EscapeDataString(cursor);
        }
        throw new JsonException("Fal model pagination exceeded the page limit.");
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.PostAsync<Dictionary<string, JsonElement>, ResponseResult>(client, "responses", Payload(request, false),
            ChatAuth(), headers, ResponseJson.Default, ct);
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        await foreach (var part in NativeHttp.StreamAsync<Dictionary<string, JsonElement>, ResponseStreamPart>(client, "responses", Payload(request, true),
            ChatAuth(), headers, ResponseJson.Default, part => part.Type is "response.completed" or "response.failed" or "response.incomplete" or "error", ct))
            yield return part;
    }

    private static Dictionary<string, JsonElement> Payload(ResponseRequest request, bool stream)
        => NativeOptionsPayload.Build(request, Id, ResponseJson.Default, stream, mediaOptions: true, legacyMetadata: true);

    private static string ModelType(string? category) => category?.ToLowerInvariant() switch
    {
        "text-to-image" or "image-to-image" => "image",
        "text-to-video" or "image-to-video" or "video-to-video" => "video",
        "audio-to-text" or "speech-to-text" => "transcription",
        "text-to-audio" or "audio-to-audio" => "speech",
        _ => "language"
    };

    private static string[]? Tags(JsonElement metadata, string type)
    {
        List<string> tags = [];
        if (Property(metadata, "tags") is { ValueKind: JsonValueKind.Array } values)
            tags.AddRange(values.EnumerateArray()
                .Where(value => value.ValueKind == JsonValueKind.String)
                .Select(value => value.GetString())
                .Where(tag => !string.IsNullOrWhiteSpace(tag))!
                .Select(tag => tag!.Trim().ToLowerInvariant())
                .Distinct(StringComparer.Ordinal));
        if (type == "language" && String(metadata, "category")?.EndsWith("-to-text", StringComparison.OrdinalIgnoreCase) == true && !tags.Contains("vision"))
            tags.Add("vision");
        return tags.Count > 0 ? [.. tags] : null;
    }

    private static Action<HttpRequestHeaders> Key(string key) => headers => headers.Authorization = new("Key", key);
}
