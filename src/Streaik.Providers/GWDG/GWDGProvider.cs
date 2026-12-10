using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class GWDGProviderRegistration
{
    public static IServiceCollection AddGWDG(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, GWDGProvider.Id, "https://chat-ai.academiccloud.de/v1/");
        return services.AddProvider<GWDGProvider>(GWDGProvider.Id);
    }
}

internal sealed class GWDGProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IEmbeddingMetadataProvider
{
    internal const string Id = "gwdg";
    private static readonly string[] EmbeddingModels = ["e5-mistral-7b-instruct", "multilingual-e5-large-instruct", "qwen3-embedding-4b"];

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var result = await FetchModelsAsync(ApiKey(), ct);
        var data = Property(result, "data");
        if (data.ValueKind != JsonValueKind.Array) throw new JsonException("GWDG model discovery must contain a data array.");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in data.EnumerateArray())
        {
            if (String(item, "id") is not { } id || string.IsNullOrWhiteSpace(id) ||
                !HasText(item, "input") || !HasText(item, "output") || !seen.Add(id)) continue;
            yield return new() { Id = id, Name = String(item, "name") ?? id, OwnedBy = String(item, "owned_by") ?? "GWDG",
                Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item), Type = "language" };
        }
        foreach (var model in EmbeddingModels)
            if (seen.Add(model)) yield return new() { Id = model, Name = model, OwnedBy = "GWDG", Type = "embedding" };
    }

    public async Task<OpenAIEmbeddingResponse> EmbedAsync(OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => (await EmbedWithMetadataAsync(request, headers, ct)).Result;

    public async Task<(OpenAIEmbeddingResponse Result, JsonElement Body, Dictionary<string, string?> Headers)> EmbedWithMetadataAsync(
        OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, "embeddings", NativeOptionsPayload.Build(request, Id, Json),
            Bearer(ApiKey()), headers, Json, ct);
        if (Property(body, "data").ValueKind != JsonValueKind.Array) throw new JsonException("Missing GWDG embeddings.");
        var result = body.Deserialize<OpenAIEmbeddingResponse>(Json) ?? throw new JsonException("Missing GWDG embedding response.");
        result.Model = String(body, "model") ?? request.Model;
        return (result, body, NativeHttp.SafeResponseMetadataHeaders(upstream));
    }

    private static bool HasText(JsonElement item, string name)
        => Array(Property(item, name)).Any(value => value.ValueKind == JsonValueKind.String && value.ValueEquals("text"));
}
