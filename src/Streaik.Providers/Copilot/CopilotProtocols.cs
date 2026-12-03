using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;

namespace Streaik.Providers.Copilot;

public sealed partial class CopilotProvider
{
    private sealed record Turn
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public DateTimeOffset Started { get; } = DateTimeOffset.UtcNow;
        public long Unix => Started.ToUnixTimeSeconds();
        public string MessageId => "msg_" + Id;
    }

    private static Dictionary<string, JsonElement> Metadata(Answer answer) => new()
    {
        [Id] = JsonSerializer.SerializeToElement(new { answer.Continuation, answer.Sources }, Json)
    };

    private async Task<Answer> AnswerAsync(Prompt prompt, CancellationToken ct)
    {
        await foreach (var update in SendTurnAsync(prompt, false, ct))
            if (update.Completed is { } answer) return answer;
        throw InvalidGraphReply();
    }

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var turn = new Turn();
        var answer = await AnswerAsync(FromChat(request), ct);
        return new() { Id = "chatcmpl_" + turn.Id, Created = turn.Unix, Model = ModelId, AdditionalProperties = Metadata(answer),
            Choices = [new() { Index = 0, FinishReason = "stop", Message = new() { Role = "assistant", Content = answer.Text } }] };
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var turn = new Turn();
        var started = false;
        await foreach (var update in SendTurnAsync(FromChat(request), true, ct))
        {
            if (!started) { yield return Chunk(new() { Role = "assistant" }); started = true; }
            if (update.Delta is { } text) yield return Chunk(new() { Content = text });
            if (update.Completed is { } answer) yield return Chunk(new(), answer);
        }

        ChatCompletionUpdate Chunk(ChatCompletionDelta delta, Answer? answer = null) => new()
        {
            Id = "chatcmpl_" + turn.Id, Created = turn.Unix, Model = ModelId,
            AdditionalProperties = answer is null ? null : Metadata(answer),
            Choices = [new() { Index = 0, Delta = delta, FinishReason = answer is null ? null : "stop" }]
        };
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => Response(new(), await AnswerAsync(FromResponses(request), ct));

    private static ResponseResult Response(Turn turn, Answer? answer) => new()
    {
        Id = "resp_" + turn.Id, Model = ModelId, CreatedAt = turn.Unix, Status = answer is null ? "in_progress" : "completed",
        CompletedAt = answer is null ? null : DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        AdditionalProperties = answer is null ? null : Metadata(answer),
        Output = answer is null ? [] : [new ResponseInputMessage { Id = turn.MessageId, Role = ResponseRole.Assistant,
            Status = "completed", Content = new(new ResponseContentPart[] { new OutputTextPart(answer.Text) }) }]
    };

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var turn = new Turn();
        var seq = 0;
        await foreach (var update in SendTurnAsync(FromResponses(request), true, ct))
        {
            if (seq == 0)
            {
                yield return new ResponseCreated { SequenceNumber = seq++, Response = Response(turn, null) };
                yield return new ResponseOutputItemAdded { SequenceNumber = seq++, OutputIndex = 0,
                    Item = new() { Type = "message", Id = turn.MessageId, Role = "assistant", Status = "in_progress", Content = JsonSerializer.SerializeToElement(Array.Empty<object>()) } };
                yield return new ResponseContentPartAdded { SequenceNumber = seq++, OutputIndex = 0, ItemId = turn.MessageId,
                    Part = new() { Type = "output_text", Text = "", Annotations = [] } };
            }
            if (update.Delta is { } text)
                yield return new ResponseOutputTextDelta { SequenceNumber = seq++, Outputindex = 0, ItemId = turn.MessageId, Delta = text };
            if (update.Completed is { } answer)
            {
                var part = new ResponseStreamContentPart { Type = "output_text", Text = answer.Text, Annotations = [] };
                yield return new ResponseOutputTextDone { SequenceNumber = seq++, Outputindex = 0, ItemId = turn.MessageId, Text = answer.Text };
                yield return new ResponseContentPartDone { SequenceNumber = seq++, OutputIndex = 0, ItemId = turn.MessageId, Part = part };
                yield return new ResponseOutputItemDone { SequenceNumber = seq++, OutputIndex = 0, Item = new()
                    { Type = "message", Id = turn.MessageId, Role = "assistant", Status = "completed", Content = JsonSerializer.SerializeToElement(new[] { part }, ResponseJson.Default) } };
                yield return new ResponseCompleted { SequenceNumber = seq++, Response = Response(turn, answer) };
            }
        }
    }

    public async Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => Message(new(), await AnswerAsync(FromMessages(request), ct));

    private static MessagesResponse Message(Turn turn, Answer? answer) => new()
    {
        Id = turn.MessageId, Model = ModelId, Type = "message", Role = "assistant", StopReason = answer is null ? null : "end_turn",
        Content = answer is null ? [] : [new() { Type = "text", Text = answer.Text }], Metadata = answer is null ? null : Metadata(answer)
    };

    public async IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var turn = new Turn();
        var started = false;
        await foreach (var update in SendTurnAsync(FromMessages(request), true, ct))
        {
            if (!started)
            {
                yield return new() { Type = "message_start", Message = Message(turn, null) };
                yield return new() { Type = "content_block_start", Index = 0, ContentBlock = new() { Type = "text", Text = "" } };
                started = true;
            }
            if (update.Delta is { } text)
                yield return new() { Type = "content_block_delta", Index = 0, Delta = new() { Type = "text_delta", Text = text } };
            if (update.Completed is { } answer)
            {
                yield return new() { Type = "content_block_stop", Index = 0 };
                yield return new() { Type = "message_delta", Delta = new() { StopReason = "end_turn" } };
                yield return new() { Type = "message_stop", Metadata = Metadata(answer) };
            }
        }
    }

    internal async IAsyncEnumerable<UIMessagePart> StreamVercelAsync(ChatRequest request, string model, [EnumeratorCancellation] CancellationToken ct)
    {
        var turn = new Turn();
        var started = false;
        await foreach (var update in SendTurnAsync(FromVercel(request, model), true, ct))
        {
            if (!started)
            {
                yield return new StartStepUIPart();
                yield return new TextStartUIMessageStreamPart { Id = turn.MessageId };
                started = true;
            }
            if (update.Delta is { } text) yield return new TextDeltaUIMessageStreamPart { Id = turn.MessageId, Delta = text };
            if (update.Completed is { } answer)
            {
                yield return new TextEndUIMessageStreamPart { Id = turn.MessageId };
                for (var index = 0; index < answer.Sources.Length; index++)
                {
                    var source = answer.Sources[index];
                    yield return new SourceUIPart { SourceId = $"{turn.Id}/source/{index}", Url = source.Url, Title = source.Title };
                }
                yield return new FinishUIPart { FinishReason = "stop", MessageMetadata = new()
                    { Model = ModelId, Timestamp = turn.Started, Usage = new(), ProviderMetadata = Metadata(answer) } };
            }
        }
    }
}
