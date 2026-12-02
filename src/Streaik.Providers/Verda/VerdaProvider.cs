using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class VerdaProviderRegistration
{
    public static IServiceCollection AddVerda(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, VerdaProvider.Id, "https://inference.verda.com/v1/");
        return services.AddProvider<VerdaProvider>(VerdaProvider.Id);
    }
}

internal sealed class VerdaProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "verda";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id);

    public override IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        request.StreamOptions ??= new();
        request.StreamOptions.IncludeUsage ??= true;
        return base.StreamChatAsync(request, headers, ct);
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        var catalog = await FetchModelsAsync(key, ct);
        foreach (var item in Array(Property(catalog, "data")))
        {
            if (String(item, "id") is not { Length: > 0 } id) continue;
            if (id.StartsWith(Id + "/", StringComparison.OrdinalIgnoreCase)) id = id[(Id.Length + 1)..];
            if (id.Length == 0) continue;
            yield return new()
            {
                Id = id, Type = String(item, "type") ?? "language", Name = String(item, "name") ?? id,
                OwnedBy = String(item, "owned_by") ?? Id, Description = String(item, "description"),
                Created = ProviderModelJson.ReadCreated(item)
            };
        }
    }

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);
}
