using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Nextbit;

public static class NextbitRegistration
{
    public static IServiceCollection AddNextbit(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, NextbitProvider.Id, "https://api.nextbit256.com/v1/");
        return services.AddProvider<NextbitProvider>(NextbitProvider.Id);
    }
}

internal sealed class NextbitProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "nextbit";

    protected override bool AcceptChatOptionEnvelopes => true;

    protected override int? ReadMaxTokens(JsonElement model)
        => Property(model, "max_completion_tokens") is { ValueKind: JsonValueKind.Number } max && max.TryGetInt32(out var tokens)
            ? tokens : base.ReadMaxTokens(model);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            model.Type = "language";
            yield return model;
        }
    }
}
