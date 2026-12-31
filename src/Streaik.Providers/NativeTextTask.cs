using System.Text.Json;
using Streaik.ChatCompletions.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

// Native text-only endpoints can reuse the existing Chat Completions bridges.
internal static class NativeTextTask
{
    internal static string Text(ChatMessageContent content)
        => content.Text ?? string.Concat((content.Parts ?? []).Select(part => part is ChatMessageTextPart text
            ? text.Text : throw new ProviderRequestException("This model accepts text input only.", 422)));

    internal static void Validate(ChatCompletionOptions request)
    {
        if (request.Tools?.Any() == true || request.Messages.Any(message => message.Role is not ("user" or "assistant" or "system" or "developer")))
            throw new ProviderRequestException("This model does not accept tool calls.", 422);
        if (request.ResponseFormat is { } format && String(JsonSerializer.SerializeToElement(format, Json), "type") != "text")
            throw new ProviderRequestException("This model accepts text output only.", 422);
    }

    internal static ChatCompletion Result(string model, string provider, string text, object raw)
        => new() { Id = $"chatcmpl_{Guid.NewGuid():N}", Model = model, Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Choices = [new() { Index = 0, FinishReason = "stop", Message = new() { Role = "assistant", Content = text } }],
            AdditionalProperties = Metadata(provider, raw) };

    internal static Dictionary<string, JsonElement> Metadata(string provider, object raw)
        => new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(new Dictionary<string, object> { [provider] = raw }, Json) };

    internal static ChatCompletionUpdate Completed(ChatCompletion result)
    {
        var choice = result.Choices.Single();
        var message = choice.Message;
        var fields = message.AdditionalProperties;
        if (message.Annotations is { } annotations)
        {
            fields = fields is null ? [] : new(fields);
            fields["annotations"] = JsonSerializer.SerializeToElement(annotations, Json);
        }
        return new() { Id = result.Id, Model = result.Model, Created = result.Created, Usage = result.Usage, AdditionalProperties = result.AdditionalProperties,
            Choices = [new() { Index = 0, FinishReason = string.IsNullOrEmpty(choice.FinishReason) ? "stop" : choice.FinishReason,
                Delta = new() { Role = "assistant", Content = message.Content, AdditionalProperties = fields } }] };
    }
}
