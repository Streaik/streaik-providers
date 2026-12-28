using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.JassieAI;

public static class JassieAIRegistration
{
    public static IServiceCollection AddJassieAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, JassieAIProvider.Id, "https://api.jassie.ai/v1/");
        PublicMediaDelivery.AddClient(services, JassieAIProvider.Assets);
        return services.AddProvider<JassieAIProvider>(JassieAIProvider.Id);
    }
}

internal sealed partial class JassieAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IChatCompletionsProvider, IModelListingProvider, INativeChatOptionsProvider
{
    internal const string Id = "jassieai";
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "messages", "input", "stream", "store", "max_tokens", "max_completion_tokens", "stream_options",
        "tools", "tool_choice", "functions", "function_call", "previous_response_id", "conversation"
    };

    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        if (UseCodeChat(request))
            return await NativeHttp.PostAsync<Dictionary<string, JsonElement>, ChatCompletion>(client, "chat/completions",
                CodeChatPayload(request, false), NativeHttp.Bearer(key), headers, Json, ct);
        var (path, payload) = BuildRequest(request, stream: false);
        using var response = await SendAsync(client, path, payload, key, headers, stream: false, ct);
        var body = SafeEvent(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
        var content = String(body, "content");
        var thought = String(body, "type") == "think";
        var citations = Citations(body);
        return new()
        {
            Id = String(body, "request_id") ?? CompletionId(), Object = "chat.completion", Model = request.Model,
            Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Usage = Usage(body), AdditionalProperties = new() { [Id] = body },
            Choices = [new() { Index = 0, FinishReason = "stop", Message = new()
            {
                Role = "assistant", Content = thought ? null : content,
                AdditionalProperties = thought && content is not null ? new() { ["reasoning_content"] = Element(content) } : null,
                Annotations = citations.Count == 0 ? null : citations.Select(citation => citation.Deserialize<ChatCompletionMessageAnnotation>(Json)!).ToArray()
            } }]
        };
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        if (UseCodeChat(request))
        {
            await foreach (var update in NativeHttp.StreamAsync<Dictionary<string, JsonElement>, ChatCompletionUpdate>(client, "chat/completions",
                CodeChatPayload(request, true), NativeHttp.Bearer(key), headers, Json, _ => false, ct)) yield return update;
            yield break;
        }
        var (path, payload) = BuildRequest(request, stream: true);
        using var response = await SendAsync(client, path, payload, key, headers, stream: true, ct);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string? id = null;
        ChatCompletionUsage? usage = null;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            line = line.Trim();
            if (line.Length == 0 || line.StartsWith(':') || line.StartsWith("event:", StringComparison.Ordinal)) continue;
            if (line.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) line = line[5..].Trim();
            if (line.Equals("[DONE]", StringComparison.OrdinalIgnoreCase)) break;
            using var document = JsonDocument.Parse(line);
            var body = SafeEvent(document.RootElement, key);
            var role = id is null ? "assistant" : null;
            id ??= String(body, "request_id") ?? CompletionId();
            usage = Usage(body) ?? usage;
            var type = String(body, "type");
            var text = String(body, "content");
            Dictionary<string, JsonElement> delta = new() { [Id] = body };
            if (type == "think" && text is not null) delta["reasoning_content"] = Element(text);
            var citations = Citations(body);
            if (citations.Count > 0) delta["annotations"] = Element(citations);
            yield return Update(new() { Role = role, Content = type is "text" or null ? text : null, AdditionalProperties = delta });
        }
        ct.ThrowIfCancellationRequested();
        if (id is null) throw new JsonException("JassieAI returned an empty stream.");
        var final = Update(new(), "stop");
        final.Usage = usage;
        yield return final;

        ChatCompletionUpdate Update(ChatCompletionDelta delta, string? finish = null) => new()
        {
            Id = id!, Object = "chat.completion.chunk", Created = created, Model = request.Model,
            Choices = [new() { Index = 0, Delta = delta, FinishReason = finish }]
        };
    }

    private static bool UseCodeChat(ChatCompletionOptions request) => request.Model == "jassie-code"
        && (request.Tools?.Any() == true || request.Functions?.Any() == true
            || request.Messages?.Any(message => message.Role is "tool" or "function" || message.ToolCalls?.Any() == true) == true);

    private static Dictionary<string, JsonElement> CodeChatPayload(ChatCompletionOptions request, bool stream)
    {
        var payload = NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true);
        payload.Remove("store");
        return payload;
    }

    private static (string Path, Dictionary<string, JsonElement> Payload) BuildRequest(ChatCompletionOptions request, bool stream)
    {
        if (request.Tools?.Any() == true || request.Functions?.Any() == true)
            throw new ProviderRequestException("JassieAI does not support function tools.", 422);
        if (IsImageModel(request.Model) || request.Model is "jassie-premiere" or "jassie-cinema" or Beat)
            throw new ProviderRequestException("This JassieAI model is not supported by the text endpoints.", 422);

        var payload = NativeMediaOptions.Read(Id, request.AdditionalProperties, Controls);
        var images = new List<string>();
        var videos = new List<string>();
        var messages = request.Messages?.Select(Message).ToArray() ?? [];
        if (messages.Length == 0) throw new ProviderRequestException("JassieAI requires at least one message.");
        var model = request.Model;
        if (request.Temperature is { } temperature) NativeMediaOptions.Set(payload, "temperature", temperature);
        if ((request.MaxCompletionTokens ?? request.MaxTokens) is { } tokens) NativeMediaOptions.Set(payload, "maxTokens", tokens);
        if (images.Count > 0) NativeMediaOptions.Set<object>(payload, "image", images.Count == 1 ? images[0] : images);
        if (videos.Count > 0) NativeMediaOptions.Set<object>(payload, "video", videos.Count == 1 ? videos[0] : videos);
        NativeMediaOptions.Set(payload, "model", model);
        NativeMediaOptions.Set(payload, "messages", messages);
        NativeMediaOptions.Set(payload, "stream", stream);
        return (model.Equals("jassie-code", StringComparison.OrdinalIgnoreCase) ? "generate-code" : "generate-text", payload);

        object Message(ChatMessage message)
        {
            if (message.Role is not ("user" or "assistant" or "system" or "developer") || message.ToolCalls?.Any() == true)
                throw new ProviderRequestException("JassieAI accepts user, assistant and system messages without tool calls.", 422);
            var text = new List<string>();
            if (message.Role == "assistant" && message.AdditionalProperties is { } fields
                && fields.GetValueOrDefault("reasoning_content") is { ValueKind: JsonValueKind.String } thought)
                text.Add(thought.GetString()!);
            if (message.Content.Text is { } value) text.Add(value);
            foreach (var part in message.Content.Parts ?? [])
            {
                if (part is ChatMessageTextPart plain) { text.Add(plain.Text); continue; }
                var item = JsonSerializer.SerializeToElement<ChatMessageContentPart>(part, Json);
                var type = String(item, "type");
                var target = type switch
                {
                    "image" or "input_image" or "image_url" => images,
                    "video" or "input_video" or "video_url" => videos,
                    _ => throw new ProviderRequestException("JassieAI supports only text, image and video content.", 422)
                };
                var named = Property(item, target == images ? "image_url" : "video_url");
                var url = (named.ValueKind == JsonValueKind.String ? named.GetString() : String(named, "url"))
                    ?? String(item, "url") ?? String(item, "src") ?? String(item, "data");
                if (string.IsNullOrWhiteSpace(url)) throw new ProviderRequestException("JassieAI media requires a URL or inline data.");
                target.Add(url);
            }
            return new { role = message.Role == "developer" ? "system" : message.Role, content = string.Join('\n', text) };
        }
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string path, Dictionary<string, JsonElement> payload,
        string key, IReadOnlyDictionary<string, string> headers, bool stream, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(payload, options: Json) };
        request.Headers.Authorization = new("Bearer", key);
        request.Headers.Accept.ParseAdd(stream ? "application/x-ndjson, application/json" : "application/json");
        NativeHttp.ApplyHeaders(request, headers);
        return await NativeHttp.SendAsync(client, request, ct);
    }

    private static JsonElement SafeEvent(JsonElement body, string key)
    {
        if (body.ValueKind != JsonValueKind.Object) throw new JsonException("Expected a JassieAI response object.");
        if (string.Equals(String(body, "type"), "error", StringComparison.OrdinalIgnoreCase)
            || Property(body, "error").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            throw new HttpRequestException("JassieAI reported a generation error.", null, System.Net.HttpStatusCode.BadGateway);
        return NativeMediaOptions.SafeResult(body, key);
    }

    private static ChatCompletionUsage? Usage(JsonElement body)
        => Property(body, "chunks") is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var count) && count >= 0
            ? new() { PromptTokens = 0, CompletionTokens = count, TotalTokens = count } : null;

    private static List<JsonElement> Citations(JsonElement body)
    {
        var result = new List<JsonElement>();
        if (Property(body, "sources") is not { ValueKind: JsonValueKind.Array } sources) return result;
        foreach (var source in sources.EnumerateArray())
            if (String(source, "url") is { } url && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
                result.Add(Element(new { type = "url_citation", url_citation = new { url, title = String(source, "title") ?? url,
                    start_index = 0, end_index = 0 } }));
        return result;
    }

    private static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value, Json);
    private static string CompletionId() => $"chatcmpl_{Guid.NewGuid():N}";
}
