using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.ChatCompletions.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.OrqAgentRuntime;

public sealed partial class OrqAgentRuntimeProvider
{
    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var frame in InvokeAsync(InvokeBody(request, false), false, headers, ct))
        {
            if (frame.Error is { } error) throw new ProviderRequestException(error, 502);
            return new ChatCompletion
            {
                Id = frame.Turn.Id, Created = frame.Turn.Created, Model = request.Model, SystemFingerprint = String(frame.Raw, "system_fingerprint"),
                Choices = frame.Choices.Select(choice => new ChatCompletionChoice
                {
                    Index = choice.Index, FinishReason = choice.Finish ?? (choice.Tools.Length == 0 ? "stop" : "tool_calls"),
                    Message = Element(ChatMessage(choice, false, Citations(frame.Raw))).Deserialize<ChatCompletionResponseMessage>(Json)!
                }).ToArray(),
                Usage = ChatUsage(frame.Usage), AdditionalProperties = NativeTextTask.Metadata(Id, Metadata(request.Model, frame.Raw))
            };
        }
        throw new IOException("Orq returned no response.");
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        string? id = null;
        long? created = null;
        var roleSent = new HashSet<int>();
        Turn? turn = null;
        await foreach (var frame in InvokeAsync(InvokeBody(request, true), true, headers, ct))
        {
            if (frame.Error is { } error) throw new ProviderRequestException(error, 502);
            turn = frame.Turn;
            id ??= frame.Turn.Id;
            created ??= frame.Turn.Created;
            yield return new ChatCompletionUpdate
            {
                Id = id, Created = created.Value, Model = request.Model, SystemFingerprint = String(frame.Raw, "system_fingerprint"),
                Choices = frame.Choices.Select(choice => new ChatCompletionStreamChoice
                {
                    Index = choice.Index, FinishReason = choice.Finish,
                    Delta = Element(ChatMessage(choice, true, role: roleSent.Add(choice.Index))).Deserialize<ChatCompletionDelta>(Json)!
                }).ToArray(),
                Usage = ChatUsage(frame.Usage), AdditionalProperties = NativeTextTask.Metadata(Id, Metadata(request.Model, frame.Raw))
            };
        }
        if (turn is null) throw new IOException("Orq returned an empty stream.");
        var unfinished = turn.Choices.Where(pair => pair.Value.Finish is null).Select(pair => new ChatCompletionStreamChoice
            { Index = pair.Key, FinishReason = pair.Value.Tools.Any() ? "tool_calls" : "stop" }).ToArray();
        if (unfinished.Length > 0) yield return new ChatCompletionUpdate
            { Id = id!, Model = request.Model, Created = created!.Value, Choices = unfinished };
    }

    private static Dictionary<string, object?> ChatMessage(ChoiceDelta choice, bool stream, object[]? citations = null, bool role = true)
    {
        var fields = Object(choice.Raw);
        if (role) fields["role"] = String(choice.Raw, "role") ?? "assistant";
        else fields.Remove("role");
        fields.Remove("reasoning_content");
        Set("content", choice.Text);
        Set("reasoning", choice.Reasoning);
        if (!stream && citations is { Length: > 0 }) fields["annotations"] = citations;
        var tools = choice.Tools.Where(tool => !stream || tool.Announced || tool.Arguments is not null).Select(tool =>
        {
            var call = new Dictionary<string, object?>();
            if (stream) call["index"] = tool.Index;
            if (!stream || tool.Announced)
            {
                call["id"] = tool.State.Id;
                call["type"] = "function";
            }
            var function = new Dictionary<string, object?>();
            if ((!stream || tool.Announced) && tool.State.Name is { } name) function["name"] = name;
            if ((stream ? tool.Arguments : tool.State.Arguments) is { } arguments) function["arguments"] = arguments;
            call["function"] = function;
            return call;
        }).ToArray();
        if (tools.Length > 0) fields["tool_calls"] = tools;
        else fields.Remove("tool_calls");
        return fields;

        void Set(string name, string? value)
        {
            if (value is not null) fields[name] = value;
            else fields.Remove(name);
        }
    }
}
