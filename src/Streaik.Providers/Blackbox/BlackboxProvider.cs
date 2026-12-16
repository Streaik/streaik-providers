using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.Blackbox.BlackboxTasks;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Blackbox;

public static class BlackboxRegistration
{
    public static IServiceCollection AddBlackbox(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, BlackboxProvider.Id, "https://api.blackbox.ai/");
        ProviderServiceCollectionExtensions.AddClient(services, BlackboxProvider.Cloud, "https://cloud.blackbox.ai/");
        return services.AddProvider<BlackboxProvider>(BlackboxProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class BlackboxProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IResponsesProvider, IMessagesProvider
{
    internal const string Id = "blackbox";
    internal const string Cloud = Id + "-cloud";
    private readonly BearerTextEndpoints _text = new(clients, credentials, Id, prefix: "v1/", defaultAnthropicVersion: "2023-06-01");
    private readonly BlackboxTasks _tasks = new(clients, credentials);

    private static readonly (string Id, string Name)[] Extras =
    [
        ("agent/claude/claude-sonnet-4.5", "Claude Agent Sonnet 4.5"), ("agent/claude/claude-sonnet-4", "Claude Agent Sonnet 4"),
        ("agent/claude/claude-opus-4.5", "Claude Agent Opus 4.5"), ("agent/blackbox/claude-sonnet-4.6", "BLACKBOX Agent Claude Sonnet 4.6"),
        ("agent/blackbox/blackbox-pro", "BLACKBOX PRO"), ("agent/blackbox/claude-opus-4.6", "BLACKBOX Agent Claude Opus 4.6"),
        ("agent/blackbox/gpt-5.3-codex", "BLACKBOX Agent GPT-5.3 Codex"), ("agent/blackbox/gemini-3.1-pro-preview", "BLACKBOX Agent Gemini 3.1 Pro"),
        ("agent/blackbox/minimax-m2.5", "BLACKBOX Agent Minimax-M2.5"), ("agent/codex/gpt-5.2-codex", "Codex Agent GPT 5.2 Codex"),
        ("agent/codex/gpt-5-codex", "Codex Agent GPT 5 Codex"), ("agent/codex/gpt-5-mini", "Codex Agent GPT 5 Mini"),
        ("agent/codex/gpt-5-nano", "Codex Agent GPT 5 Nano"), ("agent/codex/gpt-4.1", "Codex Agent GPT 4.1"),
        ("agent/gemini/gemini-2.0-flash-exp", "Gemini Agent 2.0 Flash"), ("agent/gemini/gemini-2.5-pro", "Gemini Agent 2.5 Pro"),
        ("agent/gemini/gemini-2.5-flash", "Gemini Agent 2.5 Flash"), ("blackbox-search", "BLACKBOX Search")
    ];

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = CreateClient();
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "v1/models", Bearer(key), ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Array(Property(catalog, "data")))
        {
            if (String(item, "id") is not { } id || string.IsNullOrWhiteSpace(id)) continue;
            if (id.StartsWith(Id + "/", StringComparison.OrdinalIgnoreCase)) id = id[(Id.Length + 1)..];
            if (id.Length == 0 || !IsLanguage(item, id) || !seen.Add(id)) continue;
            var name = id.StartsWith("blackboxai/", StringComparison.Ordinal) ? id[11..] : id;
            yield return new Model { Id = id, Name = name, Type = "language", OwnedBy = String(item, "owned_by") ?? "BLACKBOX",
                Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item) };
        }
        foreach (var (id, name) in Extras)
        {
            ct.ThrowIfCancellationRequested();
            if (seen.Add(id)) yield return new Model { Id = id, Name = name, OwnedBy = "BLACKBOX", Type = "language" };
        }
    }

    private static bool IsLanguage(JsonElement item, string id)
    {
        if (String(item, "type")?.ToLowerInvariant() is { } type && type is not ("model" or "text" or "chat" or "language")) return false;
        var name = id.Split('/')[^1].ToLowerInvariant();
        return !name.Contains("embedding", StringComparison.Ordinal) && !name.StartsWith("whisper", StringComparison.Ordinal)
            && !name.StartsWith("tts-", StringComparison.Ordinal) && !name.StartsWith("dall-e", StringComparison.Ordinal)
            && !name.StartsWith("flux-", StringComparison.Ordinal) && !name.StartsWith("gpt-image", StringComparison.Ordinal);
    }

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!Matches(request.Model)) return await base.CompleteChatAsync(request, headers, ct);
        var end = await CompleteTaskAsync(request.Model, Prompt(request), request.AdditionalProperties, ct);
        return new ChatCompletion { Id = end.Start.Id, Model = request.Model, Created = end.Start.CreatedAt,
            Choices = [new() { FinishReason = end.Succeeded ? "stop" : "error", Message = new() { Role = "assistant", Content = end.Text } }],
            MetadataExtensions = NativeMediaOptions.Metadata(Id, end.Metadata) };
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (!Matches(request.Model))
        {
            await foreach (var part in base.StreamChatAsync(request, headers, ct)) yield return part;
            yield break;
        }
        TaskStart? start = null;
        var hasText = false;
        await foreach (var part in _tasks.RunAsync(request.Model, Prompt(request), request.AdditionalProperties, true, ct))
        {
            if (part.Start is { } created)
            {
                start = created;
                yield return Chunk(new() { Role = "assistant" }, null, part.Raw);
            }
            else if (part.End is { } end)
            {
                if (!hasText && end.Text.Length > 0) yield return Chunk(new() { Content = end.Text }, null, null);
                yield return Chunk(new(), end.Succeeded ? "stop" : "error", end.Metadata);
            }
            else
            {
                hasText |= !string.IsNullOrWhiteSpace(part.Text);
                yield return Chunk(new() { Content = string.IsNullOrWhiteSpace(part.Text) ? null : part.Text }, null, new { type = part.Type, data = part.Raw });
            }
        }

        ChatCompletionUpdate Chunk(ChatCompletionDelta delta, string? finish, object? metadata)
            => new() { Id = start!.Id, Model = request.Model, Created = start.CreatedAt, Choices = [new() { Delta = delta, FinishReason = finish }],
                AdditionalProperties = metadata is null ? null : new() { ["metadata"] = JsonSerializer.SerializeToElement(NativeMediaOptions.Metadata(Id, metadata), Json) } };
    }

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamMessageAsync(request, headers, ct);

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!Matches(request.Model)) return await _text.CreateResponseAsync(request, headers, ct);
        var end = await CompleteTaskAsync(request.Model, Prompt(request), request.AdditionalProperties, ct);
        var wire = Responses(request, end.Start);
        wire.Add(wire.Message(end.Text));
        return ApplyResult(wire.Complete(end.Metadata), request, end);
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (!Matches(request.Model))
        {
            await foreach (var part in _text.StreamResponseAsync(request, headers, ct)) yield return part;
            yield break;
        }
        AgentResponses? wire = null;
        var hasText = false;
        await foreach (var part in _tasks.RunAsync(request.Model, Prompt(request), request.AdditionalProperties, true, ct))
        {
            if (part.Start is { } start)
            {
                wire = Responses(request, start);
                yield return wire.Created();
                yield return wire.InProgress(start.Raw);
                foreach (var evt in wire.StartText()) yield return evt;
            }
            else if (part.End is { } end)
            {
                if (!hasText && end.Text.Length > 0) yield return wire!.TextDelta(0, end.Text);
                foreach (var evt in wire!.EndText(0, end.Text)) yield return evt;
                if (end.Succeeded)
                {
                    var completed = wire.Finished(end.Metadata);
                    ApplyResult(completed.Response, request, end);
                    yield return completed;
                }
                else yield return wire.Failed(ApplyResult(wire.Complete(end.Metadata), request, end));
            }
            else if (!string.IsNullOrWhiteSpace(part.Text))
            {
                hasText = true;
                var delta = wire!.TextDelta(0, part.Text);
                delta.AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(NativeMediaOptions.Metadata(Id, part.Raw), Json) };
                yield return delta;
            }
            else yield return wire!.InProgress(new { type = part.Type, data = part.Raw });
        }
    }

    internal async IAsyncEnumerable<UIMessagePart> StreamVercelAsync(ChatRequest request, string model, [EnumeratorCancellation] CancellationToken ct)
    {
        if (request.Tools?.Count > 0 || request.ToolChoice is not (null or "none" or "auto")) throw UnsupportedTools();
        var prompt = Prompt(request.Messages.Select(message => (message.Role.ToString(), (string?)string.Join('\n', message.Parts.OfType<TextUIPart>().Select(part => part.Text)))));
        string? textId = null;
        var opened = false;
        await foreach (var part in _tasks.RunAsync(model, prompt, request.ProviderMetadata, true, ct))
        {
            if (part.Start is { } start) textId = $"msg_{start.Id}";
            if (part.Type is "log" or "status" or "error")
                yield return new MessageMetadataUIPart { MessageMetadata = new()
                {
                    ["providerMetadata"] = new Dictionary<string, object> { [Id] = new { type = part.Type, data = part.Raw } }
                } };
            var text = part.End is { } final && !opened ? final.Text : part.Text;
            if (!string.IsNullOrWhiteSpace(text))
            {
                if (!opened) { opened = true; yield return new TextStartUIMessageStreamPart { Id = textId! }; }
                yield return new TextDeltaUIMessageStreamPart { Id = textId!, Delta = text };
            }
            if (part.End is { } end)
            {
                if (opened) yield return new TextEndUIMessageStreamPart { Id = textId! };
                if (!end.Succeeded) yield return new ErrorUIPart { ErrorText = end.Error! };
                yield return new FinishUIPart { FinishReason = end.Succeeded ? "stop" : "error", MessageMetadata = new()
                    { Model = request.Model, Timestamp = DateTimeOffset.UtcNow, Usage = new(), ProviderMetadata = NativeMediaOptions.Metadata(Id, end.Metadata) } };
            }
        }
    }

    private async Task<TaskEnd> CompleteTaskAsync(string model, string prompt, IReadOnlyDictionary<string, JsonElement>? options, CancellationToken ct)
    {
        await foreach (var part in _tasks.RunAsync(model, prompt, options, false, ct))
            if (part.End is { } end) return end;
        throw new IOException("BLACKBOX did not return a task result.");
    }

    private static AgentResponses Responses(ResponseRequest request, TaskStart start)
        => new(request.Model!, Id, start.Id, start.CreatedAt, $"msg_{start.Id}");

    private static ResponseResult ApplyResult(ResponseResult result, ResponseRequest request, TaskEnd end)
    {
        result.Status = end.Succeeded ? "completed" : "failed";
        result.CompletedAt = Timestamp(TaskObject(end.Task), "completedAt") ?? Timestamp(end.State, "completedAt") ?? result.CompletedAt;
        result.Metadata = request.Metadata is null ? [] : new(request.Metadata);
        result.Metadata["blackbox_task_id"] = end.Start.Id;
        result.Metadata["blackbox_task_status"] = end.Status;
        result.Metadata["blackbox_selected_agent"] = end.Start.Agent;
        result.Metadata["blackbox_selected_model"] = end.Start.Variant;
        if (!end.Succeeded) result.Error = new() { Code = $"blackbox_task_{end.Status}", Message = end.Error };
        return result;
    }

    private static string Prompt(ChatCompletionOptions request)
    {
        if (request.Tools?.Any() == true) throw UnsupportedTools();
        return Prompt(request.Messages.Select(message => (message.Role,
            (string?)(message.Content.Text ?? string.Join('\n', (message.Content.Parts ?? []).OfType<ChatMessageTextPart>().Select(part => part.Text))))));
    }

    private static string Prompt(ResponseRequest request)
    {
        var toolChoice = request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } element ? element.GetString() : request.ToolChoice as string;
        if (request.Tools?.Any() == true || request.ToolChoice is not null && toolChoice is not ("none" or "auto")) throw UnsupportedTools();
        IEnumerable<(string Role, string? Text)> input = request.Input?.Items is { } items
            ? items.OfType<ResponseInputMessage>().Select(message => (message.Role.ToString().ToLowerInvariant(),
                (string?)(message.Content.Text ?? string.Join('\n', (message.Content.Parts ?? []).Select(part => part switch
                    { InputTextPart text => text.Text, OutputTextPart text => text.Text, _ => null }).Where(text => !string.IsNullOrWhiteSpace(text))))))
            : [("user", request.Input?.Text)];
        return Prompt(input.Prepend(("system", request.Instructions)));
    }

    private static string Prompt(IEnumerable<(string Role, string? Text)> lines)
        => string.Join("\n\n", lines.Where(line => !string.IsNullOrWhiteSpace(line.Text)).Select(line => $"{line.Role}: {line.Text}"));

    private static ProviderRequestException UnsupportedTools() => new("BLACKBOX cloud tasks do not accept client tools.", 422);
}
