using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.RelaxAI;

public static class RelaxAIProviderRegistration
{
    public static IServiceCollection AddRelaxAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, RelaxAIProvider.Id, "https://api.relax.ai/v1/");
        return services.AddProvider<RelaxAIProvider>(RelaxAIProvider.Id);
    }
}

internal sealed partial class RelaxAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), ITranscriptionProvider
{
    internal const string Id = "relaxai";
    private const string ResearchSuffix = "-deep-research";

    public bool UsesScopedChatOptions => true;

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);

    protected override string ReadModelType(JsonElement model)
        => String(model, "type") switch
        {
            "embedding" or "embeddings" => "embedding",
            "transcription" => "transcription",
            _ => String(model, "id")?.Contains("embed", StringComparison.OrdinalIgnoreCase) == true ? "embedding" : "language"
        };

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        HashSet<(string, string)> seen = [];
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (seen.Add((model.Id, model.Type!))) yield return model;
            if (model.Type == "language" && !IsResearch(model.Id) && seen.Add((model.Id + ResearchSuffix, "language")))
                yield return new() { Id = model.Id + ResearchSuffix, Name = model.Name + " Deep Research", Type = "language",
                    OwnedBy = model.OwnedBy, Description = model.Description, ContextWindow = model.ContextWindow, MaxTokens = model.MaxTokens };
        }
        await foreach (var model in StaticModelListing.ListAsync(Id, ConfiguredApiKey(), ct))
            if (seen.Add((model.Id, model.Type!))) yield return model;
    }

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsResearch(request.Model)) return await base.CompleteChatAsync(request, headers, ct);
        var payload = ChatPayload(request, false);
        payload["model"] = JsonSerializer.SerializeToElement(request.Model[..^ResearchSuffix.Length]);
        payload.Remove("stream_options");
        payload.Remove("store");
        using var client = CreateClient();
        var result = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, ChatCompletion>(client, "deep-research", payload, ChatAuth(), headers, Json, ct);
        if (!result.Choices.Any() || result.AdditionalProperties?.ContainsKey("error") == true)
            throw new JsonException("RelaxAI did not return research choices.");
        result.Model = request.Model;
        if (string.IsNullOrEmpty(result.Id)) result.Id = $"chatcmpl-{Guid.NewGuid():N}";
        if (result.Created == 0) result.Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return result;
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (!IsResearch(request.Model))
        {
            await foreach (var part in base.StreamChatAsync(request, headers, ct)) yield return part;
            yield break;
        }

        // Deep research is a buffered upstream call; only the downstream is framed as chat chunks.
        var result = await CompleteChatAsync(request, headers, ct);
        var choices = result.Choices.ToArray();
        yield return Frame(choices.Select(choice => new ChatCompletionStreamChoice
            { Index = choice.Index, Delta = Delta(choice), Logprobs = choice.Logprobs, AdditionalProperties = choice.AdditionalProperties }));
        var finish = Frame(choices.Select(choice => new ChatCompletionStreamChoice
            { Index = choice.Index, FinishReason = choice.FinishReason ?? "stop" }));
        finish.Usage = result.Usage;
        finish.AdditionalProperties = result.AdditionalProperties;
        yield return finish;

        ChatCompletionUpdate Frame(IEnumerable<ChatCompletionStreamChoice> parts) => new()
        {
            Id = result.Id, Created = result.Created, Model = result.Model, Choices = parts.ToArray(),
            ServiceTier = result.ServiceTier, SystemFingerprint = result.SystemFingerprint
        };
    }

    private static ChatCompletionDelta Delta(ChatCompletionChoice choice)
    {
        var message = (JsonObject)JsonSerializer.SerializeToNode(choice.Message, Json)!;
        if (message["tool_calls"] is JsonArray tools)
            for (var index = 0; index < tools.Count; index++)
                if (tools[index] is JsonObject tool) tool["index"] = index;
        return message.Deserialize<ChatCompletionDelta>(Json) ?? throw new JsonException("Invalid RelaxAI research choice.");
    }

    private static bool IsResearch(string model) => model.EndsWith(ResearchSuffix, StringComparison.OrdinalIgnoreCase);
}
