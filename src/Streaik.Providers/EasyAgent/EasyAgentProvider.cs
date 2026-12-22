using System.Globalization;
using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.EasyAgent;

public static class EasyAgentRegistration
{
    public static IServiceCollection AddEasyAgent(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, EasyAgentProvider.Id, (_, client) =>
        {
            client.BaseAddress = new Uri("https://backend.easyagentforyou.com/easyagent/api/v1/");
            client.Timeout = TimeSpan.FromSeconds(610);
        });
        return services.AddProvider<EasyAgentProvider>(EasyAgentProvider.Id);
    }
}

internal sealed class EasyAgentProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "easyagent";
    internal const string SessionTool = "easyagent_conversation";
    internal const string ReceiptPrefix = "easyagent-conversation-";
    private const int PageSize = 50;
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase) { "agent_id", "model", "stream" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var seen = new HashSet<long>();
        for (var offset = 0; ;)
        {
            var page = await NativeHttp.GetAsync<JsonElement>(client, FormattableString.Invariant($"agents?limit={PageSize}&offset={offset}"),
                headers => headers.Add("X-API-Key", key), ct);
            var data = Property(page, "data");
            if (data.ValueKind != JsonValueKind.Array) throw new JsonException("Invalid EasyAgent agent catalog.");
            foreach (var row in data.EnumerateArray())
            {
                if (String(row, "status") != "active" || Number(row, "id") is not (> 0 and var agent) || !seen.Add(agent)) continue;
                var model = agent.ToString(CultureInfo.InvariantCulture);
                yield return new() { Id = model, Name = String(row, "name") ?? model, OwnedBy = Id, Type = "language",
                    Tags = ["agent"], Created = ProviderModelJson.ReadCreated(row) };
            }
            if (Property(page, "has_more").ValueKind != JsonValueKind.True) yield break;
            var count = data.GetArrayLength();
            if (count == 0 || count > int.MaxValue - offset || Number(page, "offset") != offset)
                throw new JsonException("Invalid EasyAgent catalog pagination.");
            offset += count;
        }
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var turn = ReadTurn(request);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var response = await SendAsync(client, turn, key, stream: false, ct);
        var raw = Safe(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
        var wire = new AgentResponses(turn.Model, Id, RequiredString(raw, "id"), ProviderModelJson.ReadCreated(raw));
        var (text, conversation) = Completed(raw, turn);
        wire.Add(wire.Message(text));
        if (conversation is not null) wire.Add(Receipt(turn, conversation));
        return wire.Complete(raw, Usage(raw));
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var turn = ReadTurn(request);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var response = await SendAsync(client, turn, key, stream: true, ct);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        AgentResponses? wire = null;
        string? responseId = null;
        var textIndex = -1;
        var preview = new StringBuilder();
        var visible = "";
        var tools = new List<(string Name, int Index, string Id)>();

        await foreach (var frame in SseParser.Create(stream).EnumerateAsync(ct))
        {
            if (string.IsNullOrWhiteSpace(frame.Data)) continue;
            if (frame.Data == "[DONE]") break;
            using var document = JsonDocument.Parse(frame.Data);
            var raw = document.RootElement;
            if (frame.EventType == "response.created")
            {
                if (wire is not null || RequiredAgent(raw) != turn.Agent) throw new JsonException("Invalid EasyAgent start event.");
                var start = Safe(raw, key);
                responseId = RequiredString(start, "id");
                wire = new AgentResponses(turn.Model, Id, responseId, ProviderModelJson.ReadCreated(start));
                yield return wire.Created();
                continue;
            }
            if (frame.EventType == "error")
            {
                var failure = Safe(raw, key);
                var error = Property(failure, "error");
                wire ??= new AgentResponses(turn.Model, Id);
                var result = wire.Result("failed", failure);
                result.Error = new() { Code = String(error, "code") ?? "easyagent_turn_failed",
                    Message = String(error, "message") ?? "EasyAgent did not complete the run." };
                yield return wire.Failed(result);
                yield break;
            }
            if (wire is null) throw new JsonException("EasyAgent did not start the response stream.");
            switch (frame.EventType)
            {
                case "response.output_text.delta":
                    preview.Append(String(raw, "delta") ?? throw new JsonException("Invalid EasyAgent text delta."));
                    var next = AgentWireMetadata.VisibleText(preview.ToString(), key);
                    if (next.Length == visible.Length) break;
                    if (textIndex < 0)
                    {
                        textIndex = wire.NextIndex;
                        foreach (var part in wire.StartText()) yield return part;
                    }
                    yield return wire.TextDelta(textIndex, next[visible.Length..]);
                    visible = next;
                    break;
                case "response.tool_call.started":
                    var name = RequiredString(Safe(raw, key), "tool");
                    var id = $"easyagent-tool-{Guid.NewGuid():N}";
                    tools.Add((name, wire.NextIndex, id));
                    yield return wire.StartTool(new() { Id = id, Name = name, ServerLabel = Id, Arguments = "{}", Status = "in_progress" });
                    break;
                case "response.tool_call.completed":
                    var tool = Safe(raw, key);
                    var toolName = RequiredString(tool, "tool");
                    var match = tools.FindIndex(item => item.Name == toolName);
                    if (match >= 0)
                    {
                        var active = tools[match];
                        tools.RemoveAt(match);
                        yield return wire.EndTool(active.Index, AgentWireMetadata.Activity(Id, active.Id, toolName, tool));
                    }
                    else
                        foreach (var part in wire.Tool(AgentWireMetadata.Activity(Id, $"easyagent-tool-{Guid.NewGuid():N}", toolName, tool))) yield return part;
                    break;
                case "response.completed":
                    var final = Safe(raw, key);
                    if (String(final, "id") != responseId) throw new JsonException("Mismatched EasyAgent response ID.");
                    var (text, conversation) = Completed(final, turn);
                    if (textIndex < 0)
                        foreach (var part in wire.Text(text)) yield return part;
                    else
                    {
                        // Deltas are a preview. Append only an unseen suffix; terminal items always contain the authoritative text.
                        if (text.Length > visible.Length && text.StartsWith(visible, StringComparison.Ordinal))
                            yield return wire.TextDelta(textIndex, text[visible.Length..]);
                        foreach (var part in wire.EndText(textIndex, text)) yield return part;
                    }
                    if (conversation is not null)
                        foreach (var part in wire.Tool(Receipt(turn, conversation))) yield return part;
                    yield return wire.Finished(final, Usage(final));
                    yield break;
            }
        }

        wire ??= new AgentResponses(turn.Model, Id);
        yield return wire.Failed(new { response_id = responseId }, "The EasyAgent stream ended before completion.");
    }

    private static Turn ReadTurn(ResponseRequest request)
    {
        if (!long.TryParse(request.Model, NumberStyles.None, CultureInfo.InvariantCulture, out var agent) || agent <= 0
            || request.Model != agent.ToString(CultureInfo.InvariantCulture))
            throw new ProviderRequestException("Use an EasyAgent model whose ID is a positive integer.");
        var choice = request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } option ? option.GetString() : request.ToolChoice as string;
        if (request.Tools?.Count > 0 || request.ToolChoice is not null && choice != "auto" || request.Text is not null)
            throw new ProviderRequestException("EasyAgent uses its configured tools and returns text.", 422);
        if (request.PreviousResponseId is not null)
            throw new ProviderRequestException("Continue EasyAgent using its conversation receipt or native conversation_id.", 422);

        var native = AgentWireMetadata.ScopedOptions(request, Id, Controls);
        var receipt = AgentWireMetadata.Receipt(request, Id, SessionTool, ReceiptPrefix, "conversation_id");
        var saved = String(receipt, "conversation_id");
        if (saved is not null && Number(receipt, "agent_id") != agent)
            throw new ProviderRequestException("The EasyAgent conversation belongs to a different agent.", 422);
        if (native.TryGetValue("conversation_id", out var configured) && configured.ValueKind != JsonValueKind.String)
            throw new ProviderRequestException("EasyAgent conversation_id must be a string.");
        var conversation = configured.ValueKind == JsonValueKind.String ? configured.GetString() : saved;
        if (conversation is not null && (!ValidConversation(conversation) || saved is not null && conversation != saved))
            throw new ProviderRequestException("Invalid or conflicting EasyAgent conversation ID.");
        var store = native.GetValueOrDefault("store").ValueKind switch
        {
            JsonValueKind.Undefined or JsonValueKind.True => true,
            JsonValueKind.False when conversation is null => false,
            _ => throw new ProviderRequestException("EasyAgent store must be a boolean and cannot be disabled when continuing a conversation.")
        };

        var images = new List<object>();
        string? input = request.Input?.Text;
        if (request.Input?.Items is { } items)
        {
            if (items.LastOrDefault() is not ResponseInputMessage { Role: ResponseRole.User } message)
                throw new ProviderRequestException("EasyAgent requires a new user turn.");
            var text = new List<string>();
            foreach (var part in message.Content.Parts ?? [])
                switch (part)
                {
                    case InputTextPart value: text.Add(value.Text); break;
                    case InputImagePart { FileId: null, ImageUrl: { } image }: images.Add(Image(image)); break;
                    default: throw new ProviderRequestException("EasyAgent accepts text and inline or HTTPS images.", 422);
                }
            input = message.Content.Text ?? string.Join('\n', text);
        }
        input = StringOption(native, "input") ?? StringOption(native, "message") ?? input;
        if (string.IsNullOrWhiteSpace(input) || input.EnumerateRunes().Count() > 32000)
            throw new ProviderRequestException("EasyAgent requires a nonempty prompt of at most 32,000 characters.");
        if (native.TryGetValue("images", out var configuredImages))
        {
            if (images.Count != 0 || configuredImages.ValueKind != JsonValueKind.Array)
                throw new ProviderRequestException("Provide EasyAgent images either as native options or as user attachments.", 422);
            images.AddRange(configuredImages.EnumerateArray().Select(image => (object)image));
        }
        if (images.Count > 4) throw new ProviderRequestException("EasyAgent accepts up to four images.", 422);
        return new(request.Model!, agent, input, store, conversation, images);
    }

    private static object Image(string value)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0)
            return new { url = value }; // EasyAgent fetches and validates the URL, never the Gateway.
        const int maxBytes = 5 * 1024 * 1024;
        if (!value.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || value.Length > (maxBytes + 2L) / 3 * 4 + 128)
            throw new ProviderRequestException("EasyAgent requires a supported inline image or an HTTPS URL.", 422);
        var image = EmbeddedAttachment.FromDataUrl(value, null);
        if (image.Bytes.Length > maxBytes || image.MediaType is not ("image/png" or "image/jpeg" or "image/webp" or "image/gif"))
            throw new ProviderRequestException("EasyAgent images must be PNG, JPEG, WebP or GIF of at most 5 MB.", 422);
        return new { data = Convert.ToBase64String(image.Bytes), media_type = image.MediaType };
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, Turn turn, string key, bool stream, CancellationToken ct)
    {
        var body = new Dictionary<string, object> { ["agent_id"] = turn.Agent, ["input"] = turn.Input, ["stream"] = stream, ["store"] = turn.Store };
        if (turn.Conversation is not null) body["conversation_id"] = turn.Conversation;
        if (turn.Images.Count != 0) body["images"] = turn.Images;
        using var message = new HttpRequestMessage(HttpMethod.Post, "responses") { Content = JsonContent.Create(body, options: Json) };
        message.Headers.Add("X-API-Key", key);
        message.Headers.Accept.ParseAdd(stream ? "text/event-stream" : "application/json");
        return await NativeHttp.SendAsync(client, message, ct);
    }

    private static (string Text, string? Conversation) Completed(JsonElement raw, Turn turn)
    {
        if (String(raw, "status") != "completed" || Number(raw, "agent_id") is { } agent && agent != turn.Agent)
            throw new JsonException("Invalid EasyAgent completion.");
        var conversation = String(raw, "conversation_id") ?? turn.Conversation;
        if (turn.Store && conversation is null || conversation is not null && (!ValidConversation(conversation)
            || turn.Conversation is not null && conversation != turn.Conversation))
            throw new JsonException("EasyAgent returned an invalid conversation ID.");
        return (String(raw, "output_text") ?? throw new JsonException("EasyAgent did not return output_text."), conversation);
    }

    private static ResponseMcpCallItem Receipt(Turn turn, string conversation)
        => AgentWireMetadata.Activity(Id, ReceiptPrefix + Guid.NewGuid().ToString("N"), SessionTool,
            JsonSerializer.SerializeToElement(new { agent_id = turn.Agent, conversation_id = conversation }, Json));

    private static bool ValidConversation(string id) => id.Length is >= 6 and <= 120
        && id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-')
        && !new[] { "alwaysmine_", "agent_", "chat_", "wa_", "embed_" }.Any(prefix => id.StartsWith(prefix, StringComparison.Ordinal));

    private static string? StringOption(Dictionary<string, JsonElement> native, string field)
        => !native.TryGetValue(field, out var value) ? null : value.ValueKind == JsonValueKind.String ? value.GetString()
            : throw new ProviderRequestException($"EasyAgent {field} must be a string.");

    private static long? Number(JsonElement raw, string field)
        => Property(raw, field) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var number) ? number : null;
    private static long RequiredAgent(JsonElement raw) => Number(raw, "agent_id") ?? throw new JsonException("EasyAgent did not return an agent ID.");
    private static string RequiredString(JsonElement raw, string field) => String(raw, field) is { Length: > 0 } value ? value
        : throw new JsonException($"EasyAgent did not return {field}.");
    private static JsonElement Safe(JsonElement raw, string key) => AgentWireMetadata.Safe(NativeMediaOptions.SafeResult(raw, key));
    private static ResponseUsage? Usage(JsonElement raw) => Property(raw, "usage") is { ValueKind: JsonValueKind.Object } usage
        ? usage.Deserialize<ResponseUsage>(ResponseJson.Default) : null;

    private sealed record Turn(string Model, long Agent, string Input, bool Store, string? Conversation, List<object> Images);
}
