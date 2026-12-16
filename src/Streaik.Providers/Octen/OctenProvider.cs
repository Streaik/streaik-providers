using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Octen;

public static class OctenRegistration
{
    public static IServiceCollection AddOcten(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, OctenProvider.Id, "https://api.octen.ai/");
        PublicMediaDelivery.AddClient(services, OctenProvider.Assets);
        return services.AddProvider<OctenProvider>(OctenProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class OctenProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id, "v1/"), INativeChatOptionsProvider, IMessagesProvider
{
    internal const string Id = "octen";
    internal const string Assets = "octen-assets";
    private const string GroundedImage = "grounded/image";
    private const string GroundedVideo = "grounded/video";

    private static readonly string[] ChatModels =
    [
        "openai/gpt-6.3-astra", "openai/gpt-6.2-astra", "openai/gpt-6.2-sol", "openai/gpt-6.1-sol", "openai/gpt-6.1-terra",
        "openai/gpt-6-astra", "openai/gpt-5.6-sol", "openai/gpt-5.6-terra", "openai/gpt-5.6-luna", "openai/gpt-5.4",
        "anthropic/claude-fable-5.2", "anthropic/claude-opus-5.5", "anthropic/claude-opus-5", "anthropic/claude-sonnet-5.5",
        "anthropic/claude-sonnet-5", "anthropic/claude-haiku-5.5", "google/gemini-4-argon", "google/gemini-4-hydrogen",
        "google/gemini-3.8-flash", "google/gemini-3.5-flash", "google/gemini-3.5-flash-lite", "google/gemini-3.1-pro-preview",
        "google/gemini-3.1-flash-lite", "google/gemini-3-flash-preview", "moonshotai/kimi-k3.1-pro", "moonshotai/kimi-k3",
        "minimax/minimax-m3.1-flash", "minimax/minimax-m3", "qwen/qwen3.6-plus", "deepseek/deepseek-v4.1-flash-1017",
        "deepseek/deepseek-v4-pro-0813", "deepseek/deepseek-v4-pro", "deepseek/deepseek-v4-flash-0731"
    ];

    private static readonly string[] ImageModels =
    [
        "openai/gpt-image-2.6-flare", "openai/gpt-image-2.6-sunburst", "openai/gpt-image-2.5-flare", "openai/gpt-image-2.5-sunburst",
        "openai/gpt-image-2", "google/gemini-3-pro-image", "google/gemini-3.1-flash-image", GroundedImage
    ];

    private static readonly string[] VideoModels =
    [
        "minimax/minimax-h3", "bytedance/seedance-2.5", "bytedance/seedance-2.5-flash", "google/veo-3.1", "google/veo-3.1-fast",
        "google/veo-3.1-lite", "alibaba/wan-3.0", "alibaba/wan-3.0-prime", "tencent/vega-video-1.5-lite",
        "tencent/vega-video-1.5-pro", "sand-ai/magi-2", GroundedVideo
    ];

    private static readonly Dictionary<string, int> EmbeddingDimensions = new(StringComparer.Ordinal)
    {
        ["octen-embedding-0.6b"] = 1024, ["octen-embedding-4b"] = 2560, ["octen-embedding-8b"] = 4096,
        ["octen-vl-embedding"] = 2048, ["octen-vl-embedding-large"] = 4096
    };

    private static readonly string[] AgentModels =
        ["answer", "agent/auto", "agent/low", "agent/medium", "agent/high", "research/lite", "research/standard", "research/pro", "research/pro-visual"];

    private static readonly HashSet<string> NativeChatFields = new(StringComparer.Ordinal)
        { "tools", "tool_choice", "reasoning", "response_format", "prompt_cache_key", "prompt_cache_retention", "max_tokens" };

    internal static bool IsOperation(string model) => AgentModels.Contains(model, StringComparer.Ordinal);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        foreach (var (type, models) in new (string, IEnumerable<string>)[]
        {
            ("language", ChatModels), ("language", AgentModels), ("embedding", EmbeddingDimensions.Keys),
            ("image", ImageModels), ("video", VideoModels)
        })
            foreach (var model in models)
            {
                ct.ThrowIfCancellationRequested();
                yield return new() { Id = model, Name = model, OwnedBy = "Octen", Type = type, Tags = IsOperation(model) ? ["agent"] : null };
            }
        await Task.CompletedTask;
    }

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.PostAsync<Dictionary<string, JsonElement>, ChatCompletion>(client, ChatEndpointPath,
            ChatBody(request, Json, false), ChatAuth(), headers, Json, ct);
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        await foreach (var part in NativeHttp.StreamAsync<Dictionary<string, JsonElement>, ChatCompletionUpdate>(client, ChatEndpointPath,
            ChatBody(request, Json, true), ChatAuth(), headers, Json, part => part.AdditionalProperties?.ContainsKey("error") == true, ct))
            yield return part;
    }

    public async Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.PostAsync<Dictionary<string, JsonElement>, MessagesResponse>(client, "v1/messages",
            ChatBody(request, MessagesJson.Default, false), MessagesAuth(headers), headers, MessagesJson.Default, ct);
    }

    public async IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        await foreach (var part in NativeHttp.StreamAsync<Dictionary<string, JsonElement>, MessageStreamPart>(client, "v1/messages",
            ChatBody(request, MessagesJson.Default, true), MessagesAuth(headers), headers, MessagesJson.Default,
            part => part.Type is "message_stop" or "error", ct)) yield return part;
    }

    private Action<HttpRequestHeaders> MessagesAuth(IReadOnlyDictionary<string, string> headers)
    {
        var bearer = ChatAuth();
        return outbound =>
        {
            bearer(outbound);
            if (!headers.Keys.Any(name => name.Equals("anthropic-version", StringComparison.OrdinalIgnoreCase)))
                outbound.Add("anthropic-version", "2023-06-01");
        };
    }

    private static Dictionary<string, JsonElement> ChatBody<T>(T request, JsonSerializerOptions json, bool stream)
    {
        var body = NativeOptionsPayload.Build(request, Id, json, stream, mediaOptions: true, scopedOverrides: NativeChatFields);
        // The native stream sends a final usage frame without requiring OpenAI's stream_options.
        body.Remove("stream_options");
        if (request is MessagesRequest && body.GetValueOrDefault("max_tokens").ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            body["max_tokens"] = Element(4096);
        if (request is ChatCompletionOptions chat)
        {
            // This is an Octen reference, not a Streaik-managed response ID.
            var options = NativeMediaOptions.Read(Id, chat.AdditionalProperties, EmptyOptions);
            if (options.TryGetValue("previous_response_id", out var previous)) body["previous_response_id"] = previous;
        }
        var typedTools = request switch
        {
            ChatCompletionOptions { Tools: { } chatTools } => JsonSerializer.SerializeToElement(chatTools, json),
            MessagesRequest { Tools: { } messageTools } => JsonSerializer.SerializeToElement(messageTools, json),
            _ => default
        };
        var nativeTools = body.GetValueOrDefault("tools");
        if (typedTools.ValueKind == JsonValueKind.Array && nativeTools.ValueKind == JsonValueKind.Array && !JsonElement.DeepEquals(typedTools, nativeTools))
            body["tools"] = Element(typedTools.EnumerateArray().Concat(nativeTools.EnumerateArray())
                .DistinctBy(tool => String(Property(tool, "function"), "name") ?? String(tool, "name") ?? String(tool, "type") ?? tool.GetRawText()));
        return body;
    }

    private static readonly HashSet<string> EmptyOptions = new(StringComparer.Ordinal);
    private static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value, Json);
    private static JsonElement Safe(JsonElement value, string key) => NativeMediaOptions.SafeResult(value, key);

    private static void CheckNativeError(JsonElement body, string key)
    {
        if (Property(body, "code") is { ValueKind: JsonValueKind.Number } code && code.TryGetInt32(out var status) && status != 0)
            throw new ProviderRequestException(ProviderErrorText.Sanitize(String(body, "msg"), [key]) ?? "Octen request failed.",
                status is 400 or 401 or 403 or 404 or 413 or 415 or 429 ? status : 502);
    }
}
