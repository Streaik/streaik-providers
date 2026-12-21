using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class MansaRegistration
{
    public static IServiceCollection AddMansa(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, MansaProvider.Id, "https://api.mymansa.ai/v1/");
        return services.AddProvider<MansaProvider>(MansaProvider.Id);
    }
}

internal sealed partial class MansaProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IChatCompletionsProvider, INativeChatOptionsProvider
{
    internal const string Id = "mansa";
    private const string Chat = "mansa-ai";
    private const string Speech = "cosyvoice3";
    private const string Transcription = "omniasr";
    private static readonly HashSet<string> ChatFields = new(StringComparer.OrdinalIgnoreCase) { "model", "message", "messages", "history", "stream" };

    bool INativeChatOptionsProvider.UsesScopedChatOptions => true;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        yield return Card(Chat, "Mansa AI", "language");
        yield return Card(Speech, "Mansa Speech", "speech");
        yield return Card(Transcription, "Mansa Transcription", "transcription");

        static Model Card(string model, string name, string type) => new() { Id = model, Name = name, Type = type, OwnedBy = "Mansa" };
    }

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = ChatBody(request, false);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var raw = await NativeHttp.PostAsync<object, JsonElement>(client, "chat", body, NativeHttp.Bearer(key), headers, Json, ct);
        var data = Property(raw, "data");
        if (!string.Equals(String(raw, "context"), "ok", StringComparison.OrdinalIgnoreCase) || String(data, "message") is not { } reply
            || String(data, "id") is not { Length: > 0 } id) throw new JsonException("Mansa did not return a chat result.");
        var meta = Property(raw, "meta");
        var safe = NativeMediaOptions.SafeResult(raw, key);
        var sources = Sources(Property(Property(safe, "data"), "sources"));
        return new() { Id = id, Model = String(meta, "model") ?? Chat, Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Usage = Usage(meta),
            AdditionalProperties = NativeTextTask.Metadata(Id, safe), Choices = [new() { Index = 0, FinishReason = Finish(meta),
                Message = new() { Role = "assistant", Content = reply, Annotations = sources.Length == 0 ? null : sources } }] };
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var body = ChatBody(request, true);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var message = NativeHttp.Post("chat", body, NativeHttp.Bearer(key), headers, Json, "text/event-stream");
        using var response = await NativeHttp.SendAsync(client, message, ct);
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string? id = null;
        JsonElement meta = default, sources = default;
        await foreach (var (eventName, _, data) in NativeHttp.ReadSseFramesAsync(response, ct, dispatchTrailingFrame: false))
        {
            if (eventName == "error") throw new IOException("Mansa returned a terminal chat error.");
            if (data == "[DONE]")
            {
                if (id is null || String(meta, "finishReason") is null) throw new IOException("Mansa did not report a chat finish reason.");
                var receipt = new Dictionary<string, JsonElement> { ["meta"] = meta };
                if (sources.ValueKind != JsonValueKind.Undefined) receipt["sources"] = sources;
                var safe = NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(receipt, Json), key);
                var annotations = Sources(Property(safe, "sources"));
                yield return new() { Id = id, Model = String(meta, "model") ?? Chat, Created = created, Usage = Usage(meta),
                    AdditionalProperties = NativeTextTask.Metadata(Id, safe), Choices = [new() { Index = 0, FinishReason = Finish(meta),
                        Delta = annotations.Length == 0 ? new() : new() { AdditionalProperties = new() { ["annotations"] = JsonSerializer.SerializeToElement(annotations, Json) } } }] };
                yield break;
            }
            var raw = JsonSerializer.Deserialize<JsonElement>(data);
            if (String(raw, "context") != "stream_chunk" || Property(raw, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
                || Property(raw, "isError").ValueKind == JsonValueKind.True) throw new IOException("Mansa returned an invalid or failed chat event.");
            if (String(raw, "id") is not { Length: > 0 } eventId || id is not null && id != eventId)
                throw new JsonException("Mansa changed the response ID during streaming.");
            id = eventId;
            if (Property(raw, "meta") is { ValueKind: JsonValueKind.Object } eventMeta) meta = eventMeta;
            var eventSources = Property(raw, "sources");
            if (eventSources.ValueKind == JsonValueKind.Undefined) eventSources = Property(Property(raw, "data"), "sources");
            if (eventSources.ValueKind == JsonValueKind.Undefined) eventSources = Property(meta, "sources");
            if (eventSources.ValueKind == JsonValueKind.Array) sources = eventSources;
            if (String(raw, "content") is { Length: > 0 } content)
                yield return new() { Id = id, Model = Chat, Created = created, Choices = [new() { Index = 0,
                    Delta = new() { Role = "assistant", Content = content } }] };
        }
        throw new IOException("Mansa chat ended without [DONE].");
    }

    private static Dictionary<string, JsonElement> ChatBody(ChatCompletionOptions request, bool stream)
    {
        if (request.Model != Chat) throw new ProviderRequestException("Select the Mansa AI chat model.", 422);
        NativeTextTask.Validate(request);
        if (request.ToolChoiceOption is not null && request.ToolChoice is not ("auto" or "none")
            || request.Messages.Any(m => m.ToolCalls?.Any() == true || m.ToolCallId is not null)
            || request.Functions?.Any() == true || request.FunctionCall is not null)
            throw new ProviderRequestException("Mansa supports only its native web tools.", 422);
        var messages = request.Messages.Where(m => m.Role is "user" or "assistant").ToArray();
        if (messages.LastOrDefault() is not { Role: "user" } last)
            throw new ProviderRequestException("Mansa chat requires a final user message.", 422);
        var body = NativeMediaOptions.Read(Id, request.AdditionalProperties, ChatFields);
        NativeMediaOptions.Set(body, "message", NativeTextTask.Text(last.Content));
        NativeMediaOptions.Set(body, "history", messages[..^1].Select(m => new { role = m.Role, content = NativeTextTask.Text(m.Content) }).ToArray());
        var instructions = request.Messages.Where(m => m.Role is "system" or "developer").Select(m => NativeTextTask.Text(m.Content)).ToArray();
        if (instructions.Length > 0) NativeVideoMedia.Default(body, "system", string.Join("\n\n", instructions));
        if (request.Temperature is { } temperature) NativeVideoMedia.Default(body, "temperature", temperature);
        if ((request.MaxCompletionTokens ?? request.MaxTokens) is { } limit) NativeVideoMedia.Default(body, "max_tokens", limit);
        // Never let an omitted selection enable web access through an upstream default.
        NativeVideoMedia.Default(body, "tools", System.Array.Empty<object>());
        var tools = body["tools"];
        var array = tools.ValueKind == JsonValueKind.Array;
        if (!(tools.ValueKind == JsonValueKind.String && tools.GetString() == "auto")
            && !(array && tools.EnumerateArray().All(t => String(t, "type") is "web_search" or "web_fetch")))
            throw new ProviderRequestException("Mansa tools must be 'auto' or a list of web_search and web_fetch tools.", 422);
        if (request.ToolChoice == "none" && (!array || tools.GetArrayLength() > 0))
            throw new ProviderRequestException("Mansa web tools conflict with tool_choice=none.", 422);
        NativeMediaOptions.Set(body, "stream", stream);
        return body;
    }

    private static string Finish(JsonElement meta) => String(meta, "finishReason") ?? "stop";
    private static ChatCompletionUsage? Usage(JsonElement meta)
    {
        var usage = Property(meta, "usage");
        return Count(usage, "promptTokens") is { } prompt && Count(usage, "completionTokens") is { } completion
            && Count(usage, "totalTokens") is { } total ? new() { PromptTokens = prompt, CompletionTokens = completion, TotalTokens = total } : null;
    }

    private static int? Count(JsonElement source, string name) => Property(source, name) is { ValueKind: JsonValueKind.Number } n
        && n.TryGetInt32(out var count) && count >= 0 ? count : null;

    private static ChatCompletionAnnotation[] Sources(JsonElement sources) => Array(sources)
        .Select(source => (Url: source.ValueKind == JsonValueKind.String ? source.GetString() : String(source, "url"), Title: String(source, "title")))
        .Where(source => Uri.TryCreate(source.Url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0)
        .DistinctBy(source => source.Url, StringComparer.Ordinal)
        .Select(source => new ChatCompletionAnnotation { UrlCitation = new() { Url = source.Url!, Title = source.Title ?? source.Url! } }).ToArray();
}
