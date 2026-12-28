using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Osiris;

public static class OsirisRegistration
{
    public static IServiceCollection AddOsiris(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, OsirisProvider.Id, "https://ai.osiris-code.com/v1/");
        return services.AddProvider<OsirisProvider>(OsirisProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class OsirisProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleTextProvider(clients, credentials, Id, "messages", nativeOptionEnvelopes: true), INativeChatOptionsProvider
{
    internal const string Id = "osiris";
    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;
    protected override string ReadModelType(JsonElement model) => "language";
    protected override int? ReadContextWindow(JsonElement model) => ReadInt(model, "max_tokens") ?? base.ReadContextWindow(model);
    protected override int? ReadMaxTokens(JsonElement model) => ReadInt(model, "max_output_tokens");

    private static int? ReadInt(JsonElement model, string name)
        => Property(model, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : null;
}
