using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.Responses;
using Streaik.Responses.Output;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Waslo;

internal sealed partial class WasloProvider : IChatCompletionsProvider, IResponsesProvider, IMessagesProvider
{
    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var reply = await ChatReplyAsync(request, headers, ct);
        var voice = Voice(reply);
        return new() { Id = $"chatcmpl_{reply.Id}", Created = reply.Created, Model = ReplyModel,
            Choices = [new() { Index = 0, FinishReason = "stop", Message = new() { Role = "assistant", Content = reply.Text, Audio = voice } }],
            AdditionalProperties = NativeMediaOptions.Metadata("providerMetadata", reply.Metadata) };
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var reply = await ChatReplyAsync(request, headers, ct);
        yield return Chunk(new() { Role = "assistant" });
        if (reply.Text.Length > 0) yield return Chunk(new() { Content = reply.Text });
        if (Voice(reply) is { } voice)
            yield return Chunk(new() { Audio = new() { Id = voice.Id, Data = voice.Data, Transcript = voice.Transcript,
                ExpiresAt = voice.ExpiresAt, AdditionalProperties = voice.AdditionalProperties } });
        yield return Chunk(new(), "stop");

        ChatCompletionUpdate Chunk(ChatCompletionDelta delta, string? stop = null) => new()
        {
            Id = $"chatcmpl_{reply.Id}", Model = ReplyModel, Created = reply.Created, Choices = [new() { Index = 0, Delta = delta, FinishReason = stop }],
            AdditionalProperties = stop is null ? null : NativeMediaOptions.Metadata("providerMetadata", reply.Metadata)
        };
    }

    private Task<Reply> ChatReplyAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.NumberOfChoices is > 1) throw new ProviderRequestException("Waslo returns one reply per turn.", 422);
        var wire = JsonSerializer.SerializeToElement(request, Json);
        RejectTools(wire);
        var history = Array(Property(wire, "messages"));
        var instructions = string.Join('\n', history.Where(item => String(item, "role") is "system" or "developer")
            .Select(item => ReadInstructions(Property(item, "content"))).Where(value => !string.IsNullOrWhiteSpace(value)));
        return ReplyAsync(request.Model, request.AdditionalProperties, LastUser(wire, "messages"), instructions, null, headers, ct);
    }

    private static ChatCompletionAudio? Voice(Reply reply) => reply.Assets.FirstOrDefault(asset => asset.Mime.StartsWith("audio/", StringComparison.Ordinal)) is { } audio
        ? new() { Id = $"audio_{reply.Id}", Data = audio.Data, Transcript = reply.Text,
            // No retrieval endpoint or durable audio ID exists for this inline attachment.
            ExpiresAt = reply.Created, AdditionalProperties = NativeMediaOptions.Metadata("media_type", audio.Mime) } : null;

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var reply = await ResponsesReplyAsync(request, headers, ct);
        return Response(reply, OutputMessage(reply, complete: true));
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var reply = await ResponsesReplyAsync(request, headers, ct);
        var item = OutputMessage(reply, complete: true);
        var sequence = 0;
        yield return new ResponseCreated { SequenceNumber = sequence++, Response = Response(reply, null) };
        yield return new ResponseOutputItemAdded { SequenceNumber = sequence++, Item = OutputMessage(reply, complete: false).ToStreamItem() };
        if (reply.Text.Length > 0)
        {
            var empty = JsonSerializer.SerializeToElement(new { type = "output_text", text = "", annotations = System.Array.Empty<object>() }, Json)
                .Deserialize<ResponseStreamContentPart>(ResponseJson.Default)!;
            var full = JsonSerializer.SerializeToElement(item.Content[0], ResponseJson.Default).Deserialize<ResponseStreamContentPart>(ResponseJson.Default)!;
            yield return new ResponseContentPartAdded { SequenceNumber = sequence++, ItemId = item.Id, Part = empty };
            yield return new ResponseOutputTextDelta { SequenceNumber = sequence++, ItemId = item.Id, Delta = reply.Text };
            yield return new ResponseOutputTextDone { SequenceNumber = sequence++, ItemId = item.Id, Text = reply.Text };
            yield return new ResponseContentPartDone { SequenceNumber = sequence++, ItemId = item.Id, Part = full };
        }
        yield return new ResponseOutputItemDone { SequenceNumber = sequence++, Item = item.ToStreamItem() };
        yield return new ResponseCompleted { SequenceNumber = sequence, Response = Response(reply, item) };
    }

    private Task<Reply> ResponsesReplyAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.PreviousResponseId is not null) throw new ProviderRequestException("Use waslo.userId for Waslo conversation state.", 422);
        var wire = JsonSerializer.SerializeToElement(request, ResponseJson.Default);
        RejectTools(wire);
        var input = Property(wire, "input");
        return ReplyAsync(request.Model, request.AdditionalProperties, input.ValueKind == JsonValueKind.String ? input : LastUser(wire, "input"),
            request.Instructions, null, headers, ct);
    }

    private static ResponseOutputMessage OutputMessage(Reply reply, bool complete)
    {
        var item = new ResponseOutputMessage { Id = $"msg_{reply.Id}", Role = ResponseRole.Assistant,
            Status = complete ? "completed" : "in_progress", Content = [] };
        if (!complete) return item;
        if (reply.Text.Length > 0) item.Content.Add(new ResponseOutputText { Text = reply.Text, Annotations = [] });
        foreach (var file in reply.Assets)
            item.Content.Add(new InputFilePart { Filename = file.Filename, FileData = file.DataUrl,
                AdditionalProperties = NativeMediaOptions.Metadata("media_type", file.Mime) }.ToOutputContent());
        return item;
    }

    private static ResponseResult Response(Reply reply, ResponseOutputMessage? item) => new()
    {
        Id = $"resp_{reply.Id}", Model = ReplyModel, CreatedAt = reply.Created, CompletedAt = item is null ? null : reply.Created,
        Status = item is null ? "in_progress" : "completed", Output = item is null ? [] : [item],
        AdditionalProperties = item is null ? null : NativeMediaOptions.Metadata("providerMetadata", reply.Metadata)
    };

    public async Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var wire = JsonSerializer.SerializeToElement(request, MessagesJson.Default);
        RejectTools(wire);
        var reply = await ReplyAsync(request.Model, request.AdditionalProperties, LastUser(wire, "messages"), ReadInstructions(Property(wire, "system")), null, headers, ct);
        List<MessageContentBlock> blocks = [];
        if (reply.Text.Length > 0) blocks.Add(new() { Type = "text", Text = reply.Text });
        foreach (var file in reply.Assets)
            blocks.Add(file.Mime.StartsWith("image/", StringComparison.Ordinal)
                ? new() { Type = "image", Source = new() { Type = "base64", MediaType = file.Mime, Data = file.Data } }
                : new() { Type = "document", Title = file.Filename, Source = new() { Type = "text", MediaType = file.Mime, Data = file.DataUrl } });
        return new() { Id = $"msg_{reply.Id}", Model = ReplyModel, Role = "assistant", StopReason = "end_turn", Content = blocks,
            Usage = new(), Metadata = reply.Metadata };
    }

    public async IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var reply = await CreateMessageAsync(request, headers, ct);
        yield return new() { Type = "message_start", Message = new() { Id = reply.Id, Model = reply.Model, Role = "assistant", Content = [], Usage = new() } };
        for (var index = 0; index < reply.Content.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var block = reply.Content[index];
            yield return new() { Type = "content_block_start", Index = index,
                ContentBlock = block.Type == "text" ? new() { Type = "text", Text = "" } : block };
            if (block.Type == "text") yield return new() { Type = "content_block_delta", Index = index, Delta = new() { Type = "text_delta", Text = block.Text } };
            yield return new() { Type = "content_block_stop", Index = index };
        }
        yield return new() { Type = "message_delta", Delta = new() { StopReason = "end_turn" }, Usage = new() };
        yield return new() { Type = "message_stop", Metadata = reply.Metadata };
    }

    internal async IAsyncEnumerable<UIMessagePart> StreamVercelAsync(ChatRequest request, string model, string? trustedUser,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (request.Tools?.Any() == true || request.ToolChoice is not null) throw new ProviderRequestException("Configure Waslo tools in waslo provider metadata.", 422);
        var message = request.Messages.LastOrDefault(message => message.Role == Role.user);
        var content = JsonSerializer.SerializeToElement((message?.Parts ?? []).Select(part => part switch
        {
            TextUIPart text => (object)new { type = "text", text = text.Text },
            FileUIPart file => new { type = "input_file", file_data = file.Url, media_type = file.MediaType },
            _ => throw new ProviderRequestException("Waslo accepts only text and inline files in the latest user message.", 422)
        }), Json);
        var instructions = string.Join('\n', request.Messages.Where(m => m.Role == Role.system)
            .SelectMany(m => m.Parts.OfType<TextUIPart>().Select(p => p.Text)).Where(value => !string.IsNullOrWhiteSpace(value)));
        var reply = await ReplyAsync(model, request.ProviderMetadata, content, instructions, trustedUser, headers, ct);
        yield return new StartStepUIPart();
        if (reply.Text.Length > 0)
        {
            yield return new TextStartUIMessageStreamPart { Id = reply.Id };
            yield return new TextDeltaUIMessageStreamPart { Id = reply.Id, Delta = reply.Text };
            yield return new TextEndUIMessageStreamPart { Id = reply.Id };
        }
        foreach (var file in reply.Assets)
            yield return new FileUIPart { Url = file.DataUrl, MediaType = file.Mime, Filename = file.Filename };
        yield return new FinishUIPart { FinishReason = "stop", MessageMetadata = new() { Model = $"{Id}/{model}", Usage = new(),
            Timestamp = DateTimeOffset.FromUnixTimeSeconds(reply.Created), ProviderMetadata = reply.Metadata } };
    }

    private static JsonElement LastUser(JsonElement wire, string field) => Property(Array(Property(wire, field))
        .LastOrDefault(item => String(item, "role") == "user" && String(item, "type") is null or "message"), "content");

    private static string? ReadInstructions(JsonElement content) => content.ValueKind == JsonValueKind.String ? content.GetString()
        : string.Join('\n', Array(content).Where(block => String(block, "type") is "text" or "input_text").Select(block => String(block, "text")));

    private static void RejectTools(JsonElement wire)
    {
        if (Array(Property(wire, "tools")).Any() || Array(Property(wire, "functions")).Any()
            || Property(wire, "tool_choice").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
            || Property(wire, "function_call").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            throw new ProviderRequestException("Configure Waslo tools in waslo provider options.", 422);
    }
}
