using System.Text.Json;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class AgentSkyProvider
{
    private static object[] InputParts(ResponseRequest request)
    {
        var latest = request.Input?.Items?.OfType<ResponseInputMessage>().LastOrDefault(item => item.Role == ResponseRole.User);
        if (latest?.Content.Text is { } text && !string.IsNullOrWhiteSpace(text)) return [new { type = "text", text }];
        if (latest?.Content.Parts is { } parts)
            return parts.Select<ResponseContentPart, object>(part => part switch
            {
                InputTextPart input => new { type = "text", text = input.Text },
                InputImagePart { ImageUrl: { Length: > 0 } image } => new { type = "image", mediaType = Mime(image, "image/*"), data = image },
                InputFilePart file when (file.FileData ?? file.FileUrl) is { Length: > 0 } data => FilePart(data, file.Filename),
                _ => throw new ProviderRequestException("AgentSky needs inline files or file URLs, not provider file IDs.", 422)
            }).ToArray();
        if (request.Input?.Text is { } inputText && !string.IsNullOrWhiteSpace(inputText)) return [new { type = "text", index = 0, text = inputText }];
        return [];
    }

    private static object FilePart(string data, string? filename)
    {
        var mime = Mime(data, (Path.GetExtension(filename ?? "") ?? "").ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => "image/jpeg", ".png" => "image/png", ".webp" => "image/webp", ".gif" => "image/gif",
            ".mp4" => "video/mp4", ".webm" => "video/webm", ".pdf" => "application/pdf", _ => "application/octet-stream"
        });
        return new { type = mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ? "image" :
            mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase) ? "video" : "file", mediaType = mime, filename, data };
    }

    private static string Mime(string data, string fallback)
    {
        var end = data.IndexOf(';');
        return end is > 5 and < 100 && data.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? data[5..end] : fallback;
    }

    private static Dictionary<string, JsonElement> CreateBody(ResponseRequest request, Dictionary<string, JsonElement> options)
    {
        if (Take(options, "memoryMb", "memory_mb") is { ValueKind: not JsonValueKind.Undefined } memory) options["memoryMb"] = memory;
        if (Take(options, "modelBilling", "model_billing") is { ValueKind: not JsonValueKind.Undefined } billing) options["modelBilling"] = billing;
        var instructions = Take(options, "instructions");
        if (instructions.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            var messageInstructions = (request.Input?.Items ?? []).OfType<ResponseInputMessage>()
                .Where(message => message.Role is ResponseRole.System or ResponseRole.Developer)
                .SelectMany(message => message.Content.Text is { } text ? [text] : (message.Content.Parts ?? []).OfType<InputTextPart>().Select(part => part.Text));
            var combined = string.Join("\n\n", messageInstructions.Prepend(request.Instructions).Where(text => !string.IsNullOrWhiteSpace(text)));
            if (combined.Length > 0) instructions = JsonSerializer.SerializeToElement(combined);
        }
        if (instructions.ValueKind == JsonValueKind.String)
            instructions = JsonSerializer.SerializeToElement(new[] { new { name = "instructions.md", content = instructions.GetString() } }, Json);
        if (instructions.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)) options["instructions"] = instructions;
        options["agent"] = JsonSerializer.SerializeToElement(request.Model);
        return options;
    }

    private static string? OptionString(Dictionary<string, JsonElement> options, params string[] aliases)
    {
        var value = Take(options, aliases);
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return null;
        if (value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and <= 512 } text
            && !string.IsNullOrWhiteSpace(text) && !text.Any(char.IsControl)) return text;
        throw new ProviderRequestException($"AgentSky {aliases[0]} must be nonempty and contain no control characters.");
    }

    private static JsonElement Take(Dictionary<string, JsonElement> options, params string[] aliases)
    {
        JsonElement value = default;
        foreach (var name in options.Keys.Where(name => aliases.Contains(name, StringComparer.OrdinalIgnoreCase)).ToArray())
            if (options.Remove(name, out var candidate)) value = candidate;
        return value;
    }

    private sealed class Turn(AgentResponses output, string session, string agent, string key)
    {
        internal HashSet<string> Seen { get; } = new(StringComparer.Ordinal);
        internal JsonElement? Terminal { get; private set; }
        internal string? Error { get; private set; }
        internal bool Interrupted { get; private set; }
        private List<JsonElement> Events { get; } = [];
        private List<object> Files { get; } = [];
        private Dictionary<string, (int Index, ResponseMcpCallItem Item)> Tools { get; } = new(StringComparer.Ordinal);

        internal JsonElement Safe(JsonElement value) => NativeMediaOptions.SafeResult(AgentWireMetadata.Safe(value), key);
        internal object Metadata(JsonElement? snapshot)
            => new { session_id = session, agent, raw = Terminal, session = snapshot, events = Events, files = Files, interrupted = Interrupted };

        internal IEnumerable<ResponseStreamPart> Apply(JsonElement raw)
        {
            if (raw.ValueKind != JsonValueKind.Object) yield break;
            var id = String(raw, "id");
            if (id is not null && !Seen.Add(id)) yield break;
            var safe = Safe(raw);
            Events.Add(safe);
            var type = String(raw, "type");
            if (type != "user.message") yield return output.InProgress(new { session_id = session, agent, @event = safe });
            switch (type)
            {
                case "agent.message":
                    if (Property(safe, "parts") is { ValueKind: JsonValueKind.Array } parts)
                        foreach (var part in parts.EnumerateArray())
                            foreach (var evt in MapPart(part, safe)) yield return evt;
                    else if (String(safe, "text") is { Length: > 0 } text)
                        foreach (var evt in output.Text(text)) yield return evt;
                    break;
                case "agent.reasoning":
                    if ((String(Property(safe, "part"), "text") ?? String(Property(safe, "part"), "reasoning") ?? String(safe, "text")) is { Length: > 0 } reasoning)
                        foreach (var evt in Reasoning(reasoning)) yield return evt;
                    break;
                case "agent.tool_use":
                case "agent.tool_result":
                    var tool = Property(safe, "part");
                    foreach (var evt in MapTool(tool.ValueKind == JsonValueKind.Object ? tool : safe, type == "agent.tool_result")) yield return evt;
                    break;
                case "error":
                    Fail(safe, safe);
                    break;
                case "turn.interrupted":
                    Interrupted = true;
                    Terminal = safe;
                    break;
                case "turn.status_idle" when String(Property(safe, "stop_reason"), "type") is { Length: > 0 } stop:
                    Interrupted = stop.Equals("interrupted", StringComparison.OrdinalIgnoreCase);
                    Terminal = safe;
                    break;
                case "session.deleted":
                    Terminal = safe;
                    break;
            }
        }

        private IEnumerable<ResponseStreamPart> MapPart(JsonElement part, JsonElement raw)
        {
            switch (String(part, "type") ?? "text")
            {
                case "text" when String(part, "text") is { Length: > 0 } text:
                    foreach (var evt in output.Text(text)) yield return evt;
                    break;
                case "reasoning" when (String(part, "text") ?? String(part, "reasoning")) is { Length: > 0 } reasoning:
                    foreach (var evt in Reasoning(reasoning)) yield return evt;
                    break;
                case "tool_call" or "tool_use" or "tool_result":
                    foreach (var evt in MapTool(part, String(part, "type") == "tool_result")) yield return evt;
                    break;
                case "file" or "image" or "video":
                    if ((String(part, "url") ?? String(part, "data") ?? String(part, "content")) is { Length: > 0 } url)
                    {
                        var media = String(part, "mediaType") ?? String(part, "mimeType") ?? (String(part, "type") switch
                        { "image" => "image/*", "video" => "video/*", _ => "application/octet-stream" });
                        Files.Add(new { url, media_type = Mime(url, media), name = String(part, "filename") ?? String(part, "name") });
                    }
                    break;
                case "error": Fail(part, raw); break;
            }
        }

        private void Fail(JsonElement value, JsonElement raw)
        {
            Terminal = raw;
            Error = String(value, "message") ?? String(value, "text") ?? String(Property(value, "error"), "message") ?? "AgentSky reported an error.";
        }

        private IEnumerable<ResponseStreamPart> Reasoning(string text)
        {
            var index = output.NextIndex;
            var id = $"rs_{Guid.NewGuid():N}";
            yield return output.StartReasoning(id);
            yield return output.ReasoningDelta(index, text, id);
            foreach (var evt in output.EndReasoning(index, text, id)) yield return evt;
        }

        private IEnumerable<ResponseStreamPart> MapTool(JsonElement part, bool result)
        {
            var id = String(part, "id") ?? String(part, "toolCallId") ?? String(part, "tool_call_id") ?? $"agentsky-tool-{Guid.NewGuid():N}";
            var name = String(part, "name") ?? String(part, "toolName") ?? "agentsky_tool";
            if (!result)
            {
                if (Tools.ContainsKey(id)) yield break;
                var input = First(part, "input", "arguments");
                var item = new ResponseMcpCallItem { Id = id, ServerLabel = Id, Name = name, Status = "in_progress",
                    Arguments = input.ValueKind == JsonValueKind.Undefined ? "{}" : input.GetRawText() };
                Tools.Add(id, (output.NextIndex, item));
                yield return output.StartTool(item);
                yield break;
            }
            var failed = True(part, "isError") || True(part, "error");
            var value = First(part, "output", "result", "content");
            if (value.ValueKind == JsonValueKind.Undefined) value = part;
            if (Tools.Remove(id, out var started))
            {
                started.Item.Status = failed ? "failed" : "completed";
                started.Item.Output = failed ? null : value;
                started.Item.Error = failed ? value : null;
                yield return output.EndTool(started.Index, started.Item);
            }
            else foreach (var evt in output.Tool(AgentWireMetadata.Activity(Id, id, name, value, failed: failed))) yield return evt;
        }

        internal IEnumerable<ResponseStreamPart> CloseTools()
        {
            foreach (var (index, item) in Tools.Values)
            {
                item.Status = "incomplete";
                yield return output.EndTool(index, item);
            }
        }

        private static JsonElement First(JsonElement value, params string[] fields) => fields.Select(field => Property(value, field))
            .FirstOrDefault(item => item.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null));
    }
}
