using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class CozeRegistration
{
    public static IServiceCollection AddCoze(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, CozeProvider.Id, "https://api.coze.com/");
        return services.AddProvider<CozeProvider>(CozeProvider.Id);
    }
}

internal sealed class CozeProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IChatCompletionsProvider, INativeChatOptionsProvider, IModelListingProvider
{
    internal const string Id = "coze";
    private const int PageSize = 20;
    private const int EventMetadataLimit = 1024 * 1024;
    private static readonly HashSet<string> ChatControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "messages", "input", "bot_id", "additional_messages", "stream" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await foreach (var workspace in Pages(page => $"v1/workspaces?page_size={PageSize}&page_num={page}", "workspaces", "total_count"))
        {
            if (Identifier(workspace, "id") is not { } workspaceId || !ValidSegment(workspaceId)) continue;
            var path = $"v1/bots?workspace_id={Uri.EscapeDataString(workspaceId)}&page_size={PageSize}&publish_status=published_online";
            await foreach (var bot in Pages(page => $"{path}&page_index={page}", "items", "total"))
            {
                if (Identifier(bot, "id") is not { } botId || !ValidSegment(botId) || !seen.Add($"{workspaceId}/{botId}")) continue;
                yield return new Model { Id = $"{workspaceId}/{botId}", Name = String(bot, "name") ?? botId,
                    Description = String(bot, "description"), Type = "language", OwnedBy = Id, Tags = ["agent"] };
            }
        }

        async IAsyncEnumerable<JsonElement> Pages(Func<int, string> path, string items, string total)
        {
            for (var page = 1; page <= 1000; page++)
            {
                var root = await NativeHttp.GetAsync<JsonElement>(client, path(page), NativeHttp.Bearer(key), ct);
                if (Number(root, "code") is not (null or 0)) throw Failure(root, key);
                var data = Property(root, "data");
                var rows = Property(data, items);
                if (rows.ValueKind != JsonValueKind.Array) throw new JsonException("Missing Coze catalog items.");
                foreach (var row in rows.EnumerateArray()) yield return row;
                if (rows.GetArrayLength() < PageSize || Number(data, total) is { } count && page * PageSize >= count) yield break;
            }
            throw new JsonException("Coze catalog pagination limit exceeded.");
        }
    }

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var text = new StringBuilder();
        ChatCompletionUsage? usage = null;
        ChatCompletionUpdate? last = null;
        await foreach (var chunk in StreamChatAsync(request, headers, ct))
        {
            last = chunk;
            usage = chunk.Usage ?? usage;
            foreach (var choice in chunk.Choices) text.Append(choice.Delta.Content);
        }
        return new ChatCompletion
        {
            Id = last!.Id, Created = last.Created, Model = request.Model, Usage = usage,
            Choices = [new() { Index = 0, FinishReason = "stop", Message = new() { Role = "assistant", Content = text.ToString() } }],
            AdditionalProperties = last.AdditionalProperties
        };
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions options, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (options.Model.Split('/') is not [var workspace, var bot] || !ValidSegment(workspace) || !ValidSegment(bot))
            throw new ProviderRequestException("Coze model IDs must be coze/{workspace_id}/{bot_id}.");
        var key = RequiredKey(credentials, Id);
        var native = NativeMediaOptions.Read(Id, options.AdditionalProperties, ChatControls);
        var conversation = TakeString("conversation_id");
        var user = TakeString("user_id");
        NativeMediaOptions.Set(native, "bot_id", bot);
        NativeMediaOptions.Set(native, "user_id", string.IsNullOrWhiteSpace(user) ? Guid.NewGuid().ToString("N") : user);
        NativeMediaOptions.Set(native, "additional_messages", options.Messages.Select(Message).ToArray());
        NativeMediaOptions.Set(native, "stream", true);

        var path = string.IsNullOrWhiteSpace(conversation) ? "v3/chat" : $"v3/chat?conversation_id={Uri.EscapeDataString(conversation)}";
        using var client = clients.CreateClient(Id);
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(native, options: Json) };
        NativeHttp.Bearer(key)(request.Headers);
        request.Headers.Accept.ParseAdd("text/event-stream");
        NativeHttp.ApplyHeaders(request, headers);
        using var response = await NativeHttp.SendAsync(client, request, ct);
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream")
        {
            if (response.Content.Headers.ContentType?.MediaType == "application/json")
                throw Failure(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
            throw new HttpRequestException("Expected a Coze event stream.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var id = $"chatcmpl-coze-{Guid.NewGuid():N}";
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var completed = false;
        var messageIds = new HashSet<string>(StringComparer.Ordinal);
        // Bridged protocols carry terminal metadata but do not necessarily replay each native chunk.
        var rawEvents = new List<object>();
        var remainingMetadata = EventMetadataLimit;
        var truncated = false;
        await foreach (var frame in SseParser.Create(stream).EnumerateAsync(ct))
        {
            var name = frame.EventType;
            if (name == "done" || frame.Data == "[DONE]") break;
            JsonElement data;
            try { data = JsonSerializer.Deserialize<JsonElement>(frame.Data, Json); }
            catch (JsonException) when (name == "error") { data = JsonSerializer.SerializeToElement(frame.Data, Json); }

            if (name is "error" or "conversation.chat.failed") throw Failure(data, key);
            if (name == "conversation.chat.requires_action")
                throw new ProviderRequestException("Coze requires native tool output submission, which is not supported.", 422);

            if (name.StartsWith("conversation.chat.", StringComparison.Ordinal))
            {
                id = Identifier(data, "id") ?? id;
                created = Number(data, "created_at") ?? created;
            }
            else if (name.StartsWith("conversation.message.", StringComparison.Ordinal)) id = Identifier(data, "chat_id") ?? id;

            var raw = NativeMediaOptions.SafeResult(data, key);
            var eventSize = raw.GetRawText().Length + name.Length + 32;
            if (!truncated && eventSize <= remainingMetadata)
            {
                rawEvents.Add(new { @event = name, data = raw });
                remainingMetadata -= eventSize;
            }
            else truncated = true;
            var chunk = new ChatCompletionUpdate
            {
                Id = id, Created = created, Model = options.Model,
                AdditionalProperties = new() { ["coze_event"] = raw,
                    ["coze_event_type"] = JsonSerializer.SerializeToElement(name, Json) }
            };
            if (name is "conversation.message.delta" or "conversation.message.completed"
                && String(data, "role") == "assistant" && String(data, "type") == "answer" && String(data, "content_type") == "text"
                && String(data, "content") is { Length: > 0 } content)
            {
                var messageId = Identifier(data, "id") ?? "";
                if (messageIds.Add(messageId) || name == "conversation.message.delta")
                    chunk.Choices = [new() { Index = 0, Delta = new() { Role = "assistant", Content = content } }];
            }
            if (name == "conversation.chat.completed")
            {
                completed = true;
                chunk.Usage = Usage(Property(data, "usage"));
            }
            yield return chunk;
        }
        if (!completed) throw new IOException("Coze SSE stream ended before the chat completed.");
        var metadata = new Dictionary<string, JsonElement> { ["coze_events"] = JsonSerializer.SerializeToElement(rawEvents, Json) };
        if (truncated) metadata["coze_events_truncated"] = JsonSerializer.SerializeToElement(true, Json);
        yield return new ChatCompletionUpdate { Id = id, Model = options.Model, Created = created,
            Choices = [new() { Index = 0, Delta = new(), FinishReason = "stop" }], AdditionalProperties = metadata };

        string? TakeString(string name)
        {
            var keys = native.Keys.Where(key => key.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
            var value = native.GetValueOrDefault(name, keys.Length == 0 ? default : native[keys[^1]]);
            foreach (var key in keys) native.Remove(key);
            return value.ValueKind switch
            {
                JsonValueKind.Null or JsonValueKind.Undefined => null,
                JsonValueKind.String => value.GetString(),
                _ => throw new ProviderRequestException($"Coze option '{name}' must be a string.")
            };
        }
    }

    private static object Message(ChatMessage message)
    {
        var role = message.Role?.ToLowerInvariant();
        if (role is not ("user" or "assistant"))
            throw new ProviderRequestException("Coze accepts only user and assistant text; configure instructions on the bot.", 422);
        var content = JsonSerializer.SerializeToElement(message.Content, Json);
        string? text = content.ValueKind switch
        {
            JsonValueKind.String => content.GetString(),
            JsonValueKind.Null => null,
            JsonValueKind.Array when content.EnumerateArray().All(part => String(part, "type") == "text")
                => string.Concat(content.EnumerateArray().Select(part => String(part, "text"))),
            _ => throw new ProviderRequestException("Coze accepts only text messages.", 422)
        };
        return new { role, content = text, content_type = "text", type = role == "user" ? "question" : "answer" };
    }

    private static ChatCompletionUsage? Usage(JsonElement data)
    {
        var input = Count("input_count");
        var output = Count("output_count");
        var total = Count("token_count");
        return input is null && output is null && total is null ? null : new()
        {
            PromptTokens = input ?? 0, CompletionTokens = output ?? 0,
            TotalTokens = total ?? (int)Math.Min(int.MaxValue, (long)(input ?? 0) + (output ?? 0))
        };

        int? Count(string name) => Number(data, name) is >= 0 and <= int.MaxValue and var count ? (int)count : null;
    }

    private static bool ValidSegment(string id) => !string.IsNullOrWhiteSpace(id) && !id.Contains('/');
    private static string? Identifier(JsonElement data, string field) => Property(data, field) switch
    {
        { ValueKind: JsonValueKind.String } value => value.GetString(),
        { ValueKind: JsonValueKind.Number } value => value.GetRawText(),
        _ => null
    };
    private static long? Number(JsonElement data, string field)
        => Property(data, field) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var number) ? number : null;

    private static HttpRequestException Failure(JsonElement data, string key)
    {
        var message = String(Property(data, "last_error"), "msg") ?? String(data, "msg")
            ?? (data.ValueKind == JsonValueKind.String ? data.GetString() : null);
        return new HttpRequestException(message is not null && ProviderErrorText.Sanitize(message, [key]) is { } safe
            ? $"Coze: {safe}" : "Coze returned an error event.");
    }
}
