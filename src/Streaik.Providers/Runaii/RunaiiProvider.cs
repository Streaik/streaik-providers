using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class RunaiiRegistration
{
    public static IServiceCollection AddRunaii(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, RunaiiProvider.Id, "https://api.runaii.cloud/");
        return services.AddProvider<RunaiiProvider>(RunaiiProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class RunaiiProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id, "v1/"), IResponsesProvider, IMessagesProvider, INativeChatOptionsProvider
{
    internal const string Id = "runaii";
    private readonly BearerTextEndpoints _text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        messagesPath: "api/v1/messages", responsesPath: "v1/responses", messagesApiKeyOnly: true);

    protected override bool IsModelAvailable(JsonElement model)
        => base.IsModelAvailable(model) && Property(model, "is_ready").ValueKind != JsonValueKind.False;

    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, "api/v1/models", Bearer(key), ct);
    }

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamResponseAsync(request, headers, ct);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamMessageAsync(request, headers, ct);
}
