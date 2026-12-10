using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Tinfoil;

public static class TinfoilRegistration
{
    public static IServiceCollection AddTinfoil(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, TinfoilProvider.Id, "https://inference.tinfoil.sh/v1/");
        return services.AddProvider<TinfoilProvider>(TinfoilProvider.Id);
    }
}

internal sealed class TinfoilProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "tinfoil";

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        var body = await NativeHttp.GetAsync<JsonElement>(client, "models", _ => { }, ct);
        var models = Array(Property(body, "data"))
            .Where(item => String(item, "type") is "language" or "chat" or "code" or "title" or "safety")
            .Select(item => (Item: item, Id: String(item, "id")))
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Id))
            .DistinctBy(entry => entry.Id, StringComparer.Ordinal)
            .OrderByDescending(entry => ProviderModelJson.ReadCreated(entry.Item));
        foreach (var (item, model) in models)
        {
            ct.ThrowIfCancellationRequested();
            yield return new() { Id = model!, Name = String(item, "name") ?? model!, Type = "language", OwnedBy = String(item, "owned_by") ?? Id,
                Created = ProviderModelJson.ReadCreated(item), Description = String(item, "description"),
                ContextWindow = ProviderModelJson.ReadInt32(item, "context_window"), MaxTokens = ProviderModelJson.ReadInt32(item, "max_tokens") };
        }
    }
}
