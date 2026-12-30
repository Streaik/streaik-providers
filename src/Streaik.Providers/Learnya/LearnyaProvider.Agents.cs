using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Streaik.ChatCompletions.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class LearnyaProvider
{
    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!request.Model.StartsWith(AgentPrefix, StringComparison.Ordinal))
            return await base.CompleteChatAsync(request, headers, ct);

        // Even a non-streaming client must not get a queued run that needs a stored thread.
        var result = new ChatCompletion { Model = request.Model };
        var text = new StringBuilder();
        await foreach (var chunk in AgentAsync(request, headers, ct))
        {
            result.Id ??= chunk.Id;
            if (result.Created == 0) result.Created = chunk.Created;
            result.Usage = chunk.Usage ?? result.Usage;
            result.ServiceTier ??= chunk.ServiceTier;
            result.SystemFingerprint ??= chunk.SystemFingerprint;
            if (chunk.AdditionalProperties is { } fields)
                foreach (var (name, value) in fields) (result.AdditionalProperties ??= [])[name] = value;
            foreach (var choice in chunk.Choices) text.Append(choice.Delta.Content);
        }
        result.Choices = [new() { Index = 0, FinishReason = "stop", Message = new() { Role = "assistant", Content = text.ToString() } }];
        return result;
    }

    public override IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => request.Model.StartsWith(AgentPrefix, StringComparison.Ordinal) ? AgentAsync(request, headers, ct)
            : base.StreamChatAsync(request, headers, ct);

    private async IAsyncEnumerable<ChatCompletionUpdate> AgentAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var agent = request.Model[AgentPrefix.Length..];
        if (!NativeVideoMedia.ValidId(agent)) throw new ProviderRequestException("Invalid Learnya agent ID.", 422);
        if (request.Tools?.Any() == true || request.ToolChoice is not null)
            throw new ProviderRequestException("Learnya agents use their own tools.", 422);

        var options = ChatPayload(request, true);
        var body = options.Where(p => p.Key is "messages" or "reasoning_effort" or "metadata" or "context").ToDictionary();
        NativeMediaOptions.Set(body, "model", agent);
        NativeMediaOptions.Set(body, "store", false);
        NativeMediaOptions.Set(body, "stream", true);
        NativeMediaOptions.Set(body, "streamTransport", "sse");
        NativeMediaOptions.Set(body, "stream_options", new { include_usage = true });
        using var client = CreateClient();
        using var message = NativeHttp.Post($"agents/{agent}/chat/completions", body, ChatAuth(), headers, Json, "text/event-stream");
        using var response = await NativeHttp.SendAsync(client, message, ct);
        ChatCompletionUpdate? terminal = null;
        await foreach (var (name, data) in NativeHttp.ReadNamedSseAsync(response, ct))
        {
            if (name == "withheld") throw new IOException("Learnya withheld the agent response.");
            if (data == "[DONE]")
            {
                if (terminal is null) throw new IOException("Learnya did not confirm the agent completed.");
                yield return terminal;
                yield break;
            }
            var chunk = JsonSerializer.Deserialize<ChatCompletionUpdate>(data, Json) ?? throw new JsonException("Missing Learnya chunk.");
            if (name == "error" || chunk.AdditionalProperties?.ContainsKey("error") == true) throw new IOException("Learnya agent stream failed.");
            // finish_reason is stop even on failure. Only the provider's runStatus distinguishes the outcomes.
            var native = chunk.AdditionalProperties?.GetValueOrDefault(Id) ?? default;
            switch (String(native, "runStatus"))
            {
                case "failed": throw new IOException("Learnya agent failed.");
                case "canceled": throw new IOException("Learnya agent canceled.");
                case "completed": terminal = chunk; break;
                default:
                    if (terminal is not null && !chunk.Choices.Any()) terminal.Usage = chunk.Usage ?? terminal.Usage;
                    else yield return chunk;
                    break;
            }
        }
        throw new IOException("Incomplete Learnya agent event stream.");
    }
}
