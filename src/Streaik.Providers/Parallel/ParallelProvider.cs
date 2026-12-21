using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.ParallelAI;

public static class ParallelProviderRegistration
{
    public static IServiceCollection AddParallel(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ParallelProvider.Id, "https://api.parallel.ai/");
        return services.AddProvider<ParallelProvider>(ParallelProvider.Id);
    }
}

internal sealed partial class ParallelProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IResponsesProvider, INativeChatOptionsProvider, IDecisionsProvider
{
    internal const string Id = "parallel";
    internal const string ProgressKey = "parallel_task_progress";
    private static readonly HashSet<string> ChatModels = new(StringComparer.OrdinalIgnoreCase) { "speed", "lite", "base", "core" };
    internal static bool UsesResponses(string? model) => string.Equals(model, "parallel", StringComparison.OrdinalIgnoreCase);
    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;

    public override IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => StaticModelListing.ListAsync(Id, ConfiguredApiKey(), ct);

    protected override Action<HttpRequestHeaders> ChatAuth() => ParallelAuth(ApiKey());

    private static Action<HttpRequestHeaders> ParallelAuth(string key) => headers =>
    {
        headers.Authorization = new("Bearer", key);
        headers.TryAddWithoutValidation("x-api-key", key);
    };

    protected override object BuildCompatiblePayload(ChatCompletionOptions request, bool stream)
    {
        var body = NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);
        var messages = body["messages"].Deserialize<List<Dictionary<string, JsonElement>>>(Json)!;
        foreach (var message in messages)
        {
            // Parallel's Chat API accepts text content, not OpenAI's array of text blocks.
            if (message.GetValueOrDefault("content").ValueKind == JsonValueKind.Array)
            {
                var content = message["content"].Deserialize<ChatMessageContent>(Json);
                message["content"] = Value(RequireText(content));
            }
            if (message.GetValueOrDefault("role") is { ValueKind: JsonValueKind.String } role && role.ValueEquals("developer"))
                message["role"] = Value("system");
        }
        body["messages"] = Value(messages);
        return body;
    }

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!ChatModels.Contains(request.Model)) return await CompleteTaskAsync(request, headers, ct);
        var result = await base.CompleteChatAsync(request, headers, ct);
        if (result.Choices is null || !result.Choices.Any() || result.AdditionalProperties?.ContainsKey("error") == true)
            throw new JsonException("Parallel did not return chat choices.");
        if (result.AdditionalProperties?.GetValueOrDefault("basis") is { ValueKind: JsonValueKind.Array } basis)
        {
            var message = result.Choices.FirstOrDefault(choice => choice.Index == 0)?.Message;
            if (message is not null)
            {
                message.Annotations = (message.Annotations ?? []).Concat(Citations(basis, ApiKey(), message.Content?.Length ?? 0)).ToArray();
                if (Reasoning(basis, ApiKey()) is { } reasoning)
                    (message.AdditionalProperties ??= new()).TryAdd("reasoning_content", Value(reasoning));
            }
        }
        return result;
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (!ChatModels.Contains(request.Model))
        {
            await foreach (var part in StreamTaskAsync(request, headers, ct)) yield return part;
            yield break;
        }

        var key = ApiKey();
        var shown = new HashSet<string>(StringComparer.Ordinal);
        var summaries = new HashSet<string>(StringComparer.Ordinal);
        var characters = 0;
        await foreach (var part in base.StreamChatAsync(request, headers, ct))
        {
            if (part.AdditionalProperties?.ContainsKey("error") == true) throw new IOException("Parallel returned a chat error event.");
            if (part.AdditionalProperties?.GetValueOrDefault("interaction_id") is { ValueKind: JsonValueKind.String } interaction)
                part.Id = interaction.GetString()!;
            characters += part.Choices?.FirstOrDefault(choice => choice.Index == 0)?.Delta?.Content?.Length ?? 0;
            yield return part;
            if (part.AdditionalProperties?.GetValueOrDefault("basis") is not { ValueKind: JsonValueKind.Array } basis) continue;
            var annotations = Citations(basis, key, characters).Where(citation => shown.Add(citation.UrlCitation.Url)).ToArray();
            var reasoning = Reasoning(basis, key);
            var extensions = new Dictionary<string, JsonElement>();
            if (annotations.Length > 0) extensions["annotations"] = Value(annotations);
            if (reasoning is not null && summaries.Add(reasoning)) extensions["reasoning_content"] = Value(reasoning);
            if (extensions.Count > 0)
                yield return new() { Id = part.Id, Model = part.Model, Created = part.Created,
                    Choices = [new() { Index = 0, Delta = new() { AdditionalProperties = extensions } }] };
        }
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.PostAsync<Dictionary<string, JsonElement>, ResponseResult>(client, "v1/responses",
            ResponsePayload(request, false), ChatAuth(), headers, ResponseJson.Default, ct);
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        await foreach (var part in NativeHttp.StreamAsync<Dictionary<string, JsonElement>, ResponseStreamPart>(client, "v1/responses",
            ResponsePayload(request, true), ChatAuth(), headers, ResponseJson.Default,
            part => part.Type is "response.completed" or "response.failed" or "response.incomplete" or "error", ct)) yield return part;
    }

    private static Dictionary<string, JsonElement> ResponsePayload(ResponseRequest request, bool stream)
    {
        if (!UsesResponses(request.Model)) throw new ProviderRequestException("Parallel's native Responses model is 'parallel'.");
        return NativeOptionsPayload.Build(request, Id, ResponseJson.Default, stream, mediaOptions: true, legacyMetadata: true);
    }

    private static string RequireText(ChatMessageContent content)
        => content.Text ?? (content.Parts is { } parts && parts.All(part => part is ChatMessageTextPart)
            ? string.Join('\n', parts.OfType<ChatMessageTextPart>().Select(part => part.Text))
            : throw new ProviderRequestException("Parallel requires text messages.", 422));

    private static JsonElement Value<T>(T value) => JsonSerializer.SerializeToElement(value, Json);
}
