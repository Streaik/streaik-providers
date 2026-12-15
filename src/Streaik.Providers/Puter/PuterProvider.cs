using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class PuterRegistration
{
    public static IServiceCollection AddPuter(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, PuterProvider.Id, "https://api.puter.com/puterai/");
        return services.AddProvider<PuterProvider>(PuterProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class PuterProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id, "openai/v1/"), IMessagesProvider, INativeChatOptionsProvider
{
    internal const string Id = "puter";
    private readonly BearerTextEndpoints messages = new(clients, credentials, Id, messagesPath: "anthropic/v1/messages",
        defaultAnthropicVersion: "2023-06-01", providerOptionsEnvelope: true, legacyMetadata: true);
    protected override bool AcceptChatOptionEnvelopes => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        var raw = await NativeHttp.GetAsync<JsonElement>(client, "chat/models/details", static _ => { }, ct);
        foreach (var item in Array(Property(raw, "models")))
            if (String(item, "puterId") is { Length: > 0 } id)
                yield return new Model { Id = id, Name = String(item, "id") ?? id, OwnedBy = String(item, "provider") ?? "Puter", Type = "language" };
    }

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => messages.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => messages.StreamMessageAsync(request, headers, ct);
}
