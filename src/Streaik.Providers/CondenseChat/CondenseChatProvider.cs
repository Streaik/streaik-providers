using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;

namespace Streaik.Providers;

public static class CondenseChatRegistration
{
    public static IServiceCollection AddCondenseChat(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, CondenseChatProvider.Id, "https://api.condense.chat/");
        return services.AddProvider<CondenseChatProvider>(CondenseChatProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

// Each model family has its own native wire and credential; the gateway bridges other protocols.
internal sealed partial class CondenseChatProvider(IHttpClientFactory clients, IProviderCredentials credentials, IServiceProvider services)
    : IModelListingProvider, IChatCompletionsProvider, IResponsesProvider, IMessagesProvider, INativeChatOptionsProvider
{
    public const string Id = "condensechat";

    public static bool IsAnthropicModel(string model) => model.StartsWith("anthropic/", StringComparison.Ordinal);

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        foreach (var family in new[] { "openai", "anthropic" })
        {
            if (string.IsNullOrWhiteSpace(credentials.GetApiKey(family))
                || services.GetKeyedService<IModelListingProvider>(family) is not { } listing) continue;
            await foreach (var model in listing.ListModelsAsync(ct).WithCancellation(ct))
            {
                if (string.IsNullOrWhiteSpace(model.Id) || !IsLanguage(family, model)) continue;
                yield return new Model { Id = $"{family}/{model.Id}", Name = model.Name ?? model.Id, OwnedBy = model.OwnedBy,
                    Created = model.Created, ContextWindow = model.ContextWindow, MaxTokens = model.MaxTokens,
                    Description = model.Description, Type = "language" };
            }
        }
    }

    private static bool IsLanguage(string family, Model model)
        => model.Tags?.Contains("agent") != true && (model.Type?.Trim().ToLowerInvariant() switch
        {
            "language" or "chat" or "text" or "llm" => true,
            null or "" or "model" when family == "anthropic" => model.Id.StartsWith("claude-", StringComparison.Ordinal),
            null or "" or "model" => OpenAiChatFamily().IsMatch(model.Id) && !OpenAiNonChatVariant().IsMatch(model.Id),
            _ => false
        });

    [GeneratedRegex(@"^(?:gpt-(?:3\.5|4o|[4-9](?:\.\d+)?)|o[1-9])(?:-|$)")]
    private static partial Regex OpenAiChatFamily();

    [GeneratedRegex(@"-(?:transcribe|tts|audio|realtime|image|moderation|embedding|chatgpt-image|pro-video)(?:-|$)")]
    private static partial Regex OpenAiNonChatVariant();

    public Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => Post<ChatCompletionOptions, ChatCompletion>("openai", "chat/completions", request.Model, request, headers, JsonSerializerOptions.Web, ct);

    public IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => Stream<ChatCompletionOptions, ChatCompletionUpdate>("openai", "chat/completions", request.Model, request, headers, JsonSerializerOptions.Web, _ => false, ct);

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => Post<ResponseRequest, ResponseResult>("openai", "responses", request.Model, request, headers, ResponseJson.Default, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => Stream<ResponseRequest, ResponseStreamPart>("openai", "responses", request.Model, request, headers, ResponseJson.Default,
            part => part.Type is "response.completed" or "response.failed" or "response.incomplete" or "error", ct);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => Post<MessagesRequest, MessagesResponse>("anthropic", "messages", request.Model, request, headers, MessagesJson.Default, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => Stream<MessagesRequest, MessageStreamPart>("anthropic", "messages", request.Model, request, headers, MessagesJson.Default,
            part => part.Type is "message_stop" or "error", ct);

    private async Task<TResult> Post<TRequest, TResult>(string family, string endpoint, string? model, TRequest request,
        IReadOnlyDictionary<string, string> headers, JsonSerializerOptions json, CancellationToken ct)
    {
        var body = Body(family, model, request, json, false);
        using var client = clients.CreateClient(Id);
        return await NativeHttp.PostAsync<Dictionary<string, JsonElement>, TResult>(client, $"{family}/v1/{endpoint}", body,
            Auth(family, headers), SelectHeaders(family, headers), json, ct);
    }

    private async IAsyncEnumerable<TEvent> Stream<TRequest, TEvent>(string family, string endpoint, string? model, TRequest request,
        IReadOnlyDictionary<string, string> headers, JsonSerializerOptions json, Func<TEvent, bool> terminal, [EnumeratorCancellation] CancellationToken ct)
    {
        var body = Body(family, model, request, json, true);
        using var client = clients.CreateClient(Id);
        await foreach (var part in NativeHttp.StreamAsync<Dictionary<string, JsonElement>, TEvent>(client, $"{family}/v1/{endpoint}", body,
            Auth(family, headers), SelectHeaders(family, headers), json, terminal, ct)) yield return part;
    }

    private static Dictionary<string, JsonElement> Body<T>(string family, string? model, T request, JsonSerializerOptions json, bool stream)
    {
        if (model is null || !model.StartsWith(family + "/", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(model[(family.Length + 1)..]))
            throw new ProviderRequestException($"CondenseChat requires a {family}/model for this route.", 422);
        var body = NativeOptionsPayload.Build(request, Id, json, stream);
        body["model"] = JsonSerializer.SerializeToElement(model[(family.Length + 1)..]);
        return body;
    }

    private Action<HttpRequestHeaders> Auth(string family, IReadOnlyDictionary<string, string> headers)
    {
        var proxyKey = MediaHttp.RequiredKey(credentials, Id);
        var upstreamKey = MediaHttp.RequiredKey(credentials, family);
        return outbound =>
        {
            outbound.Add("X-Condense-Auth-Token", proxyKey);
            if (family == "openai") outbound.Authorization = new("Bearer", upstreamKey);
            else
            {
                outbound.Add("x-api-key", upstreamKey);
                if (!headers.Keys.Contains("anthropic-version", StringComparer.OrdinalIgnoreCase))
                    outbound.Add("anthropic-version", "2023-06-01");
            }
        };
    }

    private static Dictionary<string, string> SelectHeaders(string family, IReadOnlyDictionary<string, string> headers)
        => headers.Where(pair => !ProviderErrorText.IsCredentialHeader(pair.Key)
            && (family == "anthropic" || !pair.Key.StartsWith("anthropic-", StringComparison.OrdinalIgnoreCase))
            && (family == "openai" || !pair.Key.StartsWith("OpenAI-", StringComparison.OrdinalIgnoreCase)))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
}
