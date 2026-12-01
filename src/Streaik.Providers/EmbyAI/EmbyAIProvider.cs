using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class EmbyAIProviderRegistration
{
    public static IServiceCollection AddEmbyAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, EmbyAIProvider.Id, "https://api.emby.ai/v1/");
        return services.AddProvider<EmbyAIProvider>(EmbyAIProvider.Id);
    }
}

internal sealed class EmbyAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "embyai";

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        var listing = await FetchModelsAsync(key, ct);
        foreach (var item in Array(Property(listing, "data")))
        {
            if (String(item, "id") is not { Length: > 0 } model) continue;
            yield return new Model
            {
                Id = model, Name = model, OwnedBy = String(item, "owned_by") ?? Id,
                ContextWindow = Integer(item, "context_length"), MaxTokens = Integer(item, "max_output_tokens"),
                Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item)
            };
        }
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        // EmbyAI only returns a complete JSON response. Never send an SSE request upstream.
        PrepareCompatibleRequest(request);
        var payload = NativeOptionsPayload.Build(request, Id, Json, false);
        payload.Remove("stream_options");
        using var client = CreateClient();
        var result = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, ChatCompletion>(client, ChatEndpointPath,
            payload, ChatAuth(), headers, Json, ct);
        var id = string.IsNullOrWhiteSpace(result.Id) ? Guid.NewGuid().ToString("n") : result.Id;
        var created = result.Created > 0 ? result.Created : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var model = string.IsNullOrWhiteSpace(result.Model) ? request.Model : result.Model;
        var choices = result.Choices?.ToArray() ?? [];
        if (choices.Length > 0)
            yield return new ChatCompletionUpdate
            {
                Id = id, Created = created, Model = model, AdditionalProperties = result.AdditionalProperties,
                Choices = choices.Select(choice => new ChatCompletionStreamChoice
                {
                    Index = choice.Index, Delta = ToDelta(choice.Message), Logprobs = choice.Logprobs,
                    AdditionalProperties = choice.AdditionalProperties
                }).ToArray()
            };
        yield return new ChatCompletionUpdate
        {
            Id = id, Created = created, Model = model, Usage = result.Usage,
            AdditionalProperties = result.AdditionalProperties,
            Choices = choices.Select(choice => new ChatCompletionStreamChoice
            {
                Index = choice.Index, FinishReason = choice.FinishReason ?? "stop"
            }).ToArray()
        };
    }

    private static ChatCompletionDelta ToDelta(ChatCompletionResponseMessage message)
    {
        // A full message and a delta share the same JSON fields, except tool calls need indexes.
        // Translating the wire object also retains unknown fields (e.g. native reasoning metadata).
        var delta = ToObject(message);
        if (delta["tool_calls"] is JsonArray calls)
            for (var index = 0; index < calls.Count; index++)
                if (calls[index] is JsonObject call) call["index"] = index;
        return delta.Deserialize<ChatCompletionDelta>(Json)!;
    }

    private static int? Integer(JsonElement item, string name)
        => Property(item, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var value) ? value : null;
}
