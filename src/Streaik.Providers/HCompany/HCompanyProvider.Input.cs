using System.Text.Json;
using Streaik.Responses;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.HCompany;

internal sealed partial class HCompanyProvider
{
    private static Dictionary<string, JsonElement> CreatePayload(ResponseRequest request, string agent, List<object> messages)
    {
        if (messages.Count == 0) throw new ProviderRequestException("HCompany requires a user instruction.", 422);
        var choice = request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } scalar ? scalar.GetString() : request.ToolChoice as string;
        if (request.ToolChoice is not null && choice != "auto" && !(choice == "none" && request.Tools?.Count is not > 0))
            throw new ProviderRequestException("HCompany agents do not support forcing or disabling tools for a single turn.", 422);

        var payload = NativeMediaOptions.Read(Id, request.AdditionalProperties, SessionControls, legacyMetadata: true);
        var overrides = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (payload.TryGetValue("overrides", out var supplied))
        {
            if (supplied.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("HCompany overrides must be an object.", 422);
            foreach (var field in supplied.EnumerateObject()) overrides[field.Name] = field.Value;
        }
        if (request.Tools is { Count: > 0 } tools)
            overrides["agent.tools"] = Element(tools.Select(tool => tool.Type == "function" && tool.Extra is { } fields
                && String(Element(fields), "name") is { Length: > 0 } name
                ? new { name, description = String(Element(fields), "description"),
                    input_schema = fields.GetValueOrDefault("parameters") is { ValueKind: JsonValueKind.Object } schema ? schema : Element(new { type = "object", properties = new { } }) }
                : throw new ProviderRequestException("HCompany agents accept only client function tools.", 422)).ToArray());
        if (Schema(Property(Element(request.Text), "format")) is { ValueKind: JsonValueKind.Object } answer)
            overrides.TryAdd("agent.answer_format", answer);
        if (!string.IsNullOrWhiteSpace(request.Instructions)) overrides.TryAdd("agent.instructions", Element(request.Instructions));
        if (overrides.Count > 0) payload["overrides"] = Element(overrides);
        payload["agent"] = Element(agent);
        payload["messages"] = Element(messages);
        return payload;
    }

    private static List<object> UserMessages(ResponseRequest request, IEnumerable<ResponseInputItem> items, bool continuing)
    {
        List<object> messages = [];
        foreach (var item in items.OfType<ResponseInputMessage>())
        {
            if (continuing ? item.Role != ResponseRole.User : item.Role is not (ResponseRole.User or ResponseRole.System or ResponseRole.Developer)) continue;
            List<string> text = [];
            List<string> images = [];
            if (item.Content.Text is { } value) text.Add(value);
            foreach (var part in item.Content.Parts ?? [])
            {
                if (part is InputTextPart t) text.Add(t.Text);
                else if (part is InputImagePart { ImageUrl: { } image } && image.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    var attachment = EmbeddedAttachment.FromDataUrl(image, null);
                    if (!attachment.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                        throw new ProviderRequestException("HCompany agent images must use an image media type.", 422);
                    images.Add(image);
                }
                else throw new ProviderRequestException("HCompany agents accept text and inline base64 images only.", 422);
            }
            var message = string.Join('\n', text);
            if (!string.IsNullOrWhiteSpace(message) || images.Count > 0) messages.Add(new { type = "user_message", message, images });
        }
        if (request.Input?.Text is { } input && !string.IsNullOrWhiteSpace(input)) messages.Add(new { type = "user_message", message = input });
        if (messages.Count == 0 && !continuing && !string.IsNullOrWhiteSpace(request.Instructions))
            messages.Add(new { type = "user_message", message = request.Instructions });
        return messages;
    }

    private static string? ResumeSession(ResponseRequest request, string agent)
    {
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, new HashSet<string>(StringComparer.OrdinalIgnoreCase), legacyMetadata: true);
        var receipt = AgentWireMetadata.Receipt(request, Id, SessionTool, ReceiptPrefix, "session_id");
        if (receipt.ValueKind == JsonValueKind.Undefined)
        {
            foreach (var item in (request.Input?.Items ?? []).OfType<ResponseMcpCallItem>().Reverse())
            {
                if (item.ServerLabel != Id || item.Name != SessionTool || item.Id?.StartsWith(ReceiptPrefix, StringComparison.Ordinal) != true) continue;
                receipt = Property(item.Output ?? default, "structuredContent");
                if (String(receipt, "session_id") is not null) break;
            }
        }
        var direct = Option(options, "session_id") ?? Option(options, "sessionId");
        var id = direct ?? String(receipt, "session_id");
        var receiptAgent = direct is null ? String(receipt, "agent_id") : Option(options, "agentId") ?? Option(options, "agent_id");
        if (id is not null && (!ValidSession(id) || receiptAgent is not null && receiptAgent != agent))
            throw new ProviderRequestException("Invalid HCompany session reference for the selected agent.", 422);
        return id;
    }

    private static string? IdempotencyKey(ResponseRequest request, IReadOnlyDictionary<string, string> headers)
    {
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, new HashSet<string>(StringComparer.OrdinalIgnoreCase), legacyMetadata: true);
        var key = headers.FirstOrDefault(header => header.Key.Equals("Idempotency-Key", StringComparison.OrdinalIgnoreCase)).Value ?? Option(options, "idempotency_key");
        if (key is not null && (key.Length is 0 or > 255 || key.Any(char.IsControl)))
            throw new ProviderRequestException("Invalid HCompany idempotency key.", 422);
        return key;
    }

    private static string? Option(Dictionary<string, JsonElement> options, string name)
        => options.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
