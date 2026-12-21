using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.LightOn;

public static class LightOnRegistration
{
    public static IServiceCollection AddLightOn(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, LightOnProvider.Id, "https://api.lighton.ai/api/v3/");
        return services.AddProvider<LightOnProvider>(LightOnProvider.Id);
    }
}

internal sealed class LightOnProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), INativeChatOptionsProvider
{
    internal const string Id = "lighton";
    public bool UsesScopedChatOptions => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        using var client = CreateClient();
        var root = await NativeHttp.GetAsync<JsonElement>(client, "instance/models", ChatAuth(), ct);
        var seen = new HashSet<(string, string)>();
        foreach (var item in Array(root))
        {
            if (Property(item, "enabled").ValueKind != JsonValueKind.True) continue;
            var type = String(item, "model_type")?.Trim() switch
            {
                "Large Language Model" or "Vision Language Model" => "language",
                "Embedding Model" => "embedding",
                _ => null
            };
            var id = String(item, "technical_name");
            var name = String(item, "name");
            if (type is null || string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name) || !seen.Add((id, type))) continue;
            yield return new() { Id = id, Name = name, Type = type, OwnedBy = Id, Description = String(item, "description") };
        }
    }

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);

    protected override JsonElement EmbeddingMetadataBody(JsonElement body) => NativeMediaOptions.SafeResult(body, ApiKey());
}
