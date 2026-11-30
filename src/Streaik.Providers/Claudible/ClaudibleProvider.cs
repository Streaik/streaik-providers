using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Claudible;

public static class ClaudibleRegistration
{
    public static IServiceCollection AddClaudible(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ClaudibleProvider.Id, "https://claudible.io/");
        return services.AddProvider<ClaudibleProvider>(ClaudibleProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class ClaudibleProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IMessagesProvider, INativeChatOptionsProvider
{
    internal const string Id = "claudible";
    private const string DefaultVersion = "2023-06-01";

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var page = await NativeHttp.GetAsync<JsonElement>(client, "v1/models", Authenticate(key), ct);
        foreach (var item in Array(Property(page, "data")))
        {
            if (String(item, "id") is not { Length: > 0 } model) continue;
            yield return new Model { Id = model, Name = String(item, "display_name") ?? model, Type = "language",
                OwnedBy = String(item, "owned_by") ?? Id, Created = ProviderModelJson.ReadCreated(item), Description = String(item, "description") };
        }
    }

    public async Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        return await NativeHttp.PostAsync<Dictionary<string, JsonElement>, MessagesResponse>(client, "v1/messages",
            NativeOptionsPayload.Build(request, Id, MessagesJson.Default, false), Authenticate(RequiredKey(credentials, Id), headers),
            headers, MessagesJson.Default, ct);
    }

    public async IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        await foreach (var part in NativeHttp.StreamAsync<Dictionary<string, JsonElement>, MessageStreamPart>(client, "v1/messages",
            NativeOptionsPayload.Build(request, Id, MessagesJson.Default, true), Authenticate(RequiredKey(credentials, Id), headers),
            headers, MessagesJson.Default, part => part.Type is "message_stop" or "error", ct)) yield return part;
    }

    private static Action<HttpRequestHeaders> Authenticate(string key, IReadOnlyDictionary<string, string>? headers = null) => outbound =>
    {
        outbound.Add("x-api-key", key);
        if (headers?.Keys.Any(name => name.Equals("anthropic-version", StringComparison.OrdinalIgnoreCase)) != true)
            outbound.Add("anthropic-version", DefaultVersion);
    };
}
