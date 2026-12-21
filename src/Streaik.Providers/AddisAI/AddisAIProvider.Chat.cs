using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.ChatCompletions.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class AddisAIProvider
{
    private static bool HasAttachments(ChatCompletionOptions request) => request.Messages.Any(m => m.Content.Parts?.Any(IsAttachment) == true);
    private static bool IsAttachment(ChatMessageContentPart part) => part is ChatMessageImagePart or ChatMessageInputAudioPart or ChatMessageFilePart;
    private static bool HasTools(ChatCompletionOptions request) => request.Tools?.Any() == true ||
        Options(request.AdditionalProperties, ChatControls).GetValueOrDefault("tools") is JsonElement { ValueKind: JsonValueKind.Array } tools
        && tools.GetArrayLength() > 0;

    private async Task<HttpResponseMessage> SendChatAsync(HttpClient client, ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, bool stream, CancellationToken ct)
    {
        var key = RequiredKey(credentials, Id);
        var payload = Options(request.AdditionalProperties, ChatControls);
        var language = Option(payload, "target_language") ?? Option(payload, "language") ?? "am";
        payload.Remove("language");
        if (language is not ("am" or "om" or "ti")) throw new ProviderRequestException("AddisAI chat supports Amharic, Afaan Oromo, and Tigrinya.", 422);
        payload["target_language"] = language;

        var messages = request.Messages.ToArray();
        var latest = System.Array.FindLastIndex(messages, m => m.Role == "user");
        if (latest < 0) throw new ProviderRequestException("AddisAI chat requires a user message.", 422);
        var user = messages[latest];
        var system = new[] { Option(payload, "system") }.Concat(messages.Where(m => m.Role is "system" or "developer")
            .Select(m => ChatMessageContentExtensions.ToText(m.Content))).Where(text => !string.IsNullOrWhiteSpace(text)).ToArray();
        if (system.Length > 0) payload["system"] = string.Join("\n\n", system);
        if (request.Tools is { } tools) payload["tools"] = tools;
        if (request.ToolChoiceOption is { } choice) payload["tool_choice"] = choice;
        var prompt = ChatMessageContentExtensions.ToText(user.Content);
        if (!string.IsNullOrWhiteSpace(prompt)) payload["prompt"] = prompt;

        if (payload.TryGetValue("conversation_history", out var nativeHistory))
        {
            if (nativeHistory is not JsonElement { ValueKind: JsonValueKind.Array })
                throw new ProviderRequestException("AddisAI native conversation_history must be an array.", 422);
            // This history belongs to the caller. Do not normalize its tool calls, arguments, or opaque state.
        }
        else
        {
            if (messages.Any(m => m.Role == "tool" || m.ToolCalls?.Any() == true))
                throw new ProviderRequestException("AddisAI tool replay requires native conversation_history with the original tool state.", 422);
            payload["conversation_history"] = messages.Take(latest).Where(m => m.Role is "user" or "assistant").Select(History).ToArray();
        }

        Dictionary<string, object?> config = new(StringComparer.Ordinal);
        if (payload.Remove("generation_config", out var value))
        {
            if (value is not JsonElement { ValueKind: JsonValueKind.Object } supplied)
                throw new ProviderRequestException("AddisAI generation_config must be an object.");
            config = Options(Fields(supplied), BufferedControls);
        }
        if (request.Temperature is { } temperature) config["temperature"] = temperature;
        if ((request.MaxCompletionTokens ?? request.MaxTokens) is { } max) config["maxOutputTokens"] = max;
        if (request.TopP is { } topP) config["topP"] = topP;
        config["stream"] = stream;
        payload["generation_config"] = config;

        var attachments = user.Content.Parts?.Where(IsAttachment).ToArray() ?? [];
        if (attachments.Length == 0)
        {
            if (!payload.ContainsKey("prompt") && !payload.ContainsKey("tools")) throw new ProviderRequestException("AddisAI chat requires a prompt or audio input.", 422);
            using var json = NativeHttp.Post("v1/chat_generate", payload, h => h.TryAddWithoutValidation("X-API-Key", key), headers, Json,
                stream ? "text/event-stream, application/json" : "application/json");
            return await NativeHttp.SendAsync(client, json, ct);
        }

        using var form = new MultipartFormDataContent();
        var fields = new List<string>();
        var hasAudio = false;
        long bytes = 0;
        foreach (var part in attachments)
        {
            var file = part switch
            {
                ChatMessageImagePart image => EmbeddedAttachment.FromDataUrl(image.ImageUrl.Url, null),
                ChatMessageFilePart { File.FileData: { } data } upload => EmbeddedAttachment.FromDataUrl(data, upload.File.Filename),
                ChatMessageInputAudioPart audio => EmbeddedAttachment.FromBase64(audio.InputAudio.Data,
                    audio.InputAudio.Format == "mp3" ? "audio/mpeg" : "audio/wav", $"audio.{audio.InputAudio.Format}"),
                _ => throw new ProviderRequestException("AddisAI chat uploads require embedded file bytes.", 422)
            };
            if ((bytes += file.Bytes.Length) > 25 * 1024 * 1024) throw new ProviderRequestException("AddisAI chat attachments exceed the upload limit.", 413);
            var field = $"attachment_{fields.Count}";
            if (part is ChatMessageInputAudioPart)
            {
                if (hasAudio) throw new ProviderRequestException("AddisAI chat accepts one audio input.", 422);
                field = "chat_audio_input";
                hasAudio = true;
            }
            else fields.Add(field);
            var content = new ByteArrayContent(file.Bytes);
            content.Headers.ContentType = new(file.MediaType);
            form.Add(content, field, file.Filename);
        }
        if (fields.Count > 0) payload["attachment_field_names"] = fields;
        form.Add(new StringContent(JsonSerializer.Serialize(payload, Json), System.Text.Encoding.UTF8, "application/json"), "request_data");
        using var outgoing = new HttpRequestMessage(HttpMethod.Post, "v1/chat_generate") { Content = form };
        outgoing.Headers.TryAddWithoutValidation("X-API-Key", key);
        NativeHttp.ApplyHeaders(outgoing, headers);
        return await NativeHttp.SendAsync(client, outgoing, ct);
    }

    private static object History(ChatMessage message)
    {
        var text = ChatMessageContentExtensions.ToText(message.Content);
        var parts = message.Content.Parts?.Where(IsAttachment).ToArray() ?? [];
        if (parts.Length == 0) return new { role = message.Role, content = text };
        var references = parts.Select(part => part switch
        {
            ChatMessageFilePart { File.FileId: { } id } file when id.StartsWith("addis://files/", StringComparison.Ordinal) =>
                (object)new { fileData = new { fileUri = id, mimeType = file.File.AdditionalProperties is { } properties
                    && properties.TryGetValue("mimeType", out var mime) && mime.ValueKind == JsonValueKind.String ? mime.GetString() : "application/octet-stream" } },
            _ => throw new ProviderRequestException("Replay previous AddisAI uploads with the returned file references in native conversation_history.", 422)
        }).ToList();
        if (text is not null) references.Add(new { text });
        return new { role = message.Role, parts = references };
    }

    private static ChatCompletion ParseChat(string model, JsonElement raw)
    {
        var data = ChatData(raw);
        var calls = Property(data, "tool_calls") is { ValueKind: JsonValueKind.Array } array
            ? array.Deserialize<ChatCompletionToolCall[]>(Json) : null;
        var text = String(data, "response_text");
        if (text is null && calls is not { Length: > 0 } && String(data, "finish_reason") is null)
            throw new JsonException("AddisAI did not return a chat result.");
        return new()
        {
            Id = $"chatcmpl_{Guid.NewGuid():N}", Model = model, Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Choices = [new() { FinishReason = calls is { Length: > 0 } ? "tool_calls" : FinishReason(String(data, "finish_reason")),
                Message = new() { Role = "assistant", Content = text, ToolCalls = calls } }],
            Usage = Usage(data), AdditionalProperties = ChatMetadata(raw)
        };
    }

    private static JsonElement ChatData(JsonElement raw) => Property(raw, "data") is { ValueKind: JsonValueKind.Object } data ? data : raw;

    private static string FinishReason(string? reason) => reason?.ToLowerInvariant() switch
    {
        "length" or "max_tokens" => "length", "content_filter" or "safety" or "recitation" => "content_filter", "tool_calls" => "tool_calls", _ => "stop"
    };

    private static Dictionary<string, JsonElement> ChatMetadata(JsonElement raw) => new()
    {
        ["providerMetadata"] = JsonSerializer.SerializeToElement(NativeMediaOptions.Metadata(Id, raw), Json)
    };

    private async IAsyncEnumerable<ChatCompletionUpdate> StreamNativeChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        using var response = await SendChatAsync(client, request, headers, true, ct);
        var id = $"chatcmpl_{Guid.NewGuid():N}";
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var finish = "stop";
        ChatCompletionUsage? usage = null;
        JsonElement terminal = default;
        var metadata = new List<JsonElement>();
        if (response.Content.Headers.ContentType?.MediaType == "application/json")
        {
            var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
            var result = ParseChat(request.Model, raw);
            var choice = result.Choices.Single();
            yield return new() { Id = id, Model = request.Model, Created = created,
                Choices = [new() { Delta = new() { Role = "assistant", Content = choice.Message.Content } }] };
            finish = choice.FinishReason ?? "stop";
            usage = result.Usage;
            terminal = raw;
        }
        else
        {
            var first = true;
            var done = false;
            await foreach (var (_, data) in NativeHttp.ReadNamedSseAsync(response, ct))
            {
                if (data.Trim() == "[DONE]") { done = true; break; }
                var raw = JsonSerializer.Deserialize<JsonElement>(data, Json);
                if (Property(raw, "error").ValueKind == JsonValueKind.Object || String(raw, "type") == "error")
                    throw new IOException("AddisAI chat streaming failed.");
                if (String(raw, "type") == "metadata") { metadata.Add(raw); continue; }
                var payload = ChatData(raw);
                var text = String(payload, "text") ?? String(payload, "response_text") ?? String(Property(payload, "delta"), "content");
                usage = Usage(payload) ?? usage;
                if (String(payload, "finish_reason") is { } reason || Property(payload, "is_last_chunk").ValueKind == JsonValueKind.True)
                {
                    finish = FinishReason(String(payload, "finish_reason"));
                    terminal = raw;
                    done = true;
                }
                if (!string.IsNullOrEmpty(text))
                {
                    yield return new() { Id = id, Model = request.Model, Created = created,
                        Choices = [new() { Delta = new() { Role = first ? "assistant" : null, Content = text } }] };
                    first = false;
                }
            }
            if (!done) throw new IOException("AddisAI chat stream ended before completion.");
        }
        if (metadata.Count > 0) terminal = JsonSerializer.SerializeToElement(new { metadata, completion = terminal.ValueKind == JsonValueKind.Undefined ? (JsonElement?)null : terminal }, Json);
        yield return new() { Id = id, Model = request.Model, Created = created, Choices = [new() { Delta = new(), FinishReason = finish }],
            AdditionalProperties = terminal.ValueKind != JsonValueKind.Undefined ? ChatMetadata(terminal) : null };
        if (usage is not null && request.StreamOptions?.IncludeUsage == true)
            yield return new() { Id = id, Model = request.Model, Created = created, Usage = usage };
    }
}
