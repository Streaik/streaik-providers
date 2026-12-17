using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;

namespace Streaik.Providers;

public static class LogitsRegistration
{
    public static IServiceCollection AddLogits(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, LogitsProvider.Id, "https://api.logits.com/v1/");
        return services.AddProvider<LogitsProvider>(LogitsProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class LogitsProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleTextProvider(clients, credentials, Id, "messages", nativeOptionEnvelopes: true)
{
    internal const string Id = "logits";
    protected override bool AcceptChatOptionEnvelopes => true;

    // Logits accepts an explicit store: false and validates other values upstream.
    protected override void PrepareCompatibleRequest(ChatCompletionOptions request) { }
}
