using System.Text.Json;
using Streaik.Responses;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Octen;

internal sealed partial class OctenProvider
{
    private const string ResearchTool = "ai_input_required";
    private static string PlanPrefix(string tier) => $"call_octen_plan_{tier}_";

    private static ResponseFunctionCallItem? ResearchForm(JsonElement frame, string tier)
    {
        var plan = Property(frame, "plan");
        var id = String(frame, "plan_id") ?? String(plan, "plan_id");
        if (!ValidTaskId(id)) return null;
        var terms = Array(Property(plan, "interpretations")).ToArray();
        if (terms.Length is 0 or > 12) return null;
        var properties = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var term in terms)
        {
            if (String(term, "term") is not { Length: > 0 and <= 200 } title) return null;
            var meanings = Array(Property(term, "meanings")).ToArray();
            if (meanings.Length is 0 or > 20) return null;
            var values = new Dictionary<string, string>(StringComparer.Ordinal) { ["all"] = "All meanings" };
            foreach (var meaning in meanings)
            {
                var value = String(meaning, "id");
                if (value is not { Length: > 0 and <= 128 } || !values.TryAdd(value, String(meaning, "label") ?? value)) return null;
            }
            properties[$"choice_{properties.Count}"] = new
            {
                type = "string", title,
                oneOf = values.Select(option => new { @const = option.Key, title = option.Value }),
                @default = String(term, "chosen") is { } chosen && values.ContainsKey(chosen) ? chosen : "all"
            };
        }
        return new()
        {
            Id = $"fc_octen_{Guid.NewGuid():N}", CallId = PlanPrefix(tier) + id, Name = ResearchTool, Status = "completed",
            Arguments = Element(new
            {
                mode = "form", message = "Clarify the research topic.",
                requestedSchema = new { type = "object", properties, required = properties.Keys }
            }).GetRawText()
        };
    }

    private static bool ApplyResearchForm(ResponseRequest request, string tier, Dictionary<string, JsonElement> payload)
    {
        var prefix = PlanPrefix(tier);
        var items = request.Input?.Items;
        if (items?.LastOrDefault() is not ResponseFunctionCallOutputItem { CallId: { } callId } reply
            || !callId.StartsWith("call_octen_plan_", StringComparison.Ordinal))
        {
            // Only opt into the form when explicitly requested; the default is a single stream.
            if (payload.GetValueOrDefault("skip_plan_confirm").ValueKind != JsonValueKind.False)
                payload["skip_plan_confirm"] = Element(true);
            return true;
        }

        if (!callId.StartsWith(prefix, StringComparison.Ordinal))
            throw new ProviderRequestException("Resume the Octen plan using its original research tier.");
        var call = items.OfType<ResponseFunctionCallItem>().LastOrDefault(item => item.CallId == callId && item.Name == ResearchTool);
        var planId = callId[prefix.Length..];
        if (call is null || !ValidTaskId(planId)) throw new ProviderRequestException("The Octen form requires its original tool call.");
        var form = Parse(call.Arguments);
        var submitted = Parse(reply.Output);
        var action = String(submitted, "action");
        if (action is "decline" or "cancel") return false;
        var fields = Property(Property(form, "requestedSchema"), "properties");
        var content = Property(submitted, "content");
        if (action != "accept" || fields.ValueKind != JsonValueKind.Object || content.ValueKind != JsonValueKind.Object)
            throw new ProviderRequestException("Invalid Octen research form result.");
        var selections = new List<object>();
        foreach (var field in fields.EnumerateObject())
        {
            var term = String(field.Value, "title");
            var chosen = String(content, field.Name);
            if (term is null || chosen is null || !Array(Property(field.Value, "oneOf")).Any(option => String(option, "const") == chosen))
                throw new ProviderRequestException("Select a valid meaning for each Octen research term.");
            selections.Add(new { term, chosen });
        }
        if (selections.Count == 0) throw new ProviderRequestException("The Octen research form has no selections.");
        payload.Remove("skip_plan_confirm");
        payload.Remove("skip_plan");
        payload["plan_id"] = Element(planId);
        payload["selections"] = Element(selections);
        return true;

        static JsonElement Parse(string? json)
        {
            try { return json is null ? default : JsonSerializer.Deserialize<JsonElement>(json); }
            catch (JsonException) { throw new ProviderRequestException("Invalid Octen research form JSON."); }
        }
    }
}
