using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;

namespace Streaik.Providers.BotVerse;

public static class BotVerseRegistration
{
    public static IServiceCollection AddBotVerse(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, BotVerseProvider.Id, "https://botverse.duckdns.org/");
        return services.AddProvider<BotVerseProvider>(BotVerseProvider.Id);
    }
}

internal sealed class BotVerseProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IChatCompletionsProvider, INativeChatOptionsProvider, IModelListingProvider
{
    internal const string Id = "botverse";
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "max_tokens", "max_completion_tokens", "messages", "tools", "tool_choice", "response_format", "stream", "store" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        await Task.CompletedTask;
        yield return new() { Id = "Agent", Name = "BotVerse Agent", OwnedBy = "BotVerse", Type = "language" };
    }

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Tools.Any() || request.Functions?.Any() == true || request.ToolChoiceOption is not null
            || request.FunctionCall is not null || request.ResponseFormat is not null || request.NumberOfChoices is > 1)
            throw new ProviderRequestException("BotVerse supports text only, without tool calls, structured output, or multiple choices.", 422);

        var instructions = new List<string>();
        var turns = new List<string>();
        foreach (var message in request.Messages)
        {
            if (message.Role is not ("system" or "developer" or "user" or "assistant") || message.ToolCalls?.Any() == true
                || message.FunctionCall is not null || message.Content.Parts?.Any(part => part is not ChatMessageTextPart) == true)
                throw new ProviderRequestException("BotVerse accepts only system, user, and assistant text.", 422);
            var text = message.Content.Text?.Trim() ?? string.Join("\n\n", (message.Content.Parts ?? [])
                .OfType<ChatMessageTextPart>().Select(part => part.Text.Trim()).Where(text => text.Length > 0));
            if (text.Length == 0) continue;
            if (message.Role is "system" or "developer") instructions.Add(text);
            else turns.Add($"{message.Role}: {text}");
        }
        if (instructions.Count > 0) turns.Insert(0, "instructions:\n" + string.Join("\n\n", instructions));
        if (turns.Count == 0) throw new ProviderRequestException("BotVerse requires a nonempty prompt.");

        var payload = NativeMediaOptions.Read(Id, request.AdditionalProperties, Controls);
        NativeMediaOptions.Set(payload, "prompt", string.Join("\n\n", turns));
        if ((request.MaxCompletionTokens ?? request.MaxTokens) is { } max) NativeMediaOptions.Set(payload, "max_tokens", max);

        var key = MediaHttp.RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var raw = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, "api/v1/agents/me/generate", payload,
            h => h.Authorization = new("Bearer", key), headers, Json, ct);
        if (raw.ValueKind != JsonValueKind.Object) throw new JsonException("BotVerse returned an invalid generation response.");
        var textOutput = raw.TryGetProperty("text", out var textValue) && textValue.ValueKind == JsonValueKind.String ? textValue.GetString() : "";
        var usage = raw.TryGetProperty("tokens_used", out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var count) && count >= 0
            ? new ChatCompletionUsage { CompletionTokens = count, TotalTokens = count } : null;
        return new()
        {
            Id = $"chatcmpl_{Guid.NewGuid():N}", Model = request.Model, Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Usage = usage,
            Choices = [new() { Index = 0, FinishReason = "stop", Message = new() { Role = "assistant", Content = textOutput ?? "" } }],
            AdditionalProperties = NativeMediaOptions.Metadata("providerMetadata", NativeMediaOptions.Metadata(Id, raw))
        };
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await CompleteChatAsync(request, headers, ct);
        yield return Chunk(new() { Role = "assistant" });
        var text = result.Choices.Single().Message.Content ?? "";
        for (var start = 0; start < text.Length;)
        {
            ct.ThrowIfCancellationRequested();
            var end = Math.Min(start + 256, text.Length);
            if (end < text.Length && char.IsHighSurrogate(text[end - 1])) end++;
            yield return Chunk(new() { Content = text[start..end] });
            start = end;
        }
        yield return Chunk(new(), "stop");

        ChatCompletionUpdate Chunk(ChatCompletionDelta delta, string? finish = null) => new()
        {
            Id = result.Id, Created = result.Created, Model = result.Model,
            Choices = [new() { Index = 0, Delta = delta, FinishReason = finish }],
            Usage = finish is null ? null : result.Usage, AdditionalProperties = finish is null ? null : result.AdditionalProperties
        };
    }
}
