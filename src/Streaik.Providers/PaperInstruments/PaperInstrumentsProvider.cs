using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;

namespace Streaik.Providers.PaperInstruments;

public static class PaperInstrumentsRegistration
{
    public static IServiceCollection AddPaperInstruments(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, PaperInstrumentsProvider.Id, "https://api.paperinstruments.com/v1/");
        return services.AddProvider<PaperInstrumentsProvider>(PaperInstrumentsProvider.Id,
            "anthropic-version", "anthropic-beta", "x-session-id", "x-trace-id");
    }
}

internal sealed class PaperInstrumentsProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleTextProvider(clients, credentials, Id, "messages", nativeOptionEnvelopes: true)
{
    internal const string Id = "paperinstruments";
    protected override bool AcceptChatOptionEnvelopes => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        const string model = "ultramarine-1-flash";
        await Task.CompletedTask;
        yield return new() { Id = model, Name = model, OwnedBy = "PaperInstruments", Type = "chat" };
    }
}
