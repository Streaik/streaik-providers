using System.Text.Json;
using Streaik.Messages;

namespace Streaik.Providers.Anthropic;

public sealed partial class AnthropicProvider
{
    internal static bool IsProgrammaticCaller(string? type) => IsCodeExecutionTool(type, CodeExecutionName)
        && string.CompareOrdinal(type, "code_execution_20260120") >= 0;

    internal static bool IsProgrammaticCodeTool(JsonElement tool) => IsCodeExecutionTool(tool)
        && IsProgrammaticCaller(tool.GetProperty("type").GetString());

    internal static bool IsProgrammaticAlias(JsonElement caller) => caller.ValueKind == JsonValueKind.String
        && string.Equals(caller.GetString(), "programmatic", StringComparison.OrdinalIgnoreCase);

    internal static bool HasProgrammaticCallers(JsonElement tool) => WireCallers(tool).Any(caller => IsProgrammaticAlias(caller)
        || caller.ValueKind == JsonValueKind.String && IsProgrammaticCaller(caller.GetString()));

    private static IEnumerable<JsonElement> WireCallers(JsonElement tool) => tool.ValueKind == JsonValueKind.Object
        && tool.TryGetProperty("allowed_callers", out var callers) && callers.ValueKind == JsonValueKind.Array
        ? callers.EnumerateArray() : [];

    private static void NormalizeProgrammaticCallers(MessagesRequest request)
    {
        if (request.AdditionalProperties?.TryGetValue("tools", out var raw) != true)
        {
            if (request.Tools?.Any(tool => tool.AllowedCallers?.Contains("programmatic", StringComparer.OrdinalIgnoreCase) == true) != true)
                return;
            raw = JsonSerializer.SerializeToElement(request.Tools, MessagesJson.Default);
        }
        if (raw.ValueKind != JsonValueKind.Array) return;
        var tools = raw.EnumerateArray().ToArray();
        if (!tools.Any(tool => WireCallers(tool).Any(IsProgrammaticAlias))) return;

        var codeTools = tools.Where(IsCodeExecutionTool).ToArray();
        if (codeTools is not [var codeTool] || !IsProgrammaticCodeTool(codeTool))
            throw new ProviderRequestException("The programmatic caller requires exactly one code_execution tool at version 20260120 or later.");
        if (request.ToolChoice is { DisableParallelToolUse: true })
            throw new ProviderRequestException("Anthropic programmatic tool calling does not support disable_parallel_tool_use.");

        var version = codeTool.GetProperty("type");
        for (var index = 0; index < tools.Length; index++)
        {
            var tool = tools[index];
            var callers = WireCallers(tool).ToArray();
            if (!callers.Any(IsProgrammaticAlias)) continue;
            if (tool.TryGetProperty("strict", out var strict) && strict.ValueKind == JsonValueKind.True)
                throw new ProviderRequestException("Anthropic programmatic tools cannot use strict mode.");
            if (request.ToolChoice is { Type: "tool", Name: { } name } && tool.TryGetProperty("name", out var toolName)
                && toolName.ValueKind == JsonValueKind.String && toolName.ValueEquals(name)
                && !callers.Any(caller => caller.ValueKind == JsonValueKind.String && caller.ValueEquals("direct")))
                throw new ProviderRequestException("Anthropic tool_choice cannot force a programmatic-only tool.");

            // Only substitute the gateway alias. Preserve all other provider fields verbatim.
            var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var field in tool.EnumerateObject()) fields[field.Name] = field.Value;
            var replaced = new List<JsonElement>(callers.Length);
            var hasVersion = false;
            foreach (var caller in callers)
            {
                var mapped = IsProgrammaticAlias(caller) ? version : caller;
                if (mapped.ValueKind == JsonValueKind.String && mapped.ValueEquals(version.GetString()))
                {
                    if (hasVersion) continue;
                    hasVersion = true;
                }
                replaced.Add(mapped);
            }
            fields["allowed_callers"] = JsonSerializer.SerializeToElement(replaced);
            tools[index] = JsonSerializer.SerializeToElement(fields);
        }
        (request.AdditionalProperties ??= new(StringComparer.Ordinal))["tools"] = JsonSerializer.SerializeToElement(tools);
        request.Tools = null;
    }
}
