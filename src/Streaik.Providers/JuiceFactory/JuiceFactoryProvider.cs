using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.JuiceFactory;

public static class JuiceFactoryRegistration
{
    public static IServiceCollection AddJuiceFactory(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, JuiceFactoryProvider.Id, "https://api.juicefactory.ai/v1/");
        return services.AddProvider<JuiceFactoryProvider>(JuiceFactoryProvider.Id);
    }
}

internal sealed class JuiceFactoryProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, "")
{
    internal const string Id = "juicefactory";
    private static readonly HashSet<string> NativeChatOverrides = new(StringComparer.Ordinal) { "tool_choice" };

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true,
            scopedOverrides: NativeChatOverrides);

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        var raw = await FetchModelsAsync(key, ct);
        var rows = Property(raw, "data");
        if (rows.ValueKind != JsonValueKind.Array) throw new JsonException("JuiceFactory returned no model list.");
        foreach (var item in rows.EnumerateArray())
        {
            if (String(item, "id") is not { } id || string.IsNullOrWhiteSpace(id)) continue;
            yield return new() { Id = id, Name = id, OwnedBy = String(item, "owned_by") ?? "JuiceFactory",
                Type = String(item, "type") ?? "language" };
        }
    }
}
