using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;

namespace Streaik.Providers;

public static class AntbaseRegistration
{
    public static IServiceCollection AddAntbase(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AntbaseProvider.Id, "https://antbase.ai/v1/");
        return services.AddProvider<AntbaseProvider>(AntbaseProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class AntbaseProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IMessagesProvider, INativeChatOptionsProvider
{
    internal const string Id = "antbase";
    private readonly BearerTextEndpoints _text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01");

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamMessageAsync(request, headers, ct);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (model.Type == "model") model.Type = "language";
            yield return model;
        }
    }
}
