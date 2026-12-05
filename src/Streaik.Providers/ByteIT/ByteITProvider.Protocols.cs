using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.ByteIT;

internal sealed partial class ByteITProvider : IChatCompletionsProvider, IResponsesProvider, IMessagesProvider
{
    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.NumberOfChoices is > 1) throw new ProviderRequestException("ByteIT does not support multiple choices.", 422);
        var wire = JsonSerializer.SerializeToElement(request, Json);
        var result = await ProcessAsync(request.Model, wire, LastUser(wire, "messages"), Property(wire, "response_format"), null, ct);
        return new() { Id = $"chatcmpl_{result.Id}", Model = result.Model, Created = result.Created,
            Choices = [new() { Index = 0, FinishReason = "stop", Message = new() { Role = "assistant",
                Content = string.Join("\n\n", result.Outputs.Select(output => output.Text).OfType<string>()) } }],
            AdditionalProperties = NativeMediaOptions.Metadata("providerMetadata", Metadata(result)) };
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await CompleteChatAsync(request, headers, ct);
        yield return Chunk(new() { Role = "assistant" });
        if (result.Choices.Single().Message.Content is { Length: > 0 } text) yield return Chunk(new() { Content = text });
        yield return Chunk(new(), "stop");

        ChatCompletionUpdate Chunk(ChatCompletionDelta delta, string? finish = null) => new()
        {
            Id = result.Id, Created = result.Created, Model = result.Model, Choices = [new() { Index = 0, Delta = delta, FinishReason = finish }],
            AdditionalProperties = finish is null ? null : result.AdditionalProperties
        };
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.PreviousResponseId is not null) throw new ProviderRequestException("ByteIT does not keep Responses conversation state.", 422);
        var wire = JsonSerializer.SerializeToElement(request, ResponseJson.Default);
        var result = await ProcessAsync(request.Model!, wire, LastUser(wire, "input"), Property(Property(wire, "text"), "format"), String(wire, "input"), ct);
        return new() { Id = $"resp_{result.Id}", Model = result.Model, CreatedAt = result.Created, CompletedAt = result.Created,
            Status = "completed", Output = result.Outputs.Where(output => output.Text is not null).Select((output, index) => (object)JsonSerializer.SerializeToElement(new
            {
                type = "message", id = $"msg_{result.Id}_{index}", role = "assistant", status = "completed",
                content = new[] { new { type = "output_text", text = output.Text, annotations = System.Array.Empty<object>() } }
            }, Json)).ToList(), AdditionalProperties = NativeMediaOptions.Metadata("providerMetadata", Metadata(result)) };
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await CreateResponseAsync(request, headers, ct);
        var sequence = 0;
        yield return Event(new { type = "response.created", sequence_number = sequence++, response = new { id = result.Id, @object = "response",
            created_at = result.CreatedAt, model = result.Model, status = "in_progress", output = System.Array.Empty<object>() } });
        var index = -1;
        foreach (var item in result.Output.Cast<JsonElement>())
        {
            ct.ThrowIfCancellationRequested();
            index++;
            var id = String(item, "id");
            var part = item.GetProperty("content")[0];
            var text = String(part, "text");
            yield return Event(new { type = "response.output_item.added", sequence_number = sequence++, output_index = index,
                item = new { type = "message", id, role = "assistant", status = "in_progress", content = System.Array.Empty<object>() } });
            yield return Event(new { type = "response.content_part.added", sequence_number = sequence++, item_id = id, output_index = index, content_index = 0,
                part = new { type = "output_text", text = "", annotations = System.Array.Empty<object>() } });
            yield return Event(new { type = "response.output_text.delta", sequence_number = sequence++, item_id = id, output_index = index, content_index = 0, delta = text });
            yield return Event(new { type = "response.output_text.done", sequence_number = sequence++, item_id = id, output_index = index, content_index = 0, text });
            yield return Event(new { type = "response.content_part.done", sequence_number = sequence++, item_id = id, output_index = index, content_index = 0, part });
            yield return Event(new { type = "response.output_item.done", sequence_number = sequence++, output_index = index, item });
        }
        yield return Event(new { type = "response.completed", sequence_number = sequence, response = result });

        static ResponseStreamPart Event(object body) => JsonSerializer.SerializeToElement(body, ResponseJson.Default).Deserialize<ResponseStreamPart>(ResponseJson.Default)!;
    }

    public async Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var wire = JsonSerializer.SerializeToElement(request, MessagesJson.Default);
        var result = await ProcessAsync(request.Model!, wire, LastUser(wire, "messages"), Property(Property(wire, "output_config"), "format"), null, ct);
        return new() { Id = $"msg_{result.Id}", Model = result.Model, Role = "assistant", StopReason = "end_turn", Usage = new(),
            Content = result.Outputs.Select(output => output.Text).OfType<string>().Select(text => new MessageContentBlock { Type = "text", Text = text }).ToList(),
            Metadata = Metadata(result) };
    }

    public async IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await CreateMessageAsync(request, headers, ct);
        var content = result.Content;
        var metadata = result.Metadata;
        result.Content = [];
        result.Metadata = null;
        result.StopReason = null;
        yield return new() { Type = "message_start", Message = result };
        for (var index = 0; index < content.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            yield return new() { Type = "content_block_start", Index = index, ContentBlock = new() { Type = "text", Text = "" } };
            yield return new() { Type = "content_block_delta", Index = index, Delta = new() { Type = "text_delta", Text = content[index].Text } };
            yield return new() { Type = "content_block_stop", Index = index };
        }
        yield return new() { Type = "message_delta", Delta = new() { StopReason = "end_turn" }, Usage = new() };
        yield return new() { Type = "message_stop", Metadata = metadata };
    }

    internal async IAsyncEnumerable<UIMessagePart> StreamVercelAsync(ChatRequest request, string model, [EnumeratorCancellation] CancellationToken ct)
    {
        if (request.Tools?.Any() == true || request.ToolChoice is not null) throw new ProviderRequestException("ByteIT document jobs do not support tools.", 422);
        var message = request.Messages.LastOrDefault(message => message.Role == Role.user);
        var user = JsonSerializer.SerializeToElement(new { content = (message?.Parts ?? []).Select(part => part switch
        {
            TextUIPart text => (object)new { type = "text", text = text.Text },
            FileUIPart file => new { type = "file", file_url = file.Url, filename = file.Filename, media_type = file.MediaType },
            _ => throw new ProviderRequestException("ByteIT accepts only text and files in the latest user message.", 422)
        }) }, Json);
        var wire = JsonSerializer.SerializeToElement(new { byteit = request.ProviderMetadata?.GetValueOrDefault(Id) }, Json);
        var result = await ProcessAsync(model, wire, user, JsonSerializer.SerializeToElement(request.ResponseFormat, Json), null, ct);
        yield return new StartStepUIPart();
        for (var index = 0; index < result.Outputs.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var output = result.Outputs[index];
            var id = $"{result.Id}/{index}";
            if (output.File is { } file) yield return new FileUIPart { MediaType = file.MediaType, Filename = file.Filename,
                Url = $"data:{file.MediaType};base64,{file.Data}" };
            if (output.Text is not { } text) continue;
            yield return new TextStartUIMessageStreamPart { Id = id };
            yield return new TextDeltaUIMessageStreamPart { Id = id, Delta = text };
            yield return new TextEndUIMessageStreamPart { Id = id };
        }
        yield return new FinishUIPart { FinishReason = "stop", MessageMetadata = new() { Model = $"{Id}/{model}", Usage = new(),
            Timestamp = DateTimeOffset.FromUnixTimeSeconds(result.Created), ProviderMetadata = Metadata(result, includeFileData: false) } };
    }

    private static JsonElement LastUser(JsonElement request, string field)
        => Array(Property(request, field)).LastOrDefault(item => String(item, "role") == "user" && String(item, "type") is null or "message");

    private static Dictionary<string, JsonElement> Metadata(DocumentResult result, bool includeFileData = true)
        => NativeMediaOptions.Metadata(Id, new { jobs = result.Outputs.Select((output, index) => new { output.JobId, output.Filename, fileIndex = index,
            output.Job, output.ParseJob, output.StructuredOutput, file = output.File is { } file
                ? new { file.Filename, file.MediaType, Data = includeFileData ? file.Data : null } : null }) });
}
