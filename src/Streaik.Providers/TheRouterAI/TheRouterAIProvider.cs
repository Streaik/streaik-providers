using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;

namespace Streaik.Providers;

public static class TheRouterAIRegistration
{
    public static IServiceCollection AddTheRouterAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, TheRouterAIProvider.Id, "https://api.therouter.ai/v1/");
        return services.AddProvider<TheRouterAIProvider>(TheRouterAIProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class TheRouterAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleNativeGatewayText(clients, credentials, Id)
{
    internal const string Id = "therouterai";

    protected override string ReadModelType(JsonElement item) => base.ReadModelType(item) switch
    {
        "chat" or "text" or null => "language",
        "tts" => "speech",
        "stt" => "transcription",
        var type => type
    };

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var seen = new HashSet<(string, string?)>();
        await foreach (var model in base.ListModelsAsync(ct))
            if (seen.Add((model.Id, model.Type))) yield return model;
        foreach (var (id, name) in new[] { ("therouter/auto", "Auto"), ("therouter/free", "Free"), ("therouter/bodybuilder", "Bodybuilder") })
            if (seen.Add((id, "language"))) yield return new() { Id = id, Name = name, Type = "language", OwnedBy = Id };
    }
}
