using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers.Decisions;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class NurionRegistration
{
    public static IServiceCollection AddNurion(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, NurionProvider.Id, "https://api.nurion.com/v1/");
        return services.AddProvider<NurionProvider>(NurionProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class NurionProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleSystemOneChat(clients, credentials, Id)
{
    internal const string Id = "nurion";

    // Neither an OpenAI object discriminator nor the spelling of an ID identifies its endpoint.
    protected override IEnumerable<string?> ReadModelTypes(JsonElement row)
        => (String(row, "endpoint_family") ?? String(row, "type")) switch
        {
            "language" or "chat" => ["language"],
            "decision" or "systemone" => ["decision"],
            _ => []
        };
}
