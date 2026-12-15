using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class XpersonaProviderRegistration
{
    public static IServiceCollection AddXpersona(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, XpersonaProvider.Id, "https://www.xpersona.co/v1/");
        return services.AddProvider<XpersonaProvider>(XpersonaProvider.Id);
    }
}

internal sealed class XpersonaProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "xpersona";
    protected override bool AcceptChatOptionEnvelopes => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        var key = ConfiguredApiKey();
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "models", string.IsNullOrWhiteSpace(key) ? _ => { } : Bearer(key), ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Array(Property(catalog, "data")))
        {
            ct.ThrowIfCancellationRequested();
            if (String(item, "id") is not { Length: > 0 } id || Property(item, "active").ValueKind == JsonValueKind.False || !seen.Add(id)) continue;
            yield return new() { Id = id, Name = String(item, "name") ?? id, OwnedBy = String(item, "owned_by") ?? "Xpersona",
                Type = "language", Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item),
                ContextWindow = Tokens(item, "context_length"), MaxTokens = Tokens(item, "max_completion_tokens") };
        }
    }

    private static int? Tokens(JsonElement model, string name)
        => Property(model, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var count) ? count : null;
}
