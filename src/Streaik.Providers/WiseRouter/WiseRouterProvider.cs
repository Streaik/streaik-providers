using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class WiseRouterProviderRegistration
{
    public static IServiceCollection AddWiseRouter(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, WiseRouterProvider.Id, "https://api.wiserouter.ai/v1/");
        return services.AddProvider<WiseRouterProvider>(WiseRouterProvider.Id);
    }
}

internal sealed class WiseRouterProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "wiserouter";
    private static readonly Dictionary<string, (string Name, string Description)> Preferences = new(StringComparer.Ordinal)
    {
        ["balanced"] = ("WiseRouter Balanced", "Optimal balance between powerful and efficient."),
        ["powerful"] = ("WiseRouter Powerful", "Favors more powerful models for best results but uses more credits."),
        ["efficient"] = ("WiseRouter Efficient", "Prioritizes lighter models when possible to minimize credit usage.")
    };

    protected override object BuildCompatiblePayload(ChatCompletionOptions request, bool stream)
    {
        var payload = NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);
        if (Preferences.ContainsKey(request.Model))
        {
            payload.Remove("model");
            NativeMediaOptions.Set(payload, "router_preference", request.Model);
        }
        return payload;
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        var key = ConfiguredApiKey();
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "models", string.IsNullOrWhiteSpace(key) ? _ => { } : Bearer(key), ct);
        var seen = new HashSet<string>(Preferences.Keys, StringComparer.Ordinal);
        foreach (var item in Array(Property(catalog, "models")))
        {
            ct.ThrowIfCancellationRequested();
            if (String(item, "id") is not { Length: > 0 } id || Property(item, "active").ValueKind == JsonValueKind.False || !seen.Add(id)) continue;
            yield return new() { Id = id, Name = String(item, "name") ?? id, OwnedBy = String(item, "creator") ?? "WiseRouter",
                Description = String(item, "description"), Type = "language" };
        }
        foreach (var (id, entry) in Preferences)
        {
            ct.ThrowIfCancellationRequested();
            yield return new() { Id = id, Name = entry.Name, Description = entry.Description, OwnedBy = "WiseRouter", Type = "language" };
        }
    }
}
