using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.Responses;
using Streaik.Responses.Streaming;

namespace Streaik.Providers.Abliteration;

public static class AbliterationProviderRegistration
{
    public static IServiceCollection AddAbliteration(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AbliterationProvider.Id, "https://api.abliteration.ai/");
        return services.AddProvider<AbliterationProvider>(AbliterationProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class AbliterationProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id, "v1/"), IResponsesProvider, IMessagesProvider, INativeChatOptionsProvider
{
    internal const string Id = "abliteration";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, prefix: "v1/", defaultAnthropicVersion: "2023-06-01",
        prepare: PrepareTextPayload);

    protected override string ReadModelType(JsonElement model) => "language";

    private static void PrepareTextPayload(string path, Dictionary<string, JsonElement> payload)
    {
        if (path != "messages" || payload.GetValueOrDefault("messages") is not { ValueKind: JsonValueKind.Array } messages) return;
        // Keep the original blocks in the client transcript; Abliteration may reject them on subsequent requests.
        var changed = false;
        var replay = new List<JsonElement>();
        foreach (var message in messages.EnumerateArray())
        {
            if (MediaHttp.String(message, "role") != "assistant" || MediaHttp.Property(message, "content") is not { ValueKind: JsonValueKind.Array } content)
            {
                replay.Add(message);
                continue;
            }
            var blocks = content.EnumerateArray().Where(block => MediaHttp.String(block, "type") switch
            {
                "server_tool_use" => MediaHttp.String(block, "name") is not ("web_search" or "web_fetch"),
                "web_search_tool_result" or "web_fetch_tool_result" => false,
                _ => true
            }).ToArray();
            if (blocks.Length == content.GetArrayLength()) { replay.Add(message); continue; }
            changed = true;
            if (blocks.Length == 0) continue;
            var turn = message.EnumerateObject().ToDictionary(field => field.Name, field => field.Value);
            turn["content"] = JsonSerializer.SerializeToElement(blocks);
            replay.Add(JsonSerializer.SerializeToElement(turn));
        }
        if (changed) payload["messages"] = JsonSerializer.SerializeToElement(replay);
    }

    protected override void PrepareCompatibleRequest(ChatCompletionOptions request)
    {
        base.PrepareCompatibleRequest(request);
        if (request.Stream == true)
        {
            request.StreamOptions ??= new();
            request.StreamOptions.IncludeUsage = true;
        }
    }

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);
}
