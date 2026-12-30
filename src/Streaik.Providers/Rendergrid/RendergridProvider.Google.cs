using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.ChatCompletions.Models;
using Streaik.Interactions.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class RendergridProvider
{
    // Only the two Google formats need a bridge; the other three have matching public contracts.
    private static JsonObject? GoogleOptions(ChatCompletionOptions request)
    {
        var fields = NativeMediaOptions.Read(Id, request.AdditionalProperties, new HashSet<string> { "model", "stream", "messages" }, true);
        if (!fields.TryGetValue("protocol", out var protocol)) return null;
        if (protocol.ValueKind != JsonValueKind.String || protocol.GetString() is not ("gemini" or "interactions"))
            throw new ProviderRequestException("Expected gemini or interactions for the Rendergrid chat bridge.");
        return ToObject(fields);
    }

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (GoogleOptions(request) is not { } options) return await base.CompleteChatAsync(request, headers, ct);
        var (path, body, gemini) = GoogleRequest(request, options, false);
        using var client = CreateClient();
        var result = await NativeHttp.PostAsync<JsonObject, JsonElement>(client, path, body, ChatAuth(), headers, Json, ct);
        if (gemini) return new GeminiChatWire.Turn(request.Model).Chunk(result, false).Deserialize<ChatCompletion>(Json)!;
        var turn = new InteractionTurn();
        turn.Observe(result, false);
        var (reason, calls, extras, usage) = turn.Finish(request.Model);
        return new() { Model = request.Model, Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Id = turn.Id,
            Usage = usage, Choices = [new() { Index = 0, FinishReason = reason, Message = new() {
                Content = string.Concat(turn.Text), ToolCalls = calls.Length == 0 ? null : calls, AdditionalProperties = extras } }] };
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (GoogleOptions(request) is not { } options)
        {
            await foreach (var update in base.StreamChatAsync(request, headers, ct)) yield return update;
            yield break;
        }
        var (path, body, gemini) = GoogleRequest(request, options, true);
        using var client = CreateClient();
        if (gemini)
        {
            var mapper = new GeminiChatWire.Turn(request.Model);
            await foreach (var frame in NativeHttp.StreamAsync<JsonObject, JsonElement>(client, path, body, ChatAuth(), headers, Json, _ => false, ct))
            {
                yield return mapper.Chunk(frame, true).Deserialize<ChatCompletionUpdate>(Json)!;
                if (String(Array(Property(frame, "candidates")).FirstOrDefault(), "finishReason") != null ||
                    String(Property(frame, "promptFeedback"), "blockReason") != null) break;
            }
            yield return mapper.Finish().Deserialize<ChatCompletionUpdate>(Json)!;
            yield break;
        }
        var turn = new InteractionTurn();
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await foreach (var frame in NativeHttp.StreamAsync<JsonObject, JsonElement>(client, path, body, ChatAuth(), headers, Json, _ => false, ct))
        {
            turn.Observe(frame, true);
            foreach (var chunk in turn.Text)
                yield return new() { Model = request.Model, Id = turn.Id, Created = created,
                    Choices = [new() { Index = 0, Delta = new() { Role = "assistant", Content = chunk } }] };
            turn.Text.Clear();
            if (turn.Terminal) break;
        }
        var (reason, calls, extras, usage) = turn.Finish(request.Model);
        for (var i = 0; i < calls.Length; i++)
        {
            var call = calls[i];
            yield return new() { Id = turn.Id, Model = request.Model, Created = created, Choices = [new() { Index = 0,
                Delta = new() { Role = "assistant", ToolCalls = [new() { Index = i, Id = call.Id, Type = "function",
                    Function = new() { Name = call.Function.Name, Arguments = call.Function.Arguments } }] } }] };
        }
        yield return new() { Id = turn.Id, Model = request.Model, Created = created, AdditionalProperties = extras,
            Choices = [new() { Index = 0, FinishReason = reason, Delta = new() }] };
        if (usage is not null && request.StreamOptions?.IncludeUsage != false)
            yield return new() { Id = turn.Id, Model = request.Model, Created = created, Usage = usage, Choices = [] };
    }

    private static (string Path, JsonObject Body, bool Gemini) GoogleRequest(ChatCompletionOptions request, JsonObject options, bool stream)
    {
        var gemini = (string?)options["protocol"] == "gemini";
        options.Remove("protocol");
        options.Remove("stream_options");
        var model = request.Model;
        if (!NativeVideoMedia.ValidId(model)) throw new ProviderRequestException("Invalid Rendergrid model ID.");
        if (gemini)
        {
            var payload = GeminiChatWire.Request(request, Id, preserveCallIds: true);
            payload.Remove("protocol");
            if (request.ReasoningEffort is { } level && payload["generationConfig"] is JsonObject config)
                config["thinkingConfig"] ??= JsonSerializer.SerializeToNode(new { thinkingLevel = level }, Json);
            return ($"v1beta/models/{model}:" + (stream ? "streamGenerateContent?alt=sse" : "generateContent"), payload, true);
        }
        var interaction = GoogleGeminiProvider.ChatInteraction(request, stream, null, null);
        var body = JsonSerializer.SerializeToNode(interaction, InteractionJson.Default)!.AsObject();
        var path = "v1beta/interactions";
        body["model"] = model;
        if (request.ReasoningEffort is { } effort)
        {
            body["generation_config"] ??= new JsonObject();
            body["generation_config"]!["thinking_level"] = JsonSerializer.SerializeToNode(effort, Json);
        }
        foreach (var (field, value) in options)
        {
            if (field == "tools" && body[field] is JsonArray tools && value is JsonArray additions)
                foreach (var tool in additions) tools.Add(tool?.DeepClone());
            else if (body[field] is JsonObject settings && value is JsonObject native)
                foreach (var (name, setting) in native) settings[name] = setting?.DeepClone();
            else body[field] = value?.DeepClone();
        }
        return (path, body, gemini);
    }

    private sealed class InteractionTurn
    {
        private readonly GoogleGeminiProvider.InteractionChatSteps observed = new();
        private JsonElement final;
        private string? finish;
        public string Id { get; } = "chatcmpl-" + Guid.NewGuid().ToString("N");
        public List<string> Text { get; } = [];
        public bool Terminal => finish != null;

        public void Observe(JsonElement frame, bool stream)
        {
            var type = String(frame, "event_type");
            if (type == "error" || Property(frame, "error").ValueKind == JsonValueKind.Object)
                throw new ProviderRequestException("Rendergrid text stream failed.", 502);
            if (!stream || type == "interaction.completed")
            {
                final = stream ? Property(frame, "interaction") : frame;
                finish = String(final, "status");
                if (!stream) foreach (var step in Array(Property(final, "steps")).Where(s => String(s, "type") == "model_output"))
                    foreach (var part in Array(Property(step, "content"))) if (String(part, "text") is { } text) Text.Add(text);
            }
            else
            {
                observed.Observe(frame, type);
                var delta = Property(frame, "delta");
                if (type == "step.delta" && String(delta, "type") == "text" && String(delta, "text") is { } text) Text.Add(text);
            }
        }

        public (string Reason, ChatCompletionMessageToolCall[] Calls, Dictionary<string, JsonElement> Extras, ChatCompletionUsage? Usage) Finish(string model)
        {
            if (finish is not ("completed" or "incomplete" or "requires_action" or "failed")) throw new IOException("Rendergrid did not complete the text turn.");
            var steps = observed.Complete(final);
            var calls = steps.Where(s => String(s, "type") == "function_call").Select(GoogleGeminiProvider.FunctionCall).ToArray();
            var extras = GoogleGeminiProvider.CaptureInteractionReplay(model, steps) ?? new();
            extras[RendergridProvider.Id] = JsonSerializer.SerializeToElement(new { steps, interaction = final }, Json);
            var raw = Property(final, "usage");
            var usage = GoogleGeminiProvider.ParseInteractionUsage(raw);
            // Keep native counters and cost without emitting typed fields such as total_tokens twice.
            if (usage != null) usage.AdditionalProperties = raw.Deserialize<ChatCompletionUsage>(Json)?.AdditionalProperties;
            var reason = finish switch { "incomplete" => "length", "failed" => "content_filter", _ => calls.Length > 0 ? "tool_calls" : "stop" };
            return (reason, calls, extras, usage);
        }
    }
}
