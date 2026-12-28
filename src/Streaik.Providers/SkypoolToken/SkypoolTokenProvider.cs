using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers;

public static class SkypoolTokenRegistration
{
    public static IServiceCollection AddSkypoolToken(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SkypoolTokenProvider.Id, "https://a.skypool.xyz/v1/");
        return services.AddProvider<SkypoolTokenProvider>(SkypoolTokenProvider.Id);
    }
}

internal sealed class SkypoolTokenProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "skypooltoken";
    protected override bool AcceptChatOptionEnvelopes => true;
    protected override bool HasPublicCatalog => true;

    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, "models", _ => { }, ct);
    }

    protected override string ReadModelType(JsonElement row) => "language";

    protected override int? ReadMaxTokens(JsonElement row)
        => MediaHttp.Property(row, "max_output_tokens") is { ValueKind: JsonValueKind.Number } max && max.TryGetInt32(out var tokens)
            ? tokens : base.ReadMaxTokens(row);
}
