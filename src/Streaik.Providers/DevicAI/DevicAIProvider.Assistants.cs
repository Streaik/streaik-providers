using System.Text;
using System.Text.Json;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.DevicAI;

internal sealed partial class DevicAIProvider
{
    private async IAsyncEnumerable<ResponseStreamPart> AssistantAsync(Turn turn, ResponseRequest request, bool stream)
    {
        var path = "assistants/" + Escape(turn.Target);
        var session = turn.Session;
        var messages = Conversation(request);
        var baseline = new HashSet<string>(StringComparer.Ordinal);
        var baselineCount = 0;
        var items = request.Input?.Items ?? [];
        var replies = items.Reverse().TakeWhile(item => item is ResponseFunctionCallOutputItem).Cast<ResponseFunctionCallOutputItem>()
            .Where(item => item.CallId?.StartsWith(ReceiptPrefix, StringComparison.Ordinal) != true).Reverse().ToArray();
        if (session is not null)
        {
            var existing = await turn.Send(ChatPath(path, session));
            VerifyChat(existing, session, turn.Target);
            var previous = ChatMessages(existing).ToArray();
            baselineCount = previous.Length;
            baseline.UnionWith(previous.Select(item => String(item, "uid")).OfType<string>());
        }

        var assets = new List<string>();
        var uploads = new List<JsonElement>();
        JsonElement command;
        JsonElement snapshot = Element(new { });
        string? status = null;
        if (replies.Length != 0)
        {
            if (session is null) throw new ProviderRequestException("DevicAI tool results require a chat receipt or chatUid.");
            var responses = replies.Select(item =>
            {
                var result = item.Output is string text ? Parse(text) : Element(item.Output);
                var structured = Property(result, "structuredContent");
                if (string.IsNullOrWhiteSpace(item.CallId)) throw new ProviderRequestException("DevicAI requires a tool call ID.");
                return new { tool_call_id = item.CallId, role = "tool", content = structured.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? result : structured };
            }).ToArray();
            NativeMediaOptions.Set(turn.Body, "responses", responses);
            command = await turn.Send(ChatPath(path, session) + "/tool-response", turn.Body);
        }
        else
        {
            if (session is not null) NativeMediaOptions.Set(turn.Body, "chatUid", session);
            var user = messages.LastOrDefault(message => message.Role == ResponseRole.User);
            if (user is not null) await AddAttachmentsAsync(turn, user.Content.Parts ?? [], uploads, assets);
            SetMessage(turn.Body, Latest(request));
            if (session is null)
            {
                var previous = messages.Where(message => !ReferenceEquals(message, user) && message.Role is ResponseRole.User or ResponseRole.Assistant)
                    .Select(message => new { role = Role(message), message = Text(message) }).Where(message => message.message.Length > 0).ToArray();
                if (previous.Length > 0) turn.Body.TryAdd("previousConversation", Element(previous));
            }
            if (request.Tools is { Count: > 0 }) NativeMediaOptions.Set(turn.Body, "tools", request.Tools.Select(tool => tool.Type == "function"
                ? new { type = "function", function = new { name = tool.Extra?.GetValueOrDefault("name"), description = tool.Extra?.GetValueOrDefault("description"),
                    parameters = tool.Extra?.GetValueOrDefault("parameters") ?? Element(new { type = "object" }) } }
                : throw new ProviderRequestException("DevicAI assistant chats only translate function tools; use native options for provider tools.", 422)).ToArray());
            var language = TakeString(turn.Body, "language");
            var query = new List<string>();
            if (stream) query.Add("async=true");
            if (!string.IsNullOrWhiteSpace(language)) query.Add("language=" + Escape(language));
            if (turn.Body.Remove("skipSummarization", out var skip))
            {
                if (skip.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new ProviderRequestException("DevicAI skipSummarization must be boolean.");
                query.Add("skipSummarization=" + skip.GetRawText());
            }
            command = await turn.Send(path + "/messages" + (query.Count == 0 ? "" : "?" + string.Join('&', query)), turn.Body);
            var returned = String(command, "chatUid") ?? MediaHttp.Array(command).Select(message => String(message, "chatUid")).OfType<string>().FirstOrDefault();
            if (returned is not null && session is not null && returned != session) throw new JsonException("DevicAI replied for a different chat.");
            session ??= returned;
            if (session is null || !ValidId(session)) throw new JsonException("DevicAI returned no valid chatUid.");
        }

        var chatPath = ChatPath(path, session);
        foreach (var part in turn.Output.Tool(Receipt(ChatReceipt, session, new { model = turn.Model, chatUid = session, assistant = turn.Target }))) yield return part;

        var events = new List<JsonElement>();
        var remainingEvents = 512 * 1024;
        var streamed = new HashSet<string>(StringComparer.Ordinal);
        var activeText = new StringBuilder();
        var textIndex = -1;
        string? textItem = null;
        string? textUid = null;
        if (stream && command.ValueKind != JsonValueKind.Array)
        {
            for (var attempt = 0; attempt < 5 && !Stable(status); attempt++)
            {
                using var get = new HttpRequestMessage(HttpMethod.Get, chatPath + "/stream?partial=1");
                get.Headers.Accept.ParseAdd("text/event-stream");
                get.Headers.Authorization = new("Bearer", turn.Key);
                NativeHttp.ApplyHeaders(get, turn.Headers);
                using var upstream = await NativeHttp.SendAsync(turn.Client, get, turn.Token);
                if (upstream.Content.Headers.ContentType?.MediaType != "text/event-stream") throw new IOException("DevicAI returned no event stream.");
                await foreach (var (name, data) in NativeHttp.ReadNamedSseAsync(upstream, turn.Token))
                {
                    var raw = turn.Safe(Parse(data));
                    if (name == "snapshot")
                    {
                        VerifyChat(raw, session, turn.Target);
                        snapshot = raw;
                        status = Status(raw) ?? status;
                    }
                    if (remainingEvents >= data.Length)
                    {
                        remainingEvents -= data.Length;
                        events.Add(Element(new { name, data = raw }));
                    }
                    var message = Property(raw, "streamingMessage");
                    if (message.ValueKind == JsonValueKind.Undefined && name == "partial") message = raw;
                    var uid = String(message, "uid");
                    if (uid is not null && uid != textUid && textUid is not null && textIndex >= 0)
                    {
                        foreach (var part in turn.Output.EndText(textIndex, activeText.ToString(), itemId: textItem)) yield return part;
                        streamed.Add(textUid);
                        activeText.Clear();
                        textIndex = -1;
                    }
                    textUid = uid ?? textUid;
                    var fullText = MessageText(message);
                    var delta = name == "delta" ? String(raw, "append") : fullText is not null && fullText.StartsWith(activeText.ToString(), StringComparison.Ordinal)
                        ? fullText[(activeText.Length)..] : null;
                    if (delta is { Length: > 0 } && (uid is null || !baseline.Contains(uid)))
                    {
                        if (textIndex < 0)
                        {
                            textIndex = turn.Output.NextIndex;
                            textItem = $"msg_{Guid.NewGuid():N}";
                            foreach (var part in turn.Output.StartText(textItem)) yield return part;
                        }
                        activeText.Append(delta);
                        yield return turn.Output.TextDelta(textIndex, delta, textItem);
                    }
                    if (Stable(status)) break;
                }
                if (!Stable(status)) await Task.Delay(turn.Interval, turn.Token);
            }
        }
        if (command.ValueKind != JsonValueKind.Array && !Stable(status))
        {
            do
            {
                snapshot = turn.Safe(await turn.Send(chatPath + "/realtime"));
                VerifyChat(snapshot, session, turn.Target);
                status = Status(snapshot);
                if (!Stable(status)) await Task.Delay(turn.Interval, turn.Token);
            } while (!Stable(status));
        }
        if (textIndex >= 0)
        {
            foreach (var part in turn.Output.EndText(textIndex, activeText.ToString(), itemId: textItem)) yield return part;
            if (textUid is not null) streamed.Add(textUid);
        }

        var history = await turn.Send(chatPath);
        VerifyChat(history, session, turn.Target);
        var selected = command.ValueKind == JsonValueKind.Array ? MediaHttp.Array(command)
            : ChatMessages(history).Where((message, i) => String(message, "uid") is { } uid ? !baseline.Contains(uid) : i >= baselineCount);
        var finalMessages = selected.Select(message => turn.Safe(message, [.. assets])).ToArray();
        var rendered = new HashSet<string>(StringComparer.Ordinal);
        var outputs = finalMessages.Where(message => String(message, "role") == "tool" && String(message, "tool_call_id") is not null)
            .GroupBy(message => String(message, "tool_call_id")!, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
        foreach (var message in finalMessages.Concat(status == "waiting_for_tool_response" ? MediaHttp.Array(Property(snapshot, "chatHistory")) : []))
        {
            if (!string.Equals(String(message, "role"), "assistant", StringComparison.OrdinalIgnoreCase)) continue;
            var isHistory = finalMessages.Contains(message);
            if (isHistory && MessageText(message) is { Length: > 0 } text && (String(message, "uid") is not { } uid || !streamed.Contains(uid))
                && (textUid is not null || text != activeText.ToString()))
                foreach (var part in turn.Output.Text(text)) yield return part;
            foreach (var tool in MediaHttp.Array(Property(message, "tool_calls")))
            {
                var function = Property(tool, "function");
                var name = String(function, "name") ?? "devicai_tool";
                if (String(tool, "id") is not { Length: > 0 } id || !rendered.Add(id)) continue;
                var args = String(function, "arguments") ?? "{}";
                if (outputs.TryGetValue(id, out var result))
                    foreach (var part in turn.Output.Tool(NativeTool(id, name, Parse(args), result))) yield return part;
                else foreach (var part in turn.Output.Function(new() { Id = "fc_" + id, CallId = id, Name = name, Arguments = args, Status = "completed" })) yield return part;
            }
        }
        var assetList = assets.ToArray();
        var metadata = new { chatUid = session, assistant = turn.Target, status = status ?? "completed", command = turn.Safe(command, assetList),
            history = turn.Safe(history, assetList), snapshot = turn.Safe(snapshot, assetList), events, uploads };
        if (status is "error" or "limit_exceeded" or "failed" or "cancelled") yield return turn.Output.Failed(metadata, "DevicAI assistant turn failed.");
        else yield return turn.Output.Finished(metadata);
    }

    private static IEnumerable<JsonElement> ChatMessages(JsonElement history) => MediaHttp.Array(Property(history, "chatContent"));
    private static string ChatPath(string assistant, string session) => assistant + "/chats/" + Escape(session);
    private static bool Stable(string? status) => status is "completed" or "error" or "limit_exceeded" or "waiting_for_tool_response" or "failed" or "cancelled";
    private static string? MessageText(JsonElement message) => String(Property(message, "content"), "message") ?? String(message, "content") ?? String(message, "message");
    private static void VerifyChat(JsonElement raw, string chat, string target)
    {
        if ((String(raw, "chatUid") ?? String(raw, "chatUID")) is { } actual && actual != chat
            || String(raw, "assistantSpecializationIdentifier") is { } owner && owner != target)
            throw new ProviderRequestException("DevicAI chat does not belong to the selected assistant.");
    }
}
