using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.ChatCompletions.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class ZaiProvider
{
    private const string AgentPath = "v1/agents";
    private const int AssetLimit = 25 * 1024 * 1024;
    private static readonly HashSet<string> AgentControls = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "agent_id", "messages", "stream", "stream_options", "tools", "tool_choice", "parallel_tool_calls",
        "response_format", "store", "metadata", "async_id"
    };
    private static readonly string[] TranslationVariables = ["source_lang", "target_lang", "glossary", "strategy", "strategy_config"];

    private static Dictionary<string, JsonElement> AgentPayload(string agent, IEnumerable<JsonElement> userContent,
        IReadOnlyDictionary<string, JsonElement>? options, bool stream)
    {
        var body = NativeMediaOptions.Read(Id, options, AgentControls);
        string[] variables = agent switch { Translation => TranslationVariables, Vidu => ["template"], _ => [] };
        var custom = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (body.Remove("custom_variables", out var supplied))
        {
            if (supplied.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("Z.AI custom_variables must be an object.");
            foreach (var field in supplied.EnumerateObject()) custom[field.Name] = field.Value;
        }
        foreach (var field in variables)
            if (body.Remove(field, out var value)) custom.TryAdd(field, value);

        var messages = new List<object>();
        var hasImage = false;
        var content = agent == Slides && body.ContainsKey("conversation_id") ? userContent.TakeLast(1) : userContent;
        foreach (var input in content)
        {
            var parts = new List<object>();
            foreach (var part in Items(input))
            {
                var type = String(part, "type");
                if (part.ValueKind == JsonValueKind.String || type == "text")
                {
                    var text = part.ValueKind == JsonValueKind.String ? part.GetString() : String(part, "text");
                    if (!string.IsNullOrWhiteSpace(text)) parts.Add(new { type = "text", text });
                }
                else if (type == "image_url" && agent == Vidu)
                {
                    var image = Property(part, "image_url");
                    var url = image.ValueKind == JsonValueKind.String ? image.GetString() : String(image, "url");
                    if (string.IsNullOrWhiteSpace(url)) throw new ProviderRequestException("Z.AI requires an image URL.", 422);
                    hasImage = true;
                    parts.Add(new { type = "image_url", image_url = VideoImageUrl(new VideoFile { Data = url }) });
                }
                else throw new ProviderRequestException("This Z.AI agent does not support the supplied message part.", 422);
            }
            if (parts.Count > 0) messages.Add(new { role = "user", content = parts });
        }
        if (messages.Count == 0) throw new ProviderRequestException("A Z.AI agent requires user content.", 422);
        if (agent == Vidu && (!hasImage || custom.GetValueOrDefault("template") is not { ValueKind: JsonValueKind.String } template
            || template.GetString() is not ("french_kiss" or "bodyshake" or "sexy_me")))
            throw new ProviderRequestException("The Z.AI Special Effects Video agent requires an image and a supported template.", 422);

        NativeMediaOptions.Set(body, "agent_id", agent);
        NativeMediaOptions.Set(body, "messages", messages);
        if (custom.Count > 0) NativeMediaOptions.Set(body, "custom_variables", custom);
        if (agent != Vidu) NativeMediaOptions.Set(body, "stream", stream);
        return body;
    }

    private static Dictionary<string, JsonElement> AgentPayload(ChatCompletionOptions request, bool stream)
    {
        if (request.Tools?.Any() == true || request.Functions?.Any() == true || request.FunctionCall is not null
            || request.ToolChoiceOption is not (null or ChatCompletionToolChoiceMode { Mode: "none" or "auto" })) throw UnsupportedAgentTools();
        var messages = request.Messages.Where(message => message.Role == "user")
            .Select(message => JsonSerializer.SerializeToElement(message.Content, Json));
        return AgentPayload(request.Model[AgentPrefix.Length..], messages, request.AdditionalProperties, stream);
    }

    private static ProviderRequestException UnsupportedAgentTools() => new("Z.AI agents do not accept client tools.", 422);

    private async IAsyncEnumerable<JsonElement> ReadAgentAsync(string agent, Dictionary<string, JsonElement> payload,
        IReadOnlyDictionary<string, string> headers, string key, bool stream, [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, AgentPath) { Content = JsonContent.Create(payload, options: Json) };
        request.Headers.Authorization = new("Bearer", key);
        request.Headers.Accept.ParseAdd(stream && agent != Vidu ? "text/event-stream" : "application/json");
        NativeHttp.ApplyHeaders(request, headers);
        using var monitoring = CancellationTokenSource.CreateLinkedTokenSource(ct);
        monitoring.CancelAfter(TimeSpan.FromMinutes(15));
        var token = monitoring.Token;
        using var response = await NativeHttp.SendAsync(client, request, token);
        if (agent != Vidu && response.Content.Headers.ContentType?.MediaType == "text/event-stream")
        {
            var hasFinish = false;
            await foreach (var frame in NativeHttp.ReadSseAsync<JsonElement>(response, Json, _ => false, token, () => hasFinish))
            {
                ValidateAgentFrame(frame, agent);
                hasFinish |= Finish(frame) is not (null or "tool_calls") || ErrorMessage(frame, key) is not null;
                yield return frame;
                if (ErrorMessage(frame, key) is not null) yield break;
            }
            yield break;
        }

        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, token);
        ValidateAgentFrame(raw, agent);
        yield return raw;
        if (agent != Vidu || ErrorMessage(raw, key) is not null || String(raw, "status") == "success") yield break;
        var asyncId = String(raw, "async_id");
        if (string.IsNullOrWhiteSpace(asyncId) || asyncId.Length > 256 || String(raw, "status") != "pending")
            throw new JsonException("Z.AI returned no pending video task reference.");
        string? previous = raw.GetRawText();
        while (true)
        {
            raw = await NativeHttp.PostAsync<object, JsonElement>(client, AgentPath + "/async-result",
                new { agent_id = Vidu, async_id = asyncId }, Bearer(key), headers, Json, token);
            ValidateAgentFrame(raw, agent);
            if (String(raw, "async_id") is { } returned && returned != asyncId) throw new JsonException("Z.AI returned a different video task.");
            var status = String(raw, "status");
            if (status is "success" or "failed" || ErrorMessage(raw, key) is not null)
            {
                yield return raw;
                yield break;
            }
            if (status != "pending") throw new JsonException("Z.AI returned an unknown video task status.");
            var serialized = raw.GetRawText();
            if (previous != serialized) yield return raw;
            previous = serialized;
            await Task.Delay(TimeSpan.FromSeconds(2), token);
        }
    }

    private static void ValidateAgentFrame(JsonElement raw, string agent)
    {
        if (raw.ValueKind != JsonValueKind.Object || String(raw, "agent_id") is { } id && id != agent)
            throw new JsonException("Z.AI returned an invalid agent response.");
    }

    private static IEnumerable<JsonElement> Items(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Array => value.EnumerateArray(),
        JsonValueKind.Object or JsonValueKind.String => [value],
        _ => []
    };

    private static IEnumerable<(string? Phase, JsonElement Content)> AgentContent(JsonElement raw)
    {
        foreach (var choice in Array(Property(raw, "choices")))
        {
            var messages = Property(choice, "messages");
            if (messages.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) messages = Property(choice, "message");
            if (messages.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) messages = Property(choice, "delta");
            foreach (var message in Items(messages))
                foreach (var content in Items(Property(message, "content")))
                    yield return (String(message, "phase"), content);
        }
    }

    private static string? Finish(JsonElement raw) => Array(Property(raw, "choices"))
        .Select(choice => String(choice, "finish_reason")).FirstOrDefault(reason => !string.IsNullOrEmpty(reason));

    private async Task<FileUIPart> DownloadAgentVideoAsync(string url, int ordinal, CancellationToken ct)
    {
        using var delivery = CreateClient(Assets);
        using var timeout = AssetTimeout(ct);
        var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url, "video/mp4", AssetLimit, timeout.Token);
        if (mime != "video/mp4") throw new IOException("Unexpected Z.AI video format.");
        return new() { MediaType = mime, Filename = $"zai-effect-{ordinal}.mp4", Url = $"data:{mime};base64,{data}" };
    }
}
