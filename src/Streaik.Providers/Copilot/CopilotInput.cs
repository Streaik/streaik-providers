using System.Text.Json;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.Responses;
using Streaik.Vercel.Models;

namespace Streaik.Providers.Copilot;

public sealed partial class CopilotProvider
{
    private static Prompt FromChat(ChatCompletionOptions request)
    {
        if (request.Tools?.Any() == true || request.Functions?.Any() == true || request.FunctionCall is not null
            || request.ToolChoiceOption is not null && request.ToolChoice is not ("auto" or "none")
            || request.WebSearchOptions is not null || request.ResponseFormat is not null || request.Audio is not null
            || request.Modalities?.Any(mode => mode != "text") == true || request.NumberOfChoices is not (null or 1)
            || request.ReasoningEffort is not null || request.Store == true) throw Unsupported();
        return BuildPrompt(request.Model, request.Messages.Select(message =>
        {
            if (message.ToolCalls?.Any() == true || message.FunctionCall is not null || message.Audio is not null) throw Unsupported();
            var content = message.Content;
            var text = content.Kind switch
            {
                ChatMessageContentKind.Text => content.Text!,
                ChatMessageContentKind.Parts when content.Parts!.All(part => part is ChatMessageTextPart) =>
                    string.Join("\n", content.Parts!.Cast<ChatMessageTextPart>().Select(part => part.Text)),
                _ => throw Unsupported()
            };
            return (message.Role, text);
        }), ReadOptions(request.AdditionalProperties));
    }

    private static Prompt FromResponses(ResponseRequest request)
    {
        if (request.Tools?.Count > 0 || request.ToolChoice is not null && !IsEmptyToolChoice(request.ToolChoice)
            || request.Text is not null || request.Reasoning is not null || request.Prompt is not null
            || request.Store == true || request.Background == true || request.PreviousResponseId is not null
            || request.Conversation is not null) throw Unsupported();
        var options = ReadOptions(request.AdditionalProperties);
        if (request.Input?.Text is { } text) return BuildPrompt(request.Model, [("user", text)], options, request.Instructions);
        return BuildPrompt(request.Model, (request.Input?.Items ?? []).Select(item =>
        {
            if (item is not ResponseInputMessage message) throw Unsupported();
            var content = message.Content;
            return (message.Role.ToString().ToLowerInvariant(), content.Text ?? string.Join("\n", (content.Parts ?? []).Select(part => part switch
            {
                InputTextPart input => input.Text,
                OutputTextPart output when message.Role == ResponseRole.Assistant => output.Text,
                _ => throw Unsupported()
            })));
        }), options, request.Instructions);
    }

    private static bool IsEmptyToolChoice(object value) => (value is JsonElement { ValueKind: JsonValueKind.String } element
        ? element.GetString() : value as string) is "none" or "auto";

    private static Prompt FromMessages(MessagesRequest request)
    {
        if (request.Tools?.Count > 0 || request.ToolChoice?.Type is not (null or "none" or "auto")
            || request.Thinking?.Type is not (null or "disabled") || request.OutputConfig is not null
            || request.Container is not null) throw Unsupported();
        return BuildPrompt(request.Model, request.Messages.Select(message => (message.Role, MessageText(message.Content))),
            ReadOptions(request.AdditionalProperties), request.System is null ? null : MessageText(request.System));

        static string MessageText(MessagesContent content) => content.Text ?? string.Join("\n", (content.Blocks ?? [])
            .Select(block => block.Type == "text" ? block.Text : throw Unsupported()));
    }

    private static Prompt FromVercel(ChatRequest request, string model)
    {
        if (request.Tools?.Count > 0 || request.ToolChoice is not (null or "none" or "auto")
            || request.Reasoning is not null || request.ResponseFormat is not null) throw Unsupported();
        var options = ReadOptions(request.ProviderMetadata);
        var messages = request.Messages ?? [];
        var latestPrompt = messages.FindLastIndex(message => message.Role == Role.user);
        if (options.Continuation is null) options = options with { Continuation = VercelContinuation(messages, latestPrompt) };

        return BuildPrompt(model, messages.Select((message, index) =>
        {
            // Copilot owns prior conversation history. UI-only parts in old turns are not sent to Graph.
            if ((index == latestPrompt || message.Role == Role.system) && message.Parts.Any(part => part is not TextUIPart)) throw Unsupported();
            return (message.Role.ToString(), string.Join("\n", message.Parts.OfType<TextUIPart>().Select(part => part.Text)));
        }), options);
    }

    private static string? VercelContinuation(List<UIMessage> messages, int latestPrompt)
    {
        for (var index = latestPrompt - 1; index >= 0; index--)
        {
            var message = messages[index];
            if (message.Role != Role.assistant) continue;
            var metadata = message.Metadata;
            // A different model starts a new thread. A failed Copilot answer may have no finish
            // metadata, so keep looking for a completed reference or the earlier creation receipt.
            if (metadata?.GetValueOrDefault("model") is not JsonElement { ValueKind: JsonValueKind.String } model
                || model.GetString() != ModelId) break;
            if (metadata.GetValueOrDefault("providerMetadata") is JsonElement { ValueKind: JsonValueKind.Object } providers
                && providers.TryGetProperty(Id, out var copilot) && copilot.ValueKind == JsonValueKind.Object
                && copilot.TryGetProperty("continuation", out var reference)) return ReadReference(reference);
            var receipt = message.Parts.OfType<ToolInvocationPart>().LastOrDefault(tool => IsCreationActivity(tool)
                && tool is { State: "output-available", Approval: null });
            if (receipt is not null)
            {
                if (receipt.Output is JsonElement { ValueKind: JsonValueKind.Object } output && output.TryGetProperty("continuation", out reference))
                    return ReadReference(reference);
                throw new ProviderRequestException("Invalid Microsoft 365 Copilot continuation reference.");
            }
        }
        return null;
    }

    internal static bool IsCreationActivity(UIMessagePart part) => part is ToolInvocationPart { ProviderExecuted: true } tool
        && tool.ToolCallId?.StartsWith(CreationCallPrefix, StringComparison.Ordinal) == true
        && (tool.Type == $"tool-{CreationTool}" || tool.Type == "dynamic-tool" && tool.ToolName == CreationTool);

    private static Prompt BuildPrompt(string? model, IEnumerable<(string Role, string Text)> messages, Options options, string? instructions = null)
    {
        if (model != Id) throw new ProviderRequestException("Unknown Microsoft 365 Copilot model.", 404);
        var context = new List<string>();
        if (!string.IsNullOrWhiteSpace(instructions)) context.Add(instructions);
        string? text = null;
        var lastIsUser = false;
        foreach (var (role, content) in messages)
        {
            switch (role)
            {
                case "user": text = content; lastIsUser = true; break;
                case "assistant": lastIsUser = false; break;
                case "system" or "developer": if (!string.IsNullOrWhiteSpace(content)) context.Add(content); break;
                default: throw Unsupported();
            }
        }
        if (!lastIsUser || string.IsNullOrWhiteSpace(text)) throw new ProviderRequestException("Microsoft 365 Copilot requires a final user text message.");
        return new(text, context.ToArray(), options);
    }

    private static Options ReadOptions(Dictionary<string, JsonElement>? fields)
    {
        if (fields?.TryGetValue(Id, out var options) != true) return new();
        if (options.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("'copilot' must be an options object.");
        var value = new Options();
        foreach (var field in options.EnumerateObject())
            value = field.Name switch
            {
                "continuation" => value with { Continuation = ReadReference(field.Value) },
                "timeZone" when field.Value.ValueKind == JsonValueKind.String
                    && TimeZoneInfo.TryFindSystemTimeZoneById(field.Value.GetString()!, out var zone) =>
                        value with { TimeZone = TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, out var iana) ? iana : zone.Id },
                "timeZone" => throw new ProviderRequestException("'copilot.timeZone' must be a recognized time zone."),
                _ => throw new ProviderRequestException("Unsupported Microsoft 365 Copilot option.")
            };
        return value;
    }

    private static string ReadReference(JsonElement value) => value.ValueKind == JsonValueKind.String
        && value.GetString() is { Length: > 0 and <= 4096 } reference && !string.IsNullOrWhiteSpace(reference) ? reference
        : throw new ProviderRequestException("Invalid Microsoft 365 Copilot continuation reference.");

    private static ProviderRequestException Unsupported() => new("Microsoft 365 Copilot supports text chat with built-in grounding, not client tools, non-text inputs, structured output, or reasoning controls.", 422);
}
