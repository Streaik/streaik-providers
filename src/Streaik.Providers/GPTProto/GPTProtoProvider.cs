using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class GPTProtoRegistration
{
    public static IServiceCollection AddGPTProto(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, GPTProtoProvider.Id, "https://gptproto.com/v1/");
        return services.AddProvider<GPTProtoProvider>(GPTProtoProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class GPTProtoProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleTextProvider(clients, credentials, Id, "messages", nativeOptionEnvelopes: true), INativeChatOptionsProvider
{
    internal const string Id = "gptproto";
    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;
    protected override bool HasPublicCatalog => true;
    protected override string ReadModelType(JsonElement model) => base.ReadModelType(model) ?? "language";

    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, "models", string.IsNullOrWhiteSpace(key) ? _ => { } : Bearer(key), ct);
    }
}
