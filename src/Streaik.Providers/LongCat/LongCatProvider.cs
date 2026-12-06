using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;

namespace Streaik.Providers;

public static class LongCatProviderRegistration
{
    public static IServiceCollection AddLongCat(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, LongCatProvider.Id, "https://api.longcat.chat/");
        return services.AddProvider<LongCatProvider>(LongCatProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class LongCatProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id, "openai/v1/"), IMessagesProvider, INativeChatOptionsProvider
{
    internal const string Id = "longcat";
    private readonly BearerTextEndpoints messages = new(clients, credentials, Id,
        defaultAnthropicVersion: "2023-06-01", messagesPath: "anthropic/v1/messages");

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => messages.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => messages.StreamMessageAsync(request, headers, ct);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (model.Type == "model") model.Type = "language";
            yield return model;
        }
    }
}
