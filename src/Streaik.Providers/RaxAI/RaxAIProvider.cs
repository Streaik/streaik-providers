using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.RaxAI;

public static class RaxAIRegistration
{
    public static IServiceCollection AddRaxAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, RaxAIProvider.Id, "https://ai.raxcore.dev/api/v1/");
        return services.AddProvider<RaxAIProvider>(RaxAIProvider.Id);
    }
}

internal sealed class RaxAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "raxai";
    protected override bool AcceptChatOptionEnvelopes => true;
    protected override string ReadModelType(JsonElement model) => "language";
    protected override int? ReadMaxTokens(JsonElement model)
        => Property(model, "max_output") is { ValueKind: JsonValueKind.Number } output && output.TryGetInt32(out var count)
            ? count : base.ReadMaxTokens(model);
}
