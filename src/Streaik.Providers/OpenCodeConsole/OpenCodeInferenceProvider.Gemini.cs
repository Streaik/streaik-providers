using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.ChatCompletions.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal abstract partial class OpenCodeInferenceProvider
{
    // Reuse the Gateway's Google replay carrier. The payload is tagged and is never sent as an Interactions snapshot.
    private const string ReplayKey = GoogleGeminiProvider.InteractionReplayKey;

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!(await RequireModelAsync(request.Model, "language", ct)).Has("generate-content", "google/v1beta"))
            return await base.CompleteChatAsync(request, headers, ct);
        using var client = CreateClient();
        var (raw, _) = await NativeHttp.PostJsonAsync(client, GeminiPath(request.Model, false), GeminiRequest(request), ChatAuth(), headers, Json, ct);
        var mapper = new GeminiTurn(request.Model);
        return mapper.Chunk(raw, false).Deserialize<ChatCompletion>(Json) ?? throw new JsonException("Missing Gemini completion.");
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (!(await RequireModelAsync(request.Model, "language", ct)).Has("generate-content", "google/v1beta"))
        {
            await foreach (var item in base.StreamChatAsync(request, headers, ct)) yield return item;
            yield break;
        }
        using var client = CreateClient();
        using var outbound = new HttpRequestMessage(HttpMethod.Post, GeminiPath(request.Model, true))
            { Content = JsonContent.Create(GeminiRequest(request), options: Json) };
        ChatAuth()(outbound.Headers);
        outbound.Headers.Accept.ParseAdd("text/event-stream");
        NativeHttp.ApplyHeaders(outbound, headers);
        using var upstream = await NativeHttp.SendAsync(client, outbound, ct);
        var turn = new GeminiTurn(request.Model);
        await foreach (var item in ReadOpenCodeEventsAsync(upstream, ct))
            yield return turn.Chunk(item, true).Deserialize<ChatCompletionUpdate>(Json)!;
        yield return turn.Finish().Deserialize<ChatCompletionUpdate>(Json)!;
    }

    private JsonObject GeminiRequest(ChatCompletionOptions request)
    {
        var wire = JsonSerializer.SerializeToElement(request, Json);
        var fields = NativeMediaOptions.Read(ProviderId, request.AdditionalProperties, new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "model", "messages", "input", "contents", "stream", "stream_options", "store", "tools", "tool_choice" }, legacyMetadata: true);
        var body = ToObject(JsonSerializer.SerializeToElement(fields, Json));
        var contents = new JsonArray();
        var system = new JsonArray();
        var functions = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var message in Array(Property(wire, "messages")))
        {
            var role = String(message, "role");
            if (role is "system" or "developer") { AddContent(system, Property(message, "content")); continue; }
            if (role == "tool")
            {
                var id = String(message, "tool_call_id") ?? "";
                var name = String(message, "name") ?? functions.GetValueOrDefault(id)
                    ?? throw new ProviderRequestException("A Gemini tool result requires the matching tool call.");
                var response = ParseObject(String(message, "content"), "output");
                AddTurn("user", new JsonArray(new JsonObject { ["functionResponse"] = new JsonObject
                    { ["name"] = name, ["response"] = response } }));
                continue;
            }
            if (role is not ("user" or "assistant")) throw new ProviderRequestException("Unsupported Gemini conversation role.");
            var parts = new JsonArray();
            var snapshot = Property(message, ReplayKey);
            var toolCalls = Array(Property(message, "tool_calls")).ToArray();
            foreach (var tool in toolCalls)
                if (String(tool, "id") is { } id && String(Property(tool, "function"), "name") is { } name) functions[id] = name;

            if (role == "assistant" && String(snapshot, "api") == "generate-content" && String(snapshot, "model") == request.Model
                && Property(snapshot, "parts") is { ValueKind: JsonValueKind.Array } replay)
            {
                var ids = Array(Property(snapshot, "calls")).ToArray();
                var nativeCalls = replay.EnumerateArray().Select(part => Property(part, "functionCall")).Where(call => call.ValueKind == JsonValueKind.Object).ToArray();
                if (ids.Length != nativeCalls.Length) throw new ProviderRequestException("Invalid Gemini replay tool history.");
                for (var i = 0; i < ids.Length; i++)
                    if (ids[i].ValueKind == JsonValueKind.String && String(nativeCalls[i], "name") is { } name) functions[ids[i].GetString()!] = name;
                parts = (JsonArray)JsonNode.Parse(replay.GetRawText())!;
            }
            else
            {
                AddContent(parts, Property(message, "content"));
                foreach (var tool in toolCalls)
                {
                    var function = Property(tool, "function");
                    parts.Add(new JsonObject { ["functionCall"] = new JsonObject { ["name"] = String(function, "name"),
                        ["args"] = ParseObject(String(function, "arguments"), "input") } });
                }
            }
            AddTurn(role == "assistant" ? "model" : "user", parts);
        }
        body["contents"] = contents;
        if (system.Count > 0) body["systemInstruction"] ??= new JsonObject { ["parts"] = system };

        var config = body["generationConfig"] as JsonObject;
        if (config is null) body["generationConfig"] = config = new();
        foreach (var (source, target) in new (string, string)[] { ("temperature", "temperature"), ("top_p", "topP"), ("max_completion_tokens", "maxOutputTokens"),
            ("max_tokens", "maxOutputTokens"), ("seed", "seed"), ("frequency_penalty", "frequencyPenalty"), ("presence_penalty", "presencePenalty"), ("n", "candidateCount") })
            if (Property(wire, source) is { ValueKind: JsonValueKind.Number } value) config[target] ??= Node(value);
        var stop = Property(wire, "stop");
        if (stop.ValueKind is JsonValueKind.String or JsonValueKind.Array)
            config["stopSequences"] ??= stop.ValueKind == JsonValueKind.Array ? Node(stop) : new JsonArray(JsonValue.Create(stop.GetString()));
        var format = Property(wire, "response_format");
        if (String(format, "type") is "json_schema" or "json_object")
        {
            config["responseMimeType"] ??= "application/json";
            if (Property(Property(format, "json_schema"), "schema") is { ValueKind: JsonValueKind.Object } schema)
                config["responseJsonSchema"] ??= Node(schema);
        }

        var declarations = new JsonArray();
        foreach (var tool in Array(Property(wire, "tools")))
        {
            var function = Property(tool, "function");
            if (String(tool, "type") != "function" || String(function, "name") is not { } name)
                throw new ProviderRequestException("Gemini chat accepts function tools; send native tools in provider options.");
            var definition = new JsonObject { ["name"] = name };
            if (String(function, "description") is { } description) definition["description"] = description;
            if (Property(function, "parameters") is { ValueKind: JsonValueKind.Object } parameters) definition["parametersJsonSchema"] = Node(parameters);
            declarations.Add(definition);
        }
        // Native tools are taken from the scoped Gemini options, not interpreted as Chat Completions tools.
        var options = request.AdditionalProperties?.GetValueOrDefault(ProviderId) ?? default;
        if (Property(options, "tools") is { ValueKind: JsonValueKind.Array } nativeTools) body["tools"] = Node(nativeTools);
        if (declarations.Count > 0)
        {
            if (body["tools"] is not JsonArray tools) body["tools"] = tools = new();
            tools.Add(new JsonObject { ["functionDeclarations"] = declarations });
        }
        var choice = Property(wire, "tool_choice");
        if (body["toolConfig"] is null && choice.ValueKind is JsonValueKind.String or JsonValueKind.Object)
        {
            var function = new JsonObject { ["mode"] = choice.ValueKind == JsonValueKind.Object ? "ANY" : choice.GetString() switch
                { "none" => "NONE", "required" => "ANY", _ => "AUTO" } };
            if (String(Property(choice, "function"), "name") is { } name) function["allowedFunctionNames"] = new JsonArray(JsonValue.Create(name));
            body["toolConfig"] = new JsonObject { ["functionCallingConfig"] = function };
        }
        return body;

        void AddTurn(string role, JsonArray parts)
        {
            if (parts.Count == 0) return;
            if (contents.Count > 0 && contents[^1] is JsonObject previous && previous["role"]?.GetValue<string>() == role
                && previous["parts"] is JsonArray prior)
                foreach (var part in parts) prior.Add(part?.DeepClone());
            else contents.Add(new JsonObject { ["role"] = role, ["parts"] = parts });
        }
    }

    private static void AddContent(JsonArray parts, JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String) { parts.Add(new JsonObject { ["text"] = content.GetString() }); return; }
        foreach (var part in Array(content))
            parts.Add(String(part, "type") switch
            {
                "text" => new JsonObject { ["text"] = String(part, "text") },
                "image_url" => MediaPart(String(Property(part, "image_url"), "url"), "image/jpeg"),
                "file" => MediaPart(String(Property(part, "file"), "file_data"), "application/pdf"),
                "input_audio" => new JsonObject { ["inlineData"] = new JsonObject
                    { ["mimeType"] = "audio/" + String(Property(part, "input_audio"), "format"), ["data"] = String(Property(part, "input_audio"), "data") } },
                _ => throw new ProviderRequestException("Unsupported Gemini content part.")
            });
    }

    private static JsonObject MediaPart(string? data, string fallbackMime)
    {
        if (data is null) throw new ProviderRequestException("Missing Gemini media content.");
        var separator = data.IndexOf(";base64,", StringComparison.Ordinal);
        if (separator > 5 && data.StartsWith("data:", StringComparison.Ordinal))
            return new() { ["inlineData"] = new JsonObject { ["mimeType"] = data[5..separator], ["data"] = data[(separator + 8)..] } };
        if (Uri.TryCreate(data, UriKind.Absolute, out var url) && url.Scheme == "https" && string.IsNullOrEmpty(url.UserInfo))
            return new() { ["fileData"] = new JsonObject { ["mimeType"] = fallbackMime, ["fileUri"] = data } };
        throw new ProviderRequestException("Gemini media requires inline bytes or an HTTPS URL.");
    }

    private static JsonObject ParseObject(string? value, string fallbackName)
    {
        try { if (value is not null && JsonNode.Parse(value) is JsonObject parsed) return parsed; }
        catch (JsonException) { }
        return new() { [fallbackName] = value };
    }

    private static JsonNode? Node(JsonElement value) => JsonNode.Parse(value.GetRawText());

    private sealed class GeminiTurn(string model)
    {
        private readonly string id = "chatcmpl-" + Guid.NewGuid().ToString("N");
        private readonly long created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        private readonly Dictionary<int, List<JsonElement>> snapshots = [];
        private readonly Dictionary<int, List<string>> toolIds = [];
        private readonly Dictionary<int, string> finish = [];
        private JsonElement usage;
        private bool output;

        internal JsonObject Chunk(JsonElement raw, bool stream)
        {
            if (Property(raw, "error").ValueKind == JsonValueKind.Object) throw new IOException("OpenCode returned a Gemini generation error.");
            if (Property(raw, "usageMetadata") is { ValueKind: JsonValueKind.Object } reported) usage = reported;
            var choices = new JsonArray();
            foreach (var candidate in Array(Property(raw, "candidates")))
            {
                output = true;
                var index = Count(candidate, "index") ?? 0;
                if (!snapshots.TryGetValue(index, out var snapshot)) snapshots[index] = snapshot = [];
                if (!toolIds.TryGetValue(index, out var ids)) toolIds[index] = ids = [];
                var text = new System.Text.StringBuilder();
                var thought = new System.Text.StringBuilder();
                var tools = new JsonArray();
                foreach (var part in Array(Property(Property(candidate, "content"), "parts")))
                {
                    snapshot.Add(part);
                    if (String(part, "text") is { } token)
                        (Property(part, "thought").ValueKind == JsonValueKind.True ? thought : text).Append(token);
                    var call = Property(part, "functionCall");
                    if (String(call, "name") is not { } name) continue;
                    var toolId = String(call, "id") ?? $"{id}-{index}-{ids.Count}";
                    var tool = new JsonObject { ["type"] = "function", ["id"] = toolId, ["function"] = new JsonObject
                        { ["name"] = name, ["arguments"] = Property(call, "args") is { ValueKind: JsonValueKind.Object } args ? args.GetRawText() : "{}" } };
                    if (stream) tool["index"] = ids.Count;
                    ids.Add(toolId);
                    tools.Add(tool);
                }
                if (String(candidate, "finishReason") is { } reason) finish[index] = reason;
                var delta = new JsonObject { ["role"] = "assistant" };
                if (text.Length > 0 || !stream) delta["content"] = text.ToString();
                if (thought.Length > 0) delta["reasoning_content"] = thought.ToString();
                if (tools.Count > 0) delta["tool_calls"] = tools;
                if (!stream) delta[ReplayKey] = Capture(index);
                choices.Add(new JsonObject { ["index"] = index, [stream ? "delta" : "message"] = delta,
                    ["finish_reason"] = stream ? null : FinishReason(index) });
            }
            var chunk = Envelope(choices, stream);
            if (!stream) AddUsage(chunk);
            return chunk;
        }

        internal JsonObject Finish()
        {
            if (!output || finish.Count != snapshots.Count) throw new IOException("OpenCode ended the Gemini stream before the candidates finished.");
            var choices = new JsonArray(snapshots.Keys.Select(index => (JsonNode)new JsonObject
                { ["index"] = index, ["delta"] = new JsonObject(), ["finish_reason"] = FinishReason(index) }).ToArray());
            var chunk = Envelope(choices, true);
            if (snapshots.ContainsKey(0)) chunk[ReplayKey] = Capture(0);
            AddUsage(chunk);
            return chunk;
        }

        private JsonObject Envelope(JsonArray choices, bool stream) => new()
        { ["id"] = id, ["model"] = model, ["created"] = created, ["object"] = stream ? "chat.completion.chunk" : "chat.completion", ["choices"] = choices };

        private JsonNode? Capture(int index) => JsonSerializer.SerializeToNode(new
        { api = "generate-content", model, parts = snapshots[index], calls = toolIds[index] }, Json);

        private string FinishReason(int index) => finish.GetValueOrDefault(index) switch
        {
            "MAX_TOKENS" => "length", "SAFETY" or "BLOCKLIST" or "PROHIBITED_CONTENT" or "RECITATION" => "content_filter",
            _ => toolIds[index].Count > 0 ? "tool_calls" : "stop"
        };

        private void AddUsage(JsonObject body)
        {
            if (usage.ValueKind != JsonValueKind.Object) return;
            var wire = ToObject(usage);
            wire["prompt_tokens"] = Count(usage, "promptTokenCount");
            var total = Count(usage, "totalTokenCount");
            var input = Count(usage, "promptTokenCount");
            wire["completion_tokens"] = total is { } sum && input is { } prompt && sum >= prompt ? sum - prompt : Count(usage, "candidatesTokenCount");
            wire["total_tokens"] = total;
            if (Count(usage, "cachedContentTokenCount") is { } cached) wire["prompt_tokens_details"] = new JsonObject { ["cached_tokens"] = cached };
            if (Count(usage, "thoughtsTokenCount") is { } thoughts) wire["completion_tokens_details"] = new JsonObject { ["reasoning_tokens"] = thoughts };
            body["usage"] = wire;
            body["usageMetadata"] = Node(usage);
        }

        private static int? Count(JsonElement value, string field)
            => Property(value, field) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var count) ? count : null;
    }
}
