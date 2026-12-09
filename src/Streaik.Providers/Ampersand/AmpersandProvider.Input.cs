using System.Text.Json;
using Streaik.Responses;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class AmpersandProvider
{
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase) { "model", "stream" };

    private static Dictionary<string, JsonElement> Options(ResponseRequest request)
    {
        var body = NativeMediaOptions.Read(Id, request.AdditionalProperties, Reserved);
        if (body.Remove("body", out var nested))
        {
            if (nested.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("Ampersand body must be an object.");
            foreach (var field in NativeMediaOptions.Read(Id, nested.EnumerateObject().ToDictionary(p => p.Name, p => p.Value), Reserved))
                body[field.Key] = field.Value;
        }
        return body;
    }

    private static string? TakeString(Dictionary<string, JsonElement> body, string key)
    {
        if (!body.Remove(key, out var value)) return null;
        if (value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and <= 512 } text
            && !string.IsNullOrWhiteSpace(text) && !text.Any(char.IsControl)) return text;
        throw new ProviderRequestException($"Ampersand {key} must be a nonempty string without control characters.");
    }

    private static List<object> Messages(ResponseRequest request, bool continuing)
    {
        var items = request.Input?.Items ?? [];
        IEnumerable<ResponseInputItem> candidates = continuing ? items.TakeLast(1) : items;
        var messages = candidates.OfType<ResponseInputMessage>().Where(item => item.Role == ResponseRole.User).Select(item =>
        {
            var content = Text(item).Select(text => new { type = "input_text", text }).ToArray();
            return (Content: content, Message: (object)new { type = "message", role = "user", content });
        }).Where(item => item.Content.Length > 0).Select(item => item.Message).ToList();
        if (messages.Count == 0 && !string.IsNullOrWhiteSpace(request.Input?.Text))
            messages.Add(new { type = "message", role = "user", content = new[] { new { type = "input_text", text = request.Input.Text } } });
        return messages;
    }

    private static IEnumerable<string> Text(ResponseInputMessage message)
    {
        if (message.Content.Text is { } text) yield return text;
        foreach (var part in message.Content.Parts ?? [])
            yield return part is InputTextPart input ? input.Text : throw new ProviderRequestException("Ampersand non-text input requires native input options.", 422);
    }

    private static void ConfigureAgent(ResponseRequest request, Dictionary<string, JsonElement> body)
    {
        Dictionary<string, JsonElement> agent = new();
        if (body.TryGetValue("agent", out var native))
        {
            if (native.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("Ampersand agent must be an object.");
            agent = native.EnumerateObject().ToDictionary(property => property.Name, property => property.Value);
        }
        if (agent.TryGetValue("model", out var model) && (model.ValueKind != JsonValueKind.String || model.GetString() != request.Model))
            throw new ProviderRequestException("Ampersand agent.model must match the selected model.");
        agent["model"] = Element(request.Model);
        var instructions = (request.Input?.Items ?? []).OfType<ResponseInputMessage>().Where(item => item.Role is ResponseRole.System or ResponseRole.Developer)
            .SelectMany(Text).Prepend(request.Instructions).Where(text => !string.IsNullOrWhiteSpace(text));
        if (!agent.ContainsKey("instructions"))
        {
            var combined = string.Join("\n\n", instructions);
            if (combined.Length != 0) agent["instructions"] = Element(combined);
        }
        if (!agent.ContainsKey("tools") && request.Tools is { Count: > 0 })
            agent["tools"] = Element(request.Tools.Select(tool => tool.Type == "function" ? new
            {
                type = "function", name = tool.Extra?.GetValueOrDefault("name").GetString(),
                description = tool.Extra?.GetValueOrDefault("description") is { ValueKind: JsonValueKind.String } description ? description.GetString() : null,
                parameters = tool.Extra?.GetValueOrDefault("parameters") is { ValueKind: JsonValueKind.Object } parameters ? parameters : Element(new { type = "object" })
            } : throw new ProviderRequestException("Ampersand only translates client function tools; use native options for agent tools.", 422)).ToArray());
        if (!agent.ContainsKey("text") && request.Text is not null)
        {
            var text = Element(request.Text);
            var format = Property(text, "format");
            if (String(format, "type") == "json_schema" && Property(format, "json_schema") is { ValueKind: JsonValueKind.Object } schema)
            {
                var fields = text.EnumerateObject().ToDictionary(field => field.Name, field => field.Value);
                var schemaFields = schema.EnumerateObject().ToDictionary(field => field.Name, field => field.Value);
                schemaFields["type"] = Element("json_schema");
                fields["format"] = Element(schemaFields);
                text = Element(fields);
            }
            agent["text"] = text;
        }
        body["agent"] = Element(agent);
        body.TryAdd("environment", Element(new { type = "none" }));
    }

    private static void ValidateAction(JsonElement action)
    {
        if (String(action, "type") != "function_call") throw new ProviderRequestException("Unsupported Ampersand required action.", 422);
    }

    private static List<JsonElement> InputEvents(ResponseRequest request, string session, JsonElement snapshot, Dictionary<string, JsonElement> body)
    {
        if (body.Remove("events", out var raw))
        {
            if (body.ContainsKey("input")) throw new ProviderRequestException("Ampersand events and input cannot be combined.");
            if (raw.ValueKind != JsonValueKind.Array || raw.GetArrayLength() is < 1 or > 256)
                throw new ProviderRequestException("Ampersand events must contain 1–256 events.");
            return Array(raw).ToList();
        }
        List<JsonElement> events = [];
        var results = (request.Input?.Items ?? []).OfType<ResponseFunctionCallOutputItem>().ToArray();
        foreach (var action in RequiredArray(snapshot, "required_actions"))
        {
            ValidateAction(action);
            if (results.LastOrDefault(result => result.CallId == CallId(session, action)) is not { } result) continue;
            var failed = result.Status == "failed";
            if (!failed && result.Output.StartsWith('{'))
            {
                try { failed = Property(JsonSerializer.Deserialize<JsonElement>(result.Output), "isError").ValueKind == JsonValueKind.True; }
                catch (JsonException) { }
            }
            events.Add(Element(new Dictionary<string, object?>
            {
                ["type"] = "agent.session.input.tool_result", ["turn_id"] = Required(action, "turn_id"), ["call_id"] = Required(action, "call_id"),
                ["success"] = !failed, [failed ? "error" : "output"] = result.Output
            }));
        }
        if (body.Remove("input", out var input))
        {
            if (input.ValueKind == JsonValueKind.String)
                input = Element(new[] { new { role = "user", content = new[] { new { type = "input_text", text = input.GetString() } } } });
            if (input.ValueKind != JsonValueKind.Array) throw new ProviderRequestException("Ampersand input must be text or a message array.");
            events.Add(Element(new { type = "agent.session.input.message", input }));
        }
        else if (Messages(request, true) is { Count: > 0 } messages)
            events.Add(Element(new { type = "agent.session.input.message", input = messages }));
        if (events.Count == 0) throw new ProviderRequestException("Ampersand requires new input, matching tool results or native events.");
        return events;
    }
}
