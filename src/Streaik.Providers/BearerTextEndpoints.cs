using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.Messages;
using Streaik.Responses;
using Streaik.Responses.Streaming;

namespace Streaik.Providers;

internal class BearerTextEndpoints(IHttpClientFactory clients, IProviderCredentials credentials, string id, bool allowAnonymous = false,
    string prefix = "", string? defaultAnthropicVersion = null, string messagesPath = "messages", string responsesPath = "responses",
    bool messagesApiKeyHeader = false, bool providerOptionsEnvelope = false, bool legacyMetadata = false,
    string? messagesClient = null, bool messagesApiKeyOnly = false, bool fixedAnthropicVersion = false,
    Action<string, Dictionary<string, JsonElement>>? prepare = null, IReadOnlySet<string>? scopedMessageOverrides = null,
    IReadOnlySet<string>? scopedResponseOverrides = null, Action<object, HttpResponseMessage>? observe = null,
    Func<JsonElement, string?>? errorCode = null, bool requireTerminalEvent = false,
    Action<string, HttpResponseMessage>? observeComment = null)
    : IResponsesProvider, IMessagesProvider, INativeChatOptionsProvider
{
    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => PostAsync<ResponseRequest, ResponseResult>(responsesPath, request, headers, ResponseJson.Default, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamAsync<ResponseRequest, ResponseStreamPart>(responsesPath, request, headers, ResponseJson.Default,
            part => part.Type is "response.completed" or "response.failed" or "response.incomplete" or "response.cancelled" or "error", ct);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => PostAsync<MessagesRequest, MessagesResponse>(messagesPath, request, headers, MessagesJson.Default, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamAsync<MessagesRequest, MessageStreamPart>(messagesPath, request, headers, MessagesJson.Default,
            part => part.Type is "message_stop" or "error", ct);

    private async Task<TResult> PostAsync<TRequest, TResult>(string path, TRequest request,
        IReadOnlyDictionary<string, string> headers, JsonSerializerOptions json, CancellationToken ct)
    {
        using var client = CreateClient(path == messagesPath ? messagesClient : null);
        return await NativeHttp.PostAsync<Dictionary<string, JsonElement>, TResult>(client, prefix + path,
            Payload(path, request, json, false), Auth(path, headers), RequestHeaders(path, headers), json, ct, observe, errorCode);
    }

    private async IAsyncEnumerable<TEvent> StreamAsync<TRequest, TEvent>(string path, TRequest request,
        IReadOnlyDictionary<string, string> headers, JsonSerializerOptions json, Func<TEvent, bool> terminal, [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient(path == messagesPath ? messagesClient : null);
        await foreach (var part in NativeHttp.StreamAsync<Dictionary<string, JsonElement>, TEvent>(client, prefix + path,
            Payload(path, request, json, true), Auth(path, headers), RequestHeaders(path, headers), json, terminal, ct,
            observe: observe, errorCode: errorCode, observeComment: observeComment))
        {
            yield return part;
            if (requireTerminalEvent && terminal(part)) yield break;
        }
        if (requireTerminalEvent) throw new IOException("Missing terminal protocol event.");
    }

    private Dictionary<string, JsonElement> Payload<T>(string path, T request, JsonSerializerOptions json, bool stream)
    {
        var payload = NativeOptionsPayload.Build(request, id, json, stream, mediaOptions: providerOptionsEnvelope, legacyMetadata: legacyMetadata,
            scopedOverrides: path == messagesPath ? scopedMessageOverrides : scopedResponseOverrides);
        prepare?.Invoke(path, payload);
        return payload;
    }

    private IReadOnlyDictionary<string, string> RequestHeaders(string path, IReadOnlyDictionary<string, string> headers)
        => path == messagesPath && fixedAnthropicVersion ? headers.Where(entry =>
            !entry.Key.Equals("anthropic-version", StringComparison.OrdinalIgnoreCase)).ToDictionary() : headers;

    private Action<HttpRequestHeaders> Auth(string path, IReadOnlyDictionary<string, string> headers)
    {
        var authenticate = Auth();
        if (path != messagesPath) return authenticate;
        return outbound =>
        {
            authenticate(outbound);
            if ((messagesApiKeyHeader || messagesApiKeyOnly) && outbound.Authorization?.Parameter is { } key)
                outbound.Add("x-api-key", key);
            if (messagesApiKeyOnly) outbound.Authorization = null;
            if (defaultAnthropicVersion is not null
                && (fixedAnthropicVersion || !headers.Keys.Any(name => name.Equals("anthropic-version", StringComparison.OrdinalIgnoreCase))))
                outbound.Add("anthropic-version", defaultAnthropicVersion);
        };
    }

    protected HttpClient CreateClient(string? name = null) => clients.CreateClient(name ?? id);

    protected virtual Action<HttpRequestHeaders> Auth()
    {
        var key = allowAnonymous ? ConfiguredApiKey() : MediaHttp.RequiredKey(credentials, id);
        if (string.IsNullOrWhiteSpace(key)) return _ => { };
        return headers => headers.Authorization = new("Bearer", key);
    }

    protected string? ConfiguredApiKey() => credentials.GetApiKey(id);
}
