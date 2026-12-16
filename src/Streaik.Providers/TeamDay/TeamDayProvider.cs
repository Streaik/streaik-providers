using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.TeamDay;

public static class TeamDayRegistration
{
    public static IServiceCollection AddTeamDay(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, TeamDayProvider.Id, "https://us.teamday.ai/api/v1/");
        return services.AddProvider<TeamDayProvider>(TeamDayProvider.Id);
    }
}

internal sealed class TeamDayProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "teamday";
    internal const string ReceiptPrefix = "teamday-session-", SessionTool = "teamday_session";
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase) { "model", "message", "stream" };
    private static readonly string[] SessionFields = ["spaceId", "chatId", "sessionId"];

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 0 } key) yield break;
        using var client = clients.CreateClient(Id);
        var result = await NativeHttp.GetAsync<JsonElement>(client, "agents", NativeHttp.Bearer(key), ct);
        if (Property(result, "agents") is not { ValueKind: JsonValueKind.Array } agents) throw new JsonException("Missing TeamDay agents.");
        foreach (var agent in agents.EnumerateArray())
            if (String(agent, "id") is { } id && ValidId(id))
                yield return new() { Id = id, Name = String(agent, "name") ?? id, Description = String(agent, "description"),
                    OwnedBy = "TeamDay", Type = "language", Tags = ["agent"] };
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = Payload(request, false);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var raw = await NativeHttp.PostAsync<object, JsonElement>(client, Path(request.Model), payload, NativeHttp.Bearer(key), headers, Json, ct);
        var wire = new AgentResponses(request.Model!, Id);
        var references = References(payload);
        ReadReferences(raw, references, key);
        var metadata = Metadata(request.Model, references, NativeMediaOptions.SafeResult(raw, key));
        if (Property(raw, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.False)
            || Property(raw, "success").ValueKind == JsonValueKind.False)
            return wire.Failed(metadata, SafeError(raw, key)).Response;
        var text = String(raw, "result") ?? throw new JsonException("Missing TeamDay result.");
        wire.Add(wire.Message(text));
        if (HasSession(references)) wire.Add(Receipt(metadata));
        return wire.Complete(metadata, Usage(raw));
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var payload = Payload(request, true);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var message = NativeHttp.Post(Path(request.Model), payload, NativeHttp.Bearer(key), headers, Json, "text/event-stream");
        using var response = await NativeHttp.SendAsync(client, message, ct);
        var wire = new AgentResponses(request.Model!, Id);
        var references = References(payload);
        var events = new List<object>();
        var length = 0L;
        var text = new StringBuilder();
        int? index = null;
        yield return wire.Created();
        await foreach (var (name, data) in NativeHttp.ReadNamedSseAsync(response, ct))
        {
            if (data.Equals("[DONE]", StringComparison.OrdinalIgnoreCase)) break;
            if ((length += data.Length) > 8_000_000 || events.Count >= 8192) throw new IOException("TeamDay stream exceeds the size limit.");
            var raw = JsonSerializer.Deserialize<JsonElement>(data, Json);
            if (raw.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid TeamDay event.");
            var type = (name is null or "message" ? String(raw, "type") ?? name : name)?.ToLowerInvariant();
            events.Add(new { @event = name, data = NativeMediaOptions.SafeResult(raw, key) });
            if (type is "meta" or "result") ReadReferences(raw, references, key);
            if (type == "error")
            {
                yield return wire.Failed(Metadata(request.Model, references, events), SafeError(raw, key));
                yield break;
            }

            var delta = type == "result" ? (text.Length == 0 ? String(raw, "result") : null)
                : type == "meta" ? null : String(Property(raw, "delta"), "text") ?? StreamText(Property(raw, "content"));
            if (!string.IsNullOrEmpty(delta))
            {
                if (index is null)
                {
                    index = wire.NextIndex;
                    foreach (var part in wire.StartText()) yield return part;
                }
                text.Append(delta);
                yield return wire.TextDelta(index.Value, delta);
            }
            if (type != "result") continue;
            if (index is { } slot)
                foreach (var part in wire.EndText(slot, text.ToString())) yield return part;
            var metadata = Metadata(request.Model, references, events);
            if (HasSession(references))
                foreach (var part in wire.Tool(Receipt(metadata))) yield return part;
            yield return wire.Finished(metadata, Usage(raw));
            yield break;
        }
        throw new IOException("TeamDay stream ended before the result event.");
    }

    private static Dictionary<string, JsonElement> Payload(ResponseRequest request, bool stream)
    {
        _ = Path(request.Model);
        var choice = request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } value ? value.GetString() : request.ToolChoice as string;
        if (request.Tools?.Any() == true || request.ToolChoice is not null && choice is not ("none" or "auto"))
            throw new ProviderRequestException("TeamDay runs the deployed agent's tools, not client tools.", 422);

        var payload = AgentWireMetadata.ScopedOptions(request, Id, Reserved);
        if (payload.Keys.Any(name => SessionFields.Any(field => name != field && name.Equals(field, StringComparison.OrdinalIgnoreCase))))
            throw new ProviderRequestException("Use the exact TeamDay field names spaceId, chatId, and sessionId.");
        var prior = AgentWireMetadata.Receipt(request, Id, SessionTool, ReceiptPrefix, "agentId");
        if (String(prior, "agentId") is { } agent && agent != request.Model)
            throw new ProviderRequestException("TeamDay history belongs to a different agent.", 422);
        var legacy = request.Metadata is null ? default : JsonSerializer.SerializeToElement(request.Metadata, Json);
        foreach (var field in SessionFields)
        {
            var id = String(Property(legacy, Id), field) ?? String(legacy, $"teamday:{field}");
            var replay = String(prior, field);
            if (payload.TryGetValue(field, out var explicitValue))
                id = explicitValue.ValueKind == JsonValueKind.String ? explicitValue.GetString() : throw new ProviderRequestException($"TeamDay {field} must be a string.");
            if (replay is not null && id is not null && id != replay)
                throw new ProviderRequestException($"TeamDay {field} does not match the session receipt.", 422);
            if ((id ?? replay) is not { } selected) continue;
            if (!ValidId(selected)) throw new ProviderRequestException($"Invalid TeamDay {field}.");
            NativeMediaOptions.Set(payload, field, selected);
        }

        var messages = request.Input?.Items?.OfType<ResponseInputMessage>().ToArray() ?? [];
        var lines = new List<string>();
        if (request.Instructions is { Length: > 0 } instructions) lines.Add("system: " + instructions);
        if (request.Input?.Text is { Length: > 0 } input) lines.Add("user: " + input);
        else if (HasSession(payload))
        {
            if (messages.LastOrDefault() is { Role: ResponseRole.User } latest) lines.Add("user: " + MessageText(latest));
        }
        else
            lines.AddRange(messages.Select(message => $"{(message.Role == ResponseRole.Developer ? "system" : message.Role.ToString().ToLowerInvariant())}: {MessageText(message)}"));
        if (!lines.Any(line => line.StartsWith("user: ", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(line[6..])))
            throw new ProviderRequestException("TeamDay requires a user message.");
        if (request.Text is { } text && Property(JsonSerializer.SerializeToElement(text, Json), "format") is { ValueKind: JsonValueKind.Object } format)
        {
            if (String(format, "type") == "json_schema")
            {
                var schema = Property(format, "schema");
                if (schema.ValueKind is not (JsonValueKind.Object or JsonValueKind.True or JsonValueKind.False))
                    throw new ProviderRequestException("TeamDay requires a valid JSON schema for structured output.");
                lines.Add("Return JSON only, matching this schema: " + schema.GetRawText());
            }
            else if (String(format, "type") == "json_object") lines.Add("Return a JSON object only.");
        }
        NativeMediaOptions.Set(payload, "message", string.Join("\n\n", lines));
        NativeMediaOptions.Set(payload, "stream", stream);
        return payload;
    }

    private static string MessageText(ResponseInputMessage message) => message.Content.Text ?? string.Join('\n', (message.Content.Parts ?? []).Select(part => part switch
    {
        InputTextPart input => input.Text, OutputTextPart output => output.Text,
        InputImagePart image => image.ImageUrl ?? image.FileId ?? "[input_image]",
        InputFilePart file => file.FileUrl ?? file.FileId ?? file.Filename ?? "[input_file]",
        _ => throw new ProviderRequestException("TeamDay cannot interpret this message content.", 422)
    }));
    private static string? StreamText(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Array => string.Concat(value.EnumerateArray().Select(item => String(item, "text") ?? StreamText(item))),
        JsonValueKind.Object => String(value, "text") ?? StreamText(Property(value, "content")),
        _ => null
    };
    private static bool ValidId([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? value) => value is { Length: > 0 and <= 256 } && value is not ("." or "..")
        && !value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '/' or '\\');
    private static string Path(string? id) => ValidId(id) ? $"agents/{Uri.EscapeDataString(id)}/execute" : throw new ProviderRequestException("Invalid TeamDay agent ID.");
    private static bool HasSession<T>(Dictionary<string, T> fields) => fields.ContainsKey("sessionId") || fields.ContainsKey("chatId");
    private static Dictionary<string, object> References(Dictionary<string, JsonElement> payload)
        => payload.Where(p => SessionFields.Contains(p.Key)).ToDictionary(p => p.Key, p => (object)p.Value.GetString()!);
    private static void ReadReferences(JsonElement body, Dictionary<string, object> references, string key)
    {
        foreach (var name in SessionFields.Append("executionId"))
            if (String(body, name) is { } id && ValidId(id) && ProviderErrorText.Sanitize(id, [key]) == id) references[name] = id;
    }
    private static Dictionary<string, object> Metadata(string? agent, Dictionary<string, object> references, object raw)
        => new(references) { ["agentId"] = agent!, ["raw"] = raw };
    private static ResponseMcpCallItem Receipt(Dictionary<string, object> metadata)
        => AgentWireMetadata.Activity(Id, ReceiptPrefix + Guid.NewGuid().ToString("N"), SessionTool,
            JsonSerializer.SerializeToElement(metadata.Where(item => item.Key != "raw").ToDictionary(), Json));
    private static string SafeError(JsonElement raw, string key)
        => ProviderErrorText.Sanitize(ProviderErrorText.FromJson(raw) ?? String(raw, "message"), [key]) ?? "TeamDay execution failed.";
    private static ResponseUsage? Usage(JsonElement body)
    {
        var usage = Property(body, "usage");
        var input = ProviderModelJson.ReadInt32(usage, "input_tokens");
        var output = ProviderModelJson.ReadInt32(usage, "output_tokens");
        if (input is not >= 0 || output is not >= 0 || (long)input.Value + output.Value > int.MaxValue) return null;
        return new() { InputTokens = input.Value, OutputTokens = output.Value, TotalTokens = ProviderModelJson.ReadInt32(usage, "total_tokens") ?? input.Value + output.Value };
    }
}
