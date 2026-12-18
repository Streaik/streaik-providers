using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.KalpaLabs;

internal sealed partial class KalpaLabsProvider : IChatCompletionsProvider, IResponsesProvider, IMessagesProvider
{
    private const string Tool = "generate_speech", ReceiptPrefix = "kalpa_speech_";

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var plan = ChatPlan(request, false);
        var (body, _) = await ReadBufferedAsync(plan, headers, ct);
        var id = Guid.NewGuid().ToString("N");
        var text = Reply(body);
        return new() { Id = "chatcmpl_" + id, Model = request.Model, Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Choices = [new() { Index = 0, FinishReason = "stop", Message = new() { Role = "assistant", Content = text,
                Audio = Wav(body) is { } wav ? new() { Id = ReceiptPrefix + id, Data = wav, Transcript = text ?? "" } : null } }],
            AdditionalProperties = NativeMediaOptions.Metadata("providerMetadata", NativeMediaOptions.Metadata(Id, body)) };
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var plan = ChatPlan(request, true);
        var id = Guid.NewGuid().ToString("N");
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await foreach (var frame in ReadStreamAsync(plan, headers, ct))
        {
            if (frame.Kind == "meta") yield return Chunk(new() { Role = "assistant", Audio = new() { Id = ReceiptPrefix + id,
                AdditionalProperties = NativeMediaOptions.Metadata("providerMetadata", NativeMediaOptions.Metadata(Id, frame.Body)) } });
            if (frame.Audio is { } audio) yield return Chunk(new() { Audio = new() { Data = audio } });
            if (frame.Kind == "end")
            {
                var text = String(frame.Body, "text");
                if (text is not null) yield return Chunk(new() { Content = text, Audio = new() { Transcript = text } });
                var end = Chunk(new(), "stop");
                end.AdditionalProperties = NativeMediaOptions.Metadata("providerMetadata", NativeMediaOptions.Metadata(Id, frame.Body));
                yield return end;
            }
        }

        ChatCompletionUpdate Chunk(ChatCompletionDelta delta, string? finish = null) => new() { Id = "chatcmpl_" + id, Created = created,
            Model = request.Model, Choices = [new() { Index = 0, Delta = delta, FinishReason = finish }] };
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var plan = ResponsesPlan(request, false);
        var (body, _) = await ReadBufferedAsync(plan, headers, ct);
        var wire = new AgentResponses(request.Model!, Id);
        if (Reply(body) is { } text) wire.Add(wire.Message(text));
        wire.Add(Mcp(ReceiptPrefix + Guid.NewGuid().ToString("N"), Arguments(plan), AudioResult(Wav(body), "audio/wav", body, true)));
        return wire.Complete(body);
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var plan = ResponsesPlan(request, true);
        var wire = new AgentResponses(request.Model!, Id);
        var id = ReceiptPrefix + Guid.NewGuid().ToString("N");
        var index = 0;
        await foreach (var frame in ReplayableStream(plan, headers, ct))
        {
            if (frame.Kind == "meta") { yield return wire.Created(); yield return wire.InProgress(frame.Body); }
            if (frame.Audio is { } audio)
                foreach (var evt in wire.Tool(Mcp($"{id}_chunk_{index++}", "{}", AudioResult(audio, "audio/pcm", frame.Body, false)))) yield return evt;
            if (frame.Kind == "end")
            {
                if (String(frame.Body, "text") is { } text) foreach (var evt in wire.Text(text)) yield return evt;
                foreach (var evt in wire.Tool(Mcp(id, Arguments(plan), AudioResult(null, "audio/pcm", frame.Body, true, frame.Wav)))) yield return evt;
                yield return wire.Finished(frame.Body);
            }
        }
    }

    public async Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var plan = MessagesPlan(request, false);
        var (body, _) = await ReadBufferedAsync(plan, headers, ct);
        var id = Guid.NewGuid().ToString("N");
        var message = Message(id, request.Model!, "end_turn");
        if (Reply(body) is { } text) message.Content.Add(new() { Type = "text", Text = text });
        message.Content.AddRange(McpBlocks(ReceiptPrefix + id, Arguments(plan), AudioResult(Wav(body), "audio/wav", body, true)));
        message.Metadata = NativeMediaOptions.Metadata(Id, body);
        return message;
    }

    public async IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var plan = MessagesPlan(request, true);
        var id = Guid.NewGuid().ToString("N");
        var index = 0;
        await foreach (var frame in ReplayableStream(plan, headers, ct))
        {
            if (frame.Kind == "meta") yield return new() { Type = "message_start", Message = Message(id, request.Model!) };
            if (frame.Audio is { } audio)
                foreach (var evt in Blocks(McpBlocks($"{ReceiptPrefix}{id}_chunk_{index}", "{}", AudioResult(audio, "audio/pcm", frame.Body, false)))) yield return evt;
            if (frame.Kind == "end")
            {
                if (String(frame.Body, "text") is { } text) foreach (var evt in Blocks([new() { Type = "text", Text = text }])) yield return evt;
                foreach (var evt in Blocks(McpBlocks(ReceiptPrefix + id, Arguments(plan), AudioResult(null, "audio/pcm", frame.Body, true, frame.Wav)))) yield return evt;
                yield return new() { Type = "message_delta", Delta = new() { StopReason = "end_turn" }, Usage = new() };
                yield return new() { Type = "message_stop", Metadata = NativeMediaOptions.Metadata(Id, frame.Body) };
            }
        }

        IEnumerable<MessageStreamPart> Blocks(IEnumerable<MessageContentBlock> blocks)
        {
            foreach (var block in blocks)
            {
                yield return new() { Type = "content_block_start", Index = index, ContentBlock = block.Type == "text" ? new() { Type = "text", Text = "" } : block };
                if (block.Type == "text") yield return new() { Type = "content_block_delta", Index = index, Delta = new() { Type = "text_delta", Text = block.Text } };
                yield return new() { Type = "content_block_stop", Index = index++ };
            }
        }
    }

    internal async IAsyncEnumerable<UIMessagePart> StreamVercelAsync(ChatRequest request, string model, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var wire = JsonSerializer.SerializeToElement(request, Json);
        CheckChatOptions(wire);
        var options = ReadOptions(request.ProviderMetadata is { } metadata && metadata.TryGetValue(Id, out var scoped)
            ? new Dictionary<string, JsonElement> { [Id] = scoped } : null);
        var plan = ConversationPlan(model, Property(wire, "messages"), "parts", options, wire, streaming: true);
        var id = ReceiptPrefix + Guid.NewGuid().ToString("N");
        await foreach (var frame in ReplayableStream(plan, headers, ct))
        {
            if (frame.Kind == "meta")
            {
                yield return new StartStepUIPart();
                yield return new ToolCallPart { ToolCallId = id, ToolName = Tool, Title = "Generate speech", ProviderExecuted = true, Dynamic = true,
                    Input = JsonSerializer.Deserialize<JsonElement>(Arguments(plan), Json),
                    ProviderMetadata = new() { [Id] = new() { ["response"] = frame.Body } } };
            }
            if (frame.Audio is { } audio) yield return new ToolOutputAvailablePart { ToolCallId = id, ProviderExecuted = true, Dynamic = true,
                Preliminary = true, Output = AudioResult(audio, "audio/pcm", frame.Body, false) };
            if (frame.Kind == "end")
            {
                if (String(frame.Body, "text") is { } text)
                {
                    yield return new TextStartUIMessageStreamPart { Id = id + "_text" };
                    yield return new TextDeltaUIMessageStreamPart { Id = id + "_text", Delta = text };
                    yield return new TextEndUIMessageStreamPart { Id = id + "_text" };
                }
                yield return new ToolOutputAvailablePart { ToolCallId = id, ProviderExecuted = true, Dynamic = true,
                    Output = AudioResult(null, "audio/pcm", frame.Body, true, frame.Wav) };
                yield return new FinishUIPart { FinishReason = "stop", MessageMetadata = new() { Model = Id + "/" + model, Usage = new(),
                    Timestamp = DateTimeOffset.UtcNow, ProviderMetadata = NativeMediaOptions.Metadata(Id, frame.Body) } };
            }
        }
    }

    private static SpeechPlan ChatPlan(ChatCompletionOptions request, bool streaming)
    {
        var wire = JsonSerializer.SerializeToElement(request, Json);
        CheckChatOptions(wire);
        if (request.NumberOfChoices is > 1 || request.Audio?.Format is { } format && Format(format, streaming) != streaming)
            throw new ProviderRequestException("KalpaLabs chat supports one response, with WAV when buffered or PCM when streaming.", 422);
        var options = ReadOptions(request.AdditionalProperties);
        return ConversationPlan(request.Model, Property(wire, "messages"), "content", options, wire, streaming, String(Property(wire, "audio"), "voice"));
    }

    private static SpeechPlan ResponsesPlan(ResponseRequest request, bool streaming)
    {
        var wire = JsonSerializer.SerializeToElement(request, ResponseJson.Default);
        CheckChatOptions(wire);
        return ConversationPlan(request.Model!, Property(wire, "input"), "content", ReadOptions(request.AdditionalProperties), wire, streaming);
    }

    private static SpeechPlan MessagesPlan(MessagesRequest request, bool streaming)
    {
        var wire = JsonSerializer.SerializeToElement(request, MessagesJson.Default);
        CheckChatOptions(wire);
        return ConversationPlan(request.Model!, Property(wire, "messages"), "content", ReadOptions(request.AdditionalProperties), wire, streaming);
    }

    private static void CheckChatOptions(JsonElement wire)
    {
        if (Array(Property(wire, "tools")).Any() || Array(Property(wire, "mcp_servers")).Any()
            || new[] { "tool_choice", "toolChoice", "response_format", "responseFormat", "text", "output_config", "thinking", "reasoning", "instructions",
                "previous_response_id", "conversation", "system" }.Any(field => Property(wire, field).ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            || Property(wire, "store").ValueKind == JsonValueKind.True || Property(wire, "background").ValueKind == JsonValueKind.True)
            throw new ProviderRequestException("KalpaLabs chat supports inline conversation history, not tools, schemas, system instructions, or stored sessions.", 422);
    }

    private static SpeechPlan ConversationPlan(string model, JsonElement items, string field, Dictionary<string, JsonElement> options,
        JsonElement wire, bool streaming, string? voice = null)
    {
        var (_, modelVoice) = ModelParts(model);
        var named = modelVoice is not null || voice is not null || options.TryGetValue("voice", out var nativeVoice) && nativeVoice.ValueKind == JsonValueKind.String;
        if (Property(wire, "temperature").ValueKind == JsonValueKind.Number)
        {
            var hasParameters = options.TryGetValue("params", out var raw);
            if (hasParameters && raw.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("KalpaLabs params must be an object.");
            var parameters = hasParameters ? JsonObject.Create(raw)! : new JsonObject();
            if (!parameters.ContainsKey("temperature")) parameters["temperature"] = Property(wire, "temperature").GetDouble();
            options["params"] = JsonSerializer.SerializeToElement(parameters, Json);
        }
        var text = items.ValueKind == JsonValueKind.String ? items.GetString() : null;
        if (!options.ContainsKey("conversation"))
        {
            if (named)
            {
                var user = Array(items).LastOrDefault(item => String(item, "role") == "user");
                if (user.ValueKind == JsonValueKind.Object) text = ReadTurn(user, field, allowAudio: false).Text;
            }
            else
            {
                var turns = new JsonArray();
                if (text is not null) turns.Add(Turn("0", text));
                foreach (var item in Array(items))
                {
                    if (String(item, "type") == "mcp_call" && String(item, "server_label") == Id && IsReceipt(String(item, "id")))
                    {
                        if (Replay(Property(item, "output")) is { } audio)
                        {
                            if (turns.LastOrDefault() is JsonObject last && last["speaker"]?.GetValue<string>() == "1" && last["audio_wav_b64"] is null) last["audio_wav_b64"] = audio;
                            else turns.Add(Turn("1", wav: audio));
                        }
                        continue;
                    }
                    var role = String(item, "role");
                    if (role is not ("user" or "assistant")) throw new ProviderRequestException("KalpaLabs chat requires user or assistant turns.", 422);
                    var (content, wav) = ReadTurn(item, field, allowAudio: true);
                    if (content is not null || wav is not null) turns.Add(Turn(role == "assistant" ? "1" : "0", content, wav));
                }
                if (turns.Count == 0) throw new ProviderRequestException("KalpaLabs requires conversation input.");
                turns.Add(Turn(PullString(options, "speaker") ?? "1"));
                options["conversation"] = JsonSerializer.SerializeToElement(turns, Json);
            }
        }
        return MakePlan(model, text, voice, options, streaming);
    }

    private static (string? Text, string? Wav) ReadTurn(JsonElement item, string field, bool allowAudio)
    {
        var content = Property(item, field);
        var text = new List<string>();
        var assistant = String(item, "role") == "assistant";
        string? wav = null, replay = null;
        if (content.ValueKind == JsonValueKind.String) text.Add(content.GetString()!);
        foreach (var part in Array(content))
        {
            var type = String(part, "type");
            if (type is "text" or "input_text" or "output_text") { if (String(part, "text") is { } value) text.Add(value); continue; }
            if (assistant && (type is "step-start" or "start-step" || type == "mcp_tool_use" && String(part, "server_name") == Id && IsReceipt(String(part, "id")))) continue;
            if (assistant && type == "mcp_tool_result" && IsReceipt(String(part, "tool_use_id")))
            {
                var receipt = Property(part, "content");
                if (receipt.ValueKind == JsonValueKind.String) replay ??= Replay(receipt);
                else if (Array(receipt).Select(x => String(x, "text")).FirstOrDefault(s => s is not null) is { } json)
                    replay ??= Replay(JsonSerializer.SerializeToElement(json));
                continue;
            }
            if (assistant && (type == "dynamic-tool" && String(part, "toolName") == Tool || type == "tool-" + Tool)
                && Property(part, "providerExecuted").ValueKind == JsonValueKind.True && IsReceipt(String(part, "toolCallId")))
            { replay ??= Replay(Property(part, "output")); continue; }
            if (!allowAudio || wav is not null) throw new ProviderRequestException("KalpaLabs accepts text and one inline WAV per conversation turn.", 422);
            var inline = Property(part, "input_audio");
            var source = Property(part, "source");
            wav = type switch
            {
                "input_audio" when String(inline, "format") == "wav" => String(inline, "data"),
                "document" when String(source, "type") == "base64" && String(source, "media_type") is "audio/wav" or "audio/x-wav" => String(source, "data"),
                "input_file" or "output_file" => WavUrl(String(part, "file_data")),
                "file" => WavUrl(String(part, "url") ?? String(Property(part, "file"), "file_data")),
                _ => null
            };
            ValidateAudio(wav, pcm: false, request: true);
        }
        var output = Property(item, "audio");
        if (assistant && IsReceipt(String(output, "id")) && String(output, "data") is { } audio && replay is null)
        {
            // Buffered Chat Completions contains a WAV. Streaming carries PCM plus the upstream format metadata.
            var meta = Property(Property(output, "providerMetadata"), Id);
            if (Property(meta, "sample_rate").ValueKind == JsonValueKind.Number)
            {
                ValidateAudio(audio, pcm: true, request: true);
                replay = PcmWave(Convert.FromBase64String(audio), ReadRate(Property(meta, "sample_rate"), request: true));
            }
            else replay = audio;
        }
        wav ??= replay;
        if (wav is not null) ValidateAudio(wav, pcm: false, request: true);
        return (text.Count == 0 ? null : string.Join('\n', text), wav);
    }

    private static bool IsReceipt(string? value) => value?.StartsWith(ReceiptPrefix, StringComparison.Ordinal) == true;
    private static string? WavUrl(string? value) => value?.StartsWith("data:audio/wav;base64,", StringComparison.OrdinalIgnoreCase) == true ? value[22..]
        : value?.StartsWith("data:audio/x-wav;base64,", StringComparison.OrdinalIgnoreCase) == true ? value[24..] : null;

    private static string? Replay(JsonElement output)
    {
        if (output.ValueKind == JsonValueKind.String)
        {
            try { output = JsonSerializer.Deserialize<JsonElement>(output.GetString()!, Json); }
            catch (JsonException) { throw new ProviderRequestException("Invalid KalpaLabs speech history."); }
        }
        var data = String(Property(output, "structuredContent"), "replay_wav_b64")
            ?? Array(Property(output, "content")).Where(part => String(part, "type") == "audio" && String(part, "mimeType") == "audio/wav")
                .Select(part => String(part, "data")).FirstOrDefault();
        if (data is not null) ValidateAudio(data, pcm: false, request: true);
        return data;
    }

    private static string? Reply(JsonElement body) => String(Property(body, "reply"), "text");
    private static string Arguments(SpeechPlan plan) => JsonSerializer.Serialize(new { model = plan.Model }, Json);
    private static ResponseMcpCallItem Mcp(string id, string args, JsonElement output) => new()
        { Id = id, Name = Tool, ServerLabel = Id, Arguments = args, Status = "completed", Output = output };
    private static MessagesResponse Message(string id, string model, string? stop = null) => new()
        { Id = "msg_" + id, Model = model, Role = "assistant", Content = [], Usage = new(), StopReason = stop };
    private static IEnumerable<MessageContentBlock> McpBlocks(string id, string args, JsonElement output)
    {
        yield return new() { Type = "mcp_tool_use", Id = id, Name = Tool, ServerName = Id, Input = JsonSerializer.Deserialize<JsonElement>(args, Json) };
        yield return new() { Type = "mcp_tool_result", ToolUseId = id, IsError = false, Content = new MessagesContent(output.GetRawText()) };
    }

    private static JsonElement AudioResult(string? data, string mime, JsonElement body, bool completed, string? wav = null) => JsonSerializer.SerializeToElement(new
    {
        content = data is null ? [] : new[] { new { type = "audio", mimeType = mime, data } },
        structuredContent = wav is null ? (object)new { completed, response = body } : new { completed, response = body, replay_wav_b64 = wav }
    }, Json);

    private async IAsyncEnumerable<(string Kind, JsonElement Body, string? Audio, string? Wav)> ReplayableStream(SpeechPlan plan,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var pcm = new MemoryStream();
        await foreach (var frame in ReadStreamAsync(plan, headers, ct))
        {
            if (frame.Audio is { } audio)
            {
                var bytes = Decode(audio, pcm: true);
                if (pcm.Length + bytes.Length + 44 > MaxAudioBytes) throw new IOException("KalpaLabs audio exceeds the replay size limit.");
                pcm.Write(bytes);
            }
            yield return (frame.Kind, frame.Body, frame.Audio, frame.Kind == "end" && pcm.Length > 0
                ? PcmWave(pcm.GetBuffer().AsSpan(0, (int)pcm.Length), frame.Rate) : null);
        }
    }

    private static string PcmWave(ReadOnlySpan<byte> pcm, int rate)
    {
        var length = pcm.Length;
        var wav = new byte[length + 44];
        "RIFF"u8.CopyTo(wav);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4), length + 36);
        "WAVEfmt "u8.CopyTo(wav.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20), 1);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22), 1);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24), rate);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28), checked(rate * 2));
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32), 2);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34), 16);
        "data"u8.CopyTo(wav.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40), length);
        pcm.CopyTo(wav.AsSpan(44));
        return Convert.ToBase64String(wav);
    }
}
