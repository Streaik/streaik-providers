using System.Text.Json;
using Streaik.ChatCompletions.Models;
using Streaik.Responses;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.OrqAgentRuntime;

public sealed partial class OrqAgentRuntimeProvider
{
    private static readonly string[] NativeFields = ["inputs", "context", "identity", "file_ids", "metadata", "documents",
        "invoke_options", "extra_params", "thread", "knowledge_filter", "prefix_messages"];
    private static readonly HashSet<string> RoutingFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "key", "model", "deployment", "deployment_key", "stream", "messages", "input", "store", "background",
        "authorization", "api-key", "api_key", "apiKey", "x-api-key", "headers", "raw", "retrievals", "deploymentKey", "providerOptions", "providerMetadata"
    };

    private static Dictionary<string, object?> InvokeBody(ChatCompletionOptions request, bool stream)
    {
        var wire = Element(request, Json);
        var native = NativeOptions(request.AdditionalProperties);
        return InvokeBody(request.Model, stream, Property(wire, "messages"), native, Object(Property(wire, "metadata")), new()
        {
            ["temperature"] = request.Temperature, ["topP"] = request.TopP, ["maxTokens"] = request.MaxCompletionTokens ?? request.MaxTokens,
            ["responseFormat"] = request.ResponseFormat, ["parallel_tool_calls"] = request.ParallelToolCalls,
            ["tools"] = request.Tools?.Any() == true ? request.Tools : null,
            ["tool_choice"] = Present(Property(wire, "tool_choice")), ["reasoning_effort"] = request.ReasoningEffort,
            ["stop"] = request.Stop, ["n"] = request.NumberOfChoices, ["frequency_penalty"] = request.FrequencyPenalty,
            ["presence_penalty"] = request.PresencePenalty, ["seed"] = request.Seed, ["logprobs"] = request.Logprobs,
            ["top_logprobs"] = request.TopLogprobs, ["logit_bias"] = request.LogitBias
        }, request.StreamOptions?.IncludeUsage);
    }

    private static Dictionary<string, object?> InvokeBody(ResponseRequest request, bool stream)
    {
        var wire = Element(request, ResponseJson.Default);
        var native = NativeOptions(request.AdditionalProperties);
        var metadata = request.Metadata is null ? default : Element(request.Metadata);
        return InvokeBody(request.Model, stream, ResponseMessages(request), native, Object(metadata), new()
        {
            ["temperature"] = request.Temperature, ["topP"] = request.TopP, ["maxTokens"] = request.MaxOutputTokens,
            ["responseFormat"] = request.Text, ["parallel_tool_calls"] = request.ParallelToolCalls,
            ["tools"] = request.Tools?.Count > 0 ? request.Tools.Select(ResponseTool).ToArray() : null,
            ["tool_choice"] = Present(Property(wire, "tool_choice")), ["max_tool_calls"] = request.MaxToolCalls,
            ["top_logprobs"] = request.TopLogprobs, ["reasoning_effort"] = request.Reasoning?.Effort
        });
    }

    private static Dictionary<string, object?> NativeOptions(Dictionary<string, JsonElement>? extensions)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (extensions is null) return result;
        foreach (var field in NativeFields)
            if (extensions.TryGetValue(field, out var value)) result[field] = value;
        foreach (var envelope in new[] { "providerMetadata", "providerOptions" })
            if (extensions.TryGetValue(envelope, out var options) && Property(options, Id) is { ValueKind: not JsonValueKind.Undefined } scoped)
                Merge(scoped);
        if (extensions.TryGetValue(Id, out var direct)) Merge(direct);
        return result;

        void Merge(JsonElement options)
        {
            if (options.ValueKind != JsonValueKind.Object) throw new ProviderRequestException($"{Id} options must be an object.");
            foreach (var field in options.EnumerateObject())
                if (!RoutingFields.Contains(field.Name) && !field.Name.Equals(Id, StringComparison.OrdinalIgnoreCase)) result[field.Name] = field.Value;
        }
    }

    private static Dictionary<string, object?> InvokeBody(string? key, bool stream, object messages, Dictionary<string, object?> native,
        Dictionary<string, object?> metadata, Dictionary<string, object?> settings, bool? includeUsage = null)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new ProviderRequestException("An Orq deployment key is required.");
        native["key"] = key;
        native["stream"] = stream;
        native["messages"] = messages;
        if (metadata.Count > 0)
        {
            foreach (var (name, value) in ObjectOption(native, "metadata")) metadata[name] = value;
            native["metadata"] = metadata;
        }
        var extra = ObjectOption(native, "extra_params");
        foreach (var name in extra.Keys.Where(RoutingFields.Contains).ToArray()) extra.Remove(name);
        foreach (var (name, value) in settings)
            if (value is not null) extra[name] = value;
        if (extra.Count > 0 || native.GetValueOrDefault("extra_params") is JsonElement { ValueKind: JsonValueKind.Object })
            native["extra_params"] = extra;

        if (native.GetValueOrDefault("invoke_options") is not JsonElement { ValueKind: JsonValueKind.Null })
        {
            var invoke = ObjectOption(native, "invoke_options");
            invoke.TryAdd("include_usage", includeUsage ?? true);
            invoke.TryAdd("include_retrievals", true);
            native["invoke_options"] = invoke;
        }
        return native;
    }

    private static Dictionary<string, object?> ObjectOption(Dictionary<string, object?> options, string field)
        => options.TryGetValue(field, out var raw) && raw is JsonElement { ValueKind: not JsonValueKind.Null } value
            ? value.ValueKind == JsonValueKind.Object ? Object(value) : throw new ProviderRequestException($"Orq '{field}' must be an object.") : [];

    private static object[] ResponseMessages(ResponseRequest request)
    {
        var messages = new List<object>();
        Dictionary<string, object?>? pendingReasoning = null;
        if (request.Instructions is { Length: > 0 } instructions) messages.Add(new { role = "system", content = instructions });
        if (request.Input?.Text is { } text) messages.Add(new { role = "user", content = text });
        foreach (var item in request.Input?.Items ?? [])
        {
            switch (item)
            {
                case ResponseInputMessage message:
                    var wire = Element<ResponseInputItem>(message, ResponseJson.Default);
                    var content = Property(wire, "content");
                    var mapped = Object(wire);
                    mapped.Remove("type");
                    if (content.ValueKind == JsonValueKind.Array) mapped["content"] = Array(content).Select(ResponseContent).ToArray();
                    Add(mapped, message.Role == ResponseRole.Assistant);
                    break;
                case ResponseFunctionCallItem call:
                    Add(new() { ["role"] = "assistant", ["tool_calls"] = new[] { new { id = call.CallId, type = "function",
                        function = new { name = call.Name, arguments = call.Arguments } } } }, assistant: true);
                    break;
                case ResponseFunctionCallOutputItem output:
                    FlushReasoning();
                    var raw = Property(Element<ResponseInputItem>(output, ResponseJson.Default), "output");
                    messages.Add(new { role = "tool", tool_call_id = output.CallId, content = JsonText(raw) });
                    break;
                case ResponseReasoningItem reasoning:
                    // Summary text is display-only, but native signed reasoning can be replayed.
                    if (reasoning.AdditionalProperties?.TryGetValue(Id, out var replay) == true && replay.ValueKind == JsonValueKind.Object
                        && String(replay, "deploymentKey") == request.Model)
                    {
                        FlushReasoning();
                        pendingReasoning = new() { ["role"] = "assistant" };
                        foreach (var field in new[] { "reasoning", "reasoning_signature", "redacted_reasoning" })
                            if (Present(Property(replay, field)) is { } value) pendingReasoning[field] = value;
                    }
                    break;
                default:
                    throw new ProviderRequestException("This Responses input item has no Orq deployment mapping.", 422);
            }
        }
        FlushReasoning();
        if (messages.Count == 0) messages.Add(new { role = "user", content = "" });
        return [.. messages];

        void Add(Dictionary<string, object?> message, bool assistant)
        {
            if (assistant && pendingReasoning is not null)
            {
                foreach (var (name, value) in pendingReasoning) message.TryAdd(name, value);
                pendingReasoning = null;
            }
            else FlushReasoning();
            messages.Add(message);
        }

        void FlushReasoning()
        {
            if (pendingReasoning?.Count > 1) messages.Add(pendingReasoning);
            pendingReasoning = null;
        }
    }

    private static object ResponseContent(JsonElement part)
    {
        var fields = Object(part);
        switch (String(part, "type"))
        {
            case "input_text": case "output_text":
                fields["type"] = "text";
                fields.Remove("annotations");
                return fields;
            case "input_image":
                fields.Remove("type");
                fields.Remove("image_url");
                fields.Remove("file_id");
                fields["url"] = String(part, "image_url") ?? String(part, "file_id");
                return new { type = "image_url", image_url = fields };
            case "input_file":
                fields.Remove("type");
                return new { type = "file", file = fields };
            default: return part;
        }
    }

    private static object ResponseTool(ResponseToolDefinition tool)
    {
        var wire = Element(tool, ResponseJson.Default);
        if (tool.Type != "function" || Property(wire, "function").ValueKind == JsonValueKind.Object) return wire;
        var function = Object(wire);
        function.Remove("type");
        return new { type = "function", function };
    }

    private static Dictionary<string, object?> Object(JsonElement value)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (value.ValueKind == JsonValueKind.Object)
            foreach (var field in value.EnumerateObject()) result[field.Name] = field.Value;
        return result;
    }

    private static JsonElement Element<T>(T value, JsonSerializerOptions? options = null) => JsonSerializer.SerializeToElement(value, options ?? Json);
    private static JsonElement? Present(JsonElement value) => value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? null : value;
    private static string? JsonText(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Undefined or JsonValueKind.Null => null,
        JsonValueKind.String => value.GetString(),
        _ => value.GetRawText()
    };
}
