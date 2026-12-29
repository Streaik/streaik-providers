using System.Text.Json;
using System.Text.Json.Nodes;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class HopscotchLabsProvider
{
    internal static void PrepareCompletion(Dictionary<string, JsonElement> body)
    {
        var turns = Array(body.GetValueOrDefault("messages")).ToArray();
        if (Array(body.GetValueOrDefault("tools")).Any() || body.ContainsKey("tool_choice") || body.ContainsKey("functions") || body.ContainsKey("function_call"))
            throw new ProviderRequestException("Text completions cannot use chat tools.", 422);
        body.Remove("tools"); // ChatCompletionOptions serializes an empty default collection.
        if (body.ContainsKey("prompt"))
        {
            // Native prompts can also be arrays of strings or token IDs. Never drop conversation history.
            if (turns.Length != 0) throw new ProviderRequestException("Send a completion prompt or chat messages, not both.", 422);
        }
        else
        {
            if (turns.Length != 1 || String(turns[0], "role") != "user")
                throw new ProviderRequestException("Text completions require a single user prompt.", 422);
            var prompt = Property(turns[0], "content");
            if (Array(prompt).ToArray() is [var text] && String(text, "type") == "text") prompt = Property(text, "text");
            if (prompt.ValueKind != JsonValueKind.String) throw new ProviderRequestException("Text completions require text.", 422);
            body["prompt"] = prompt;
        }
        body.Remove("messages");
        if (body.Remove("max_completion_tokens", out var max)) body.TryAdd("max_tokens", max);
    }

    internal static JsonElement FromCompletion(JsonElement raw, bool stream)
    {
        var result = JsonObject.Create(raw)!;
        result["object"] = stream ? "chat.completion.chunk" : "chat.completion";
        if (result["choices"] is JsonArray choices)
            foreach (var choice in choices.OfType<JsonObject>())
            {
                choice[stream ? "delta" : "message"] = new JsonObject { ["role"] = "assistant", ["content"] = choice["text"]?.DeepClone() };
                choice.Remove("text");
            }
        return JsonSerializer.SerializeToElement(result, Json);
    }
}
