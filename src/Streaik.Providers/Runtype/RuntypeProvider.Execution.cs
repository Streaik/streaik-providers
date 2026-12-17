using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Responses;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Runtype;

internal sealed partial class RuntypeProvider
{
    private static readonly HashSet<string> NoReservedOptions = new(StringComparer.OrdinalIgnoreCase);

    private static bool Detached(Dictionary<string, JsonElement> options, IReadOnlyDictionary<string, string> headers)
        => Header(headers, "Prefer") is { } prefer
            ? prefer.Split(',', StringSplitOptions.TrimEntries).Any(v => v.Equals("respond-async", StringComparison.OrdinalIgnoreCase))
            : options.GetValueOrDefault("respondAsync").ValueKind == JsonValueKind.True;

    private static string? Header(IReadOnlyDictionary<string, string> headers, string name)
        => headers.FirstOrDefault(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;

    private HttpRequestMessage ExecuteRequest(ResponseRequest request, Route route, Dictionary<string, JsonElement> options,
        IReadOnlyDictionary<string, string> headers, bool stream)
    {
        if (request.Tools?.Any() == true)
            throw new ProviderRequestException("Runtype executes its configured tools, not gateway client tools.", 422);
        var body = new JsonObject();
        if (options.TryGetValue("body", out var extension) && extension.ValueKind != JsonValueKind.Null)
        {
            if (extension.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("Runtype body options must be an object.", 422);
            foreach (var field in extension.EnumerateObject())
            {
                if (BodyControls.Contains(field.Name)) throw new ProviderRequestException($"Runtype body options cannot override {field.Name}.", 422);
                body[field.Name] = JsonNode.Parse(field.Value.GetRawText());
            }
        }
        foreach (var key in new[] { "durability", "tools", "options" })
            if (options.TryGetValue(key, out var value)) body[key] = JsonNode.Parse(value.GetRawText());

        var history = Option(options, "history") ?? "inline";
        if (history is not ("inline" or "stored")) throw new ProviderRequestException("Runtype history must be inline or stored.", 422);
        var conversation = Reference(request, route, options, "conversationId");
        if (history == "stored" && string.IsNullOrWhiteSpace(conversation))
            throw new ProviderRequestException("Stored Runtype history requires a conversationId.", 422);
        if (!string.IsNullOrWhiteSpace(conversation)) body["conversationId"] = conversation;
        body["history"] = history;
        body["messages"] = Messages(request, history == "stored");
        if (body["options"] is not (null or JsonObject)) throw new ProviderRequestException("Runtype execution options must be an object.", 422);
        var runtime = body["options"] as JsonObject;
        if (runtime is null) body["options"] = runtime = new JsonObject();
        foreach (var field in runtime.Select(field => field.Key).Where(key => key.Equals("streamResponse", StringComparison.OrdinalIgnoreCase)).ToArray())
            runtime.Remove(field);
        runtime["streamResponse"] = stream;

        var http = Request(HttpMethod.Post, route.AgentPath + "/execute", stream);
        http.Content = JsonContent.Create(body, options: Json);
        var detached = Detached(options, headers);
        var values = new[] { detached ? "respond-async" : null, Option(options, "idempotencyKey"), Option(options, "concurrency"), Option(options, "coalesce") };
        for (var i = 0; i < ExecutionHeaders.Length; i++)
        {
            var header = ExecutionHeaders[i];
            var value = Header(headers, header) ?? values[i];
            if (!string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl)) http.Headers.TryAddWithoutValidation(header, value);
        }
        return http;
    }

    private static JsonArray Messages(ResponseRequest request, bool stored)
    {
        var messages = new JsonArray();
        if (!stored && !string.IsNullOrWhiteSpace(request.Instructions))
            messages.Add(new JsonObject { ["role"] = "system", ["content"] = request.Instructions });

        var items = request.Input?.Items ?? [];
        if (stored) items = items.OfType<ResponseInputMessage>().LastOrDefault(m => m.Role == ResponseRole.User) is { } latest ? [latest] : [];
        var calls = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            switch (item)
            {
                case ResponseInputMessage message:
                    var role = message.Role.ToString().ToLowerInvariant();
                    if (role == "developer") role = "system";
                    var mapped = new JsonObject { ["role"] = role, ["content"] = Content(message.Content) };
                    if (message.Id is { Length: > 0 } id) mapped["id"] = id;
                    messages.Add(mapped);
                    break;
                case ResponseFunctionCallItem { CallId: { Length: > 0 } callId, Name: { Length: > 0 } name } call:
                    calls[callId] = name;
                    var last = messages.LastOrDefault() as JsonObject;
                    if (last?["role"]?.GetValue<string>() != "assistant")
                    {
                        last = new() { ["role"] = "assistant", ["content"] = "" };
                        messages.Add(last);
                    }
                    if (last["toolCalls"] is not JsonArray toolCalls) last["toolCalls"] = toolCalls = new JsonArray();
                    toolCalls.Add(new JsonObject { ["toolCallId"] = callId, ["toolName"] = name, ["args"] = ParseJson(call.Arguments) ?? new JsonObject() });
                    break;
                case ResponseFunctionCallOutputItem result when result.CallId is { } resultId && calls.TryGetValue(resultId, out var resultName):
                    var output = Property(JsonSerializer.SerializeToElement<ResponseInputItem>(result, ResponseJson.Default), "output");
                    messages.Add(new JsonObject { ["role"] = "tool", ["content"] = "", ["toolResults"] = new JsonArray(new JsonObject
                        { ["toolCallId"] = resultId, ["toolName"] = resultName, ["result"] = output.ValueKind == JsonValueKind.String
                            ? ParseJson(output.GetString()) : output.ValueKind == JsonValueKind.Undefined ? null : JsonNode.Parse(output.GetRawText()) }) });
                    break;
            }
        }
        if (request.Input?.Text is { Length: > 0 } text && !messages.OfType<JsonObject>().Any(m => m["role"]?.GetValue<string>() == "user"))
            messages.Add(new JsonObject { ["role"] = "user", ["content"] = text });
        if (!messages.OfType<JsonObject>().Any(m => m["role"]?.GetValue<string>() == "user"))
            throw new ProviderRequestException("Runtype requires a user message.", 422);
        return messages;
    }

    private static JsonNode Content(ResponseMessageContent content)
    {
        if (content.Text is { } text) return JsonValue.Create(text)!;
        var parts = content.Parts ?? [];
        if (parts.All(part => part is InputTextPart or OutputTextPart))
            return JsonValue.Create(string.Join('\n', parts.Select(part => part is InputTextPart input ? input.Text : ((OutputTextPart)part).Text)))!;
        var mapped = new JsonArray();
        foreach (var part in parts)
            mapped.Add(part switch
            {
                InputTextPart input => new JsonObject { ["type"] = "text", ["text"] = input.Text },
                OutputTextPart output => new JsonObject { ["type"] = "text", ["text"] = output.Text },
                InputFilePart { FileData: { } data } file => Attachment(data, file.Filename, null),
                InputImagePart { ImageUrl: { } url } => Attachment(url, null, "image/png"),
                InputAudioPart { AudioUrl: { } url } => Attachment(url, null, "audio/wav"),
                _ => throw new ProviderRequestException("Runtype accepts text and inline base64 attachments only.", 422)
            });
        return mapped;
    }

    private static JsonObject Attachment(string source, string? filename, string? fallback)
    {
        if (source.StartsWith("http:", StringComparison.OrdinalIgnoreCase) || source.StartsWith("https:", StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("Runtype attachments require inline base64 data.", 422);
        var data = source.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? EmbeddedAttachment.FromDataUrl(source, filename)
            : EmbeddedAttachment.FromBase64(source, fallback, filename);
        return new JsonObject { ["type"] = data.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ? "image" : "file",
            ["data"] = Convert.ToBase64String(data.Bytes), ["mimeType"] = data.MediaType, ["filename"] = filename };
    }

    private static JsonNode? ParseJson(string? value)
    {
        if (value is null) return null;
        try { return JsonNode.Parse(value); }
        catch (JsonException) { return JsonValue.Create(value); }
    }
}
