using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Twigg;

public static class TwiggRegistration
{
    public static IServiceCollection AddTwigg(this IServiceCollection services) => TwiggProvider.Register(services);
}

internal sealed partial class TwiggProvider(IHttpClientFactory clients, IProviderCredentials credentials, ISessionAgentReceipts? protection = null)
    : SessionAgentWire(Id, "Twigg", SessionTool, ReceiptPrefix, clients, credentials, protection)
{
    internal const string Id = "twigg", SessionTool = "twigg_session", ReceiptPrefix = "twigg-session-";
    internal static IServiceCollection Register(IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, Id, "https://api.twigg.ai/");
        return services.AddProvider<TwiggProvider>(Id, "Idempotency-Key");
    }
    private static readonly IReadOnlyDictionary<string, string> NoHeaders = new Dictionary<string, string>();
    private static readonly string[] TurnOptions = ["system", "max_tokens", "reasoning_effort", "response_format", "tools", "tool_choice",
        "user_metadata", "tool_execution", "wait_for_pending_tool_calls"];
    private static readonly HashSet<string> ChatOptions = ["namespace", "title", "description", "user_metadata"];

    public bool UsesScopedChatOptions => true;
    protected override bool SupportsClientTools => true;
    protected override bool IsSessionModel(string model) => model.Length is > 0 and <= 256 && !model.Any(c => char.IsControl(c) || char.IsWhiteSpace(c));
    protected override bool IsValidReference(SessionAgentReference reference) => Guid.TryParseExact(reference.Session, "D", out _);
    protected override bool CanResumeModel(SessionAgentReference reference, string model) => true; // Twigg permits switching models on a chat.

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = Client();
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "api/v1/models", NativeHttp.Bearer(key), ct);
        if (catalog.ValueKind != JsonValueKind.Array) throw new JsonException("Missing Twigg catalogue models.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in catalog.EnumerateArray())
            if (String(row, "name") is { } model && IsSessionModel(model) && seen.Add(model))
                yield return new() { Id = model, Name = Redact(String(row, "display_name") ?? model, key), OwnedBy = "Twigg", Type = "language",
                    ContextWindow = Count(row, "context_window"), MaxTokens = Count(row, "max_output_tokens") };
    }

    public override async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var turn = BuildTurn(request, headers, false);
        using var client = Client();
        using var upstream = await SubmitAsync(client, turn, false, ct);
        var result = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        var chat = ChatId(result, "chat_id");
        CheckChat(turn, chat);
        var run = ChatId(result, "run_id");
        var wire = new AgentResponses(turn.Model, Id, run);
        if (Property(result, "content") is not { ValueKind: JsonValueKind.Array } content)
            throw new JsonException("Missing Twigg turn content.");
        foreach (var block in content.EnumerateArray()) AddBlock(wire, block, run);
        wire.Add(MakeReceipt(turn, chat, run, result));
        return Terminal(wire, turn.Key, chat, run, result, []);
    }

    public override async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var turn = BuildTurn(request, headers, true);
        using var client = Client();
        using var upstream = await SubmitAsync(client, turn, true, ct);
        await foreach (var part in ReadStreamAsync(upstream, turn, ct)) yield return part;
    }

    private sealed record Turn(string Model, string Key, string? Chat, string Path, Dictionary<string, JsonElement> Body);

    private Turn BuildTurn(ResponseRequest request, IReadOnlyDictionary<string, string> headers, bool stream)
    {
        var key = Key();
        var (previous, user, approvals) = ReadTurn(request);
        if (approvals.Length != 0) throw new ProviderRequestException("Twigg does not accept MCP approvals.", 422);
        var model = request.Model!;
        var options = Options(request);
        var items = request.Input?.Items ?? [];
        var after = previous is null ? [] : items.Reverse().TakeWhile(item => item is not ResponseMcpCallItem call
            || call.ServerLabel != Id || call.Id != previous.Item).Reverse().ToArray();
        var pending = previous?.State?.Deserialize<Dictionary<string, string>>(Json) ?? new(StringComparer.Ordinal);
        var input = new List<object>();
        if (previous is null)
        {
            if (items.Reverse().TakeWhile(item => item is not ResponseInputMessage { Role: ResponseRole.Assistant } && item is not ResponseFunctionCallItem)
                .Any(item => item is ResponseFunctionCallOutputItem))
                throw new ProviderRequestException("Twigg tool results require a protected session receipt.", 422);
            if (user is not null) input.Add(Prompt(user));
            else if (request.Input?.Text is { Length: > 0 } text) input.Add(new { type = "prompt", text });
        }
        else
        {
            foreach (var item in after)
                switch (item)
                {
                    case ResponseInputMessage { Role: ResponseRole.User } message: input.Add(Prompt(message)); break;
                    case ResponseFunctionCallOutputItem output:
                        if (output.CallId is not { } id || !pending.Remove(id, out var name) || output.Name is { } suppliedName && suppliedName != name)
                            throw new ProviderRequestException("A Twigg tool result does not match an outstanding call in this session.", 422);
                        input.Add(ToolResult(output, id, name));
                        break;
                }
        }
        if (input.Count is 0 or > 128) throw new ProviderRequestException("Twigg requires 1 to 128 new prompt or tool result parts.", 422);

        var body = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (request.MaxOutputTokens is { } limit) body["max_tokens"] = Element(limit);
        var systems = items.OfType<ResponseInputMessage>().Where(item => item.Role is ResponseRole.System or ResponseRole.Developer)
            .Select(item => ReadText(item.Content)).Prepend(request.Instructions).Where(value => !string.IsNullOrWhiteSpace(value));
        var system = string.Join("\n\n", systems);
        if (system.Length > 0) body["system"] = Element(system);
        if (request.Reasoning?.Effort is { } effort) body["reasoning_effort"] = Element(effort switch { "none" => "off", "xhigh" => "x_high", _ => effort });
        if (request.Text is { } textOptions && Format(textOptions) is { } format) body["response_format"] = format;
        if (!options.ContainsKey("tools") && request.Tools is { } tools) body["tools"] = Element(tools.Select(Definition).ToArray());
        if (!options.ContainsKey("tool_choice") && request.ToolChoice is { } choice) body["tool_choice"] = Choice(choice);
        foreach (var field in TurnOptions)
            if (options.TryGetValue(field, out var value)) body[field] = value;

        var supplied = options.TryGetValue("idempotency_key", out var configured) ? configured.ValueKind == JsonValueKind.String ? configured.GetString() :
            configured.ValueKind == JsonValueKind.Null ? null : throw new ProviderRequestException("Invalid Twigg idempotency key.", 422)
            : headers.FirstOrDefault(pair => pair.Key.Equals("Idempotency-Key", StringComparison.OrdinalIgnoreCase)).Value;
        if (supplied is not null && (supplied.Length is 0 or > 128 || supplied.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '.' or '_' or '~'))))
            throw new ProviderRequestException("Invalid Twigg idempotency key.", 422);
        // A caller retrying an uncertain first submission must hit the same chat and run, even across Gateway instances.
        // Scope client-supplied keys to the same caller and credential as session receipts before addressing Twigg.
        var turnKey = supplied is null ? Guid.NewGuid().ToString("N") : Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[] { ReceiptCallerScope(), previous?.Session, supplied }))));
        body["idempotency_key"] = Element("streaik-" + turnKey);
        body["input"] = Element(input);
        body["model"] = Element(model);
        body["stream"] = Element(stream);

        if (previous is not null) return new(model, key, previous.Session, $"api/v1/chats/{previous.Session}/responses", body);
        if (options.TryGetValue("chat", out var chat) && chat.ValueKind != JsonValueKind.Null)
        {
            if (chat.ValueKind != JsonValueKind.Object || chat.EnumerateObject().Any(field => !ChatOptions.Contains(field.Name)))
                throw new ProviderRequestException("Invalid Twigg chat settings.", 422);
            body["chat"] = chat;
        }
        return new(model, key, null, $"api/v1/chats/external/streaik-{turnKey}/responses", body);
    }

    private static async Task<HttpResponseMessage> SubmitAsync(HttpClient client, Turn turn, bool stream, CancellationToken ct)
    {
        using var outbound = NativeHttp.Post(turn.Path, turn.Body, NativeHttp.Bearer(turn.Key), NoHeaders, Json,
            stream ? "text/event-stream" : "application/json");
        return await NativeHttp.SendAsync(client, outbound, ct, ErrorMessage);
    }

    private static object Prompt(ResponseInputMessage message)
    {
        var (text, media) = ReadParts(message.Content.Parts, message.Content.Text);
        return new { type = "prompt", text, media };
    }

    private static object ToolResult(ResponseFunctionCallOutputItem output, string id, string name)
    {
        var text = output.Output;
        object[]? media = null;
        if (output.StructuredOutput is { } value)
        {
            if (value.ValueKind == JsonValueKind.Array && value.EnumerateArray().All(item => String(item, "type") is "input_text" or "input_image" or "input_file"))
                (text, media) = ReadParts(value.Deserialize<ResponseContentPart[]>(ResponseJson.Default), null);
            else text = value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
        }
        return new { type = "tool_result", tool_use_id = id, tool_name = name, text, media, is_error = output.Status == "failed" };
    }

    private static (string Text, object[]? Media) ReadParts(IReadOnlyList<ResponseContentPart>? parts, string? plain)
    {
        var text = new List<string>();
        var media = new List<object>();
        if (plain is not null) text.Add(plain);
        foreach (var part in parts ?? [])
        {
            if (part is InputTextPart value) { text.Add(value.Text); continue; }
            var file = part switch
            {
                InputImagePart { ImageUrl: { } image } => Attachment(image, null),
                InputFilePart { FileData: { } data } input => Attachment(data, input.Filename),
                InputFilePart { FileUrl: { } url } input => Attachment(url, input.Filename),
                _ => throw new ProviderRequestException("Twigg requires inline image or file data.", 422)
            };
            media.Add(new { mime = file.MediaType, filename = file.Filename, data_base64 = Convert.ToBase64String(file.Bytes) });
        }
        return (string.Join('\n', text), media.Count == 0 ? null : media.ToArray());
    }

    private static EmbeddedAttachment Attachment(string data, string? name) => data.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
        ? EmbeddedAttachment.FromDataUrl(data, name) : Uri.TryCreate(data, UriKind.Absolute, out _)
            ? throw new ProviderRequestException("Twigg accepts inline attachments, not remote URLs.", 422)
            : EmbeddedAttachment.FromBase64(data, name?.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) == true ? "application/pdf" : null, name);

    private static string ReadText(ResponseMessageContent content) => content.Text ?? string.Join('\n', (content.Parts ?? [])
        .Select(part => part is InputTextPart value ? value.Text : throw new ProviderRequestException("Twigg system instructions must be text.", 422)));

    private static object Definition(ResponseToolDefinition tool)
    {
        var data = Element(tool);
        if (tool.Type != "function" || String(data, "name") is not { Length: > 0 } name)
            throw new ProviderRequestException("Twigg accepts named client function tools.", 422);
        var schema = Property(data, "parameters");
        var strict = Property(data, "strict");
        return new { name, description = String(data, "description"),
            input_schema = schema.ValueKind == JsonValueKind.Object ? schema : Element(new { type = "object", properties = new { } }),
            strict = strict.ValueKind is JsonValueKind.True or JsonValueKind.False ? (bool?)strict.GetBoolean() : null };
    }

    private static JsonElement Choice(object choice)
    {
        var data = Element(choice);
        if (data.ValueKind == JsonValueKind.String && data.GetString() is "auto" or "none" or "required") return data;
        if (String(data, "type") is "function" or "tool" && (String(data, "name") ?? String(Property(data, "function"), "name")) is { Length: > 0 } name)
            return Element(new { type = "tool", name });
        throw new ProviderRequestException("Unsupported Twigg tool choice.", 422);
    }

    private static JsonElement? Format(object config)
    {
        var format = Property(Element(config), "format");
        return String(format, "type") switch
        {
            null => null,
            "text" => Element(new { type = "text" }),
            "json_schema" when Property(format, "json_schema").ValueKind == JsonValueKind.Object => format,
            "json_schema" => Element(new { type = "json_schema", json_schema = format.EnumerateObject().Where(field => field.Name != "type")
                .ToDictionary(field => field.Name, field => field.Value) }),
            _ => throw new ProviderRequestException("Twigg accepts text or JSON Schema output formats.", 422)
        };
    }

    private static string? ErrorMessage(JsonElement raw) => String(Property(raw, "error"), "message") ?? String(raw, "message");
    private static string RequiredString(JsonElement raw, string field) => String(raw, field) ?? throw new JsonException($"Missing Twigg {field}.");
    private static string ChatId(JsonElement raw, string field) => RequiredString(raw, field) is var id && Guid.TryParseExact(id, "D", out _)
        ? id : throw new JsonException($"Invalid Twigg {field}.");
    private static void CheckChat(Turn turn, string chat)
    {
        if (turn.Chat is { } expected && !string.Equals(expected, chat, StringComparison.OrdinalIgnoreCase))
            throw new JsonException("Twigg returned a different chat ID.");
    }
    private static int? Count(JsonElement raw, string field) => Number(raw, field) is long count && count <= int.MaxValue ? (int)count : null;
}
